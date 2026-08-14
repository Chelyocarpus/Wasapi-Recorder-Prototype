using System.Windows.Forms;

namespace WasapiRecorder;

/// <summary>
/// Minimal GUI shell around <see cref="Recorder"/>. All the real work still
/// happens on the capture/writer/GSMTC threads described in Recorder.cs --
/// this form just starts/stops it and displays what it reports. No audio or
/// GSMTC logic lives here.
/// </summary>
public sealed class MainForm : Form
{
    private static readonly int[] BitrateChoicesKbps = { 128, 160, 192, 256, 320 };
    private const int DefaultBitrateKbps = 320;

    private readonly TextBox _outputDirBox;
    private readonly Button _browseButton;
    private readonly Button _startStopButton;
    private readonly Label _qualityLabel;
    private readonly ComboBox _qualityCombo;
    private readonly CheckBox _deleteWavCheckBox;
    private readonly Label _sourceLabel;
    private readonly ComboBox _sourceCombo;
    private readonly Label _statusLabel;
    private readonly Label _nowPlayingLabel;
    private readonly Label _statsLabel;
    private readonly TextBox _logBox;
    private readonly System.Windows.Forms.Timer _refreshTimer;

    /// <summary>
    /// Owned by the form for its whole lifetime (not per-recording) so the
    /// list of available media sources (Spotify, Firefox, ...) is populated
    /// and choosable *before* the user ever clicks Start.
    /// </summary>
    private readonly GsmtcTracker _gsmtcTracker = new();
    private readonly AppSettings _settings;

    private Recorder? _recorder;
    private bool _isBusy; // true while Start/Stop is in flight, to prevent double-clicks

    public MainForm()
    {
        _settings = AppSettings.Load();

        Text = "WASAPI Recorder Prototype";
        Width = 640;
        Height = 560;
        MinimumSize = new Size(520, 460);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = LoadEmbeddedIcon() ?? Icon;

        _outputDirBox = new TextBox { Left = 12, Top = 14, Width = 460, Text = _settings.OutputDirectory, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        _browseButton = new Button { Left = 480, Top = 12, Width = 70, Text = "Browse...", Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _browseButton.Click += BrowseButton_Click;

        _startStopButton = new Button { Left = 12, Top = 44, Width = 120, Height = 32, Text = "Start Recording", Enabled = false };
        _startStopButton.Click += StartStopButton_Click;

        _qualityLabel = new Label { Left = 144, Top = 52, Width = 46, Text = "Quality:" };
        _qualityCombo = new ComboBox { Left = 192, Top = 48, Width = 90, DropDownStyle = ComboBoxStyle.DropDownList };
        foreach (int kbps in BitrateChoicesKbps) _qualityCombo.Items.Add($"{kbps} kbps");
        int savedBitrateIndex = Array.IndexOf(BitrateChoicesKbps, _settings.BitrateKbps);
        _qualityCombo.SelectedIndex = savedBitrateIndex >= 0 ? savedBitrateIndex : Array.IndexOf(BitrateChoicesKbps, DefaultBitrateKbps);

        _deleteWavCheckBox = new CheckBox
        {
            Left = 292,
            Top = 50,
            AutoSize = true,
            Text = "Delete WAV after successful MP3 encode",
            Checked = _settings.DeleteWavAfterEncode,
        };

        _sourceLabel = new Label { Left = 12, Top = 86, Width = 50, Text = "Source:" };
        _sourceCombo = new ComboBox
        {
            Left = 66,
            Top = 82,
            Width = 300,
            DropDownWidth = 360,
            DropDownStyle = ComboBoxStyle.DropDownList,
        };
        _sourceCombo.Items.Add(AudioSourceOption.Auto);
        _sourceCombo.SelectedIndex = 0;
        _sourceCombo.DropDown += (_, _) => RefreshSourceList();

        _statusLabel = new Label { Left = 12, Top = 118, Width = 610, Text = "Status: Idle", Font = new Font(Font, FontStyle.Bold), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };

        _nowPlayingLabel = new Label { Left = 12, Top = 142, Width = 610, Height = 20, Text = "Now playing: -", Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        _statsLabel = new Label { Left = 12, Top = 164, Width = 610, Height = 20, Text = "Overruns: 0  |  Discontinuities: 0", Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };

        _logBox = new TextBox
        {
            Left = 12,
            Top = 192,
            Width = 610,
            Height = 280,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font(FontFamily.GenericMonospace, 8.5f),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
        };

        Controls.Add(_outputDirBox);
        Controls.Add(_browseButton);
        Controls.Add(_startStopButton);
        Controls.Add(_qualityLabel);
        Controls.Add(_qualityCombo);
        Controls.Add(_deleteWavCheckBox);
        Controls.Add(_sourceLabel);
        Controls.Add(_sourceCombo);
        Controls.Add(_statusLabel);
        Controls.Add(_nowPlayingLabel);
        Controls.Add(_statsLabel);
        Controls.Add(_logBox);

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _refreshTimer.Tick += (_, _) => RefreshLiveStats();

        _gsmtcTracker.SessionsListChanged += () =>
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(RefreshSourceList);
        };
        _gsmtcTracker.TrackChanged += _ =>
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(RefreshSourceList);
        };

        FormClosing += MainForm_FormClosing;
        Load += MainForm_Load;
        FormClosed += (_, _) =>
        {
            SaveSettings();
            _ = _gsmtcTracker.DisposeAsync();
        };
    }

    private void SaveSettings()
    {
        _settings.OutputDirectory = _outputDirBox.Text;
        _settings.BitrateKbps = BitrateChoicesKbps[_qualityCombo.SelectedIndex];
        _settings.DeleteWavAfterEncode = _deleteWavCheckBox.Checked;
        _settings.PreferredSource = SelectedSourceId;

        if (!_settings.Save(out string? error))
        {
            AppendLog($"Could not save settings.ini: {error}");
        }
    }

    private static Icon? LoadEmbeddedIcon()
    {
        var assembly = typeof(MainForm).Assembly;
        string? resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("wasabi.ico", StringComparison.OrdinalIgnoreCase));
        if (resourceName == null) return null;

        using var stream = assembly.GetManifestResourceStream(resourceName);
        return stream != null ? new Icon(stream) : null;
    }

    private async void MainForm_Load(object? sender, EventArgs e)
    {
        // Best-effort, non-blocking: repair any WAV headers left unpatched
        // by a previous run that didn't shut down cleanly. Never deletes
        // anything -- see Cleanup.cs.
        string root = _outputDirBox.Text;
        _ = Task.Run(() => Cleanup.RepairOrphanedWavHeaders(root)).ContinueWith(t =>
        {
            if (t.IsFaulted || t.Result.repaired == 0) return;
            var (repaired, scanned) = t.Result;
            BeginInvoke(() => AppendLog(
                $"Startup cleanup: repaired {repaired} of {scanned} WAV file(s) with a missing/incorrect header " +
                "(likely left over from an unclean shutdown)."));
        }, TaskScheduler.Default);

        try
        {
            await _gsmtcTracker.StartAsync();
            RefreshSourceList();

            // Restore the saved Source choice now that the list is populated
            // -- only on this first load; later refreshes preserve whatever
            // the user currently has selected instead.
            if (_settings.PreferredSource != null)
            {
                int index = FindSourceIndex(_settings.PreferredSource);
                if (index >= 0) _sourceCombo.SelectedIndex = index;
            }

            _startStopButton.Enabled = true;
        }
        catch (Exception ex)
        {
            AppendLog($"Could not connect to Windows media session manager: {ex.Message}");
        }
    }

    /// <summary>
    /// Rebuilds the Source dropdown from whatever GSMTC currently reports.
    /// Called on load, whenever GsmtcTracker reports the session list
    /// changed, and every time the dropdown is opened (belt-and-braces in
    /// case an event was missed). Preserves the current selection if it's
    /// still available.
    /// </summary>
    private void RefreshSourceList()
    {
        string? previousSelection = SelectedSourceId;
        var sources = _gsmtcTracker.GetAvailableSourceIds();

        _sourceCombo.BeginUpdate();
        _sourceCombo.Items.Clear();
        _sourceCombo.Items.Add(AudioSourceOption.Auto);
        TrackInfo? currentTrack = _gsmtcTracker.CurrentTrack;
        foreach (string id in sources) _sourceCombo.Items.Add(AudioSourceOption.FromSourceId(id, currentTrack));

        int index = previousSelection != null ? FindSourceIndex(previousSelection) : -1;
        _sourceCombo.SelectedIndex = index >= 0 ? index : 0;
        _sourceCombo.EndUpdate();
    }

    private void BrowseButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog { Description = "Choose where recordings are saved" };
        if (Directory.Exists(_outputDirBox.Text))
        {
            dialog.SelectedPath = _outputDirBox.Text;
        }
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _outputDirBox.Text = dialog.SelectedPath;
        }
    }

    private async void StartStopButton_Click(object? sender, EventArgs e)
    {
        if (_isBusy) return;

        if (_recorder == null)
        {
            await StartRecordingAsync();
        }
        else
        {
            await StopRecordingAsync();
        }
    }

    private async Task StartRecordingAsync()
    {
        _isBusy = true;
        _startStopButton.Enabled = false;
        _outputDirBox.Enabled = false;
        _browseButton.Enabled = false;
        _qualityCombo.Enabled = false;
        _deleteWavCheckBox.Enabled = false;
        _sourceCombo.Enabled = false;

        string? preferredSource = SelectedSourceId;
        if (preferredSource != null && !_gsmtcTracker.GetAvailableSourceIds().Contains(preferredSource, StringComparer.OrdinalIgnoreCase))
        {
            AppendLog($"Waiting for {AudioSourceDisplayName.GetDisplayName(preferredSource)} to report media (it may not be playing yet)...");
        }
        _gsmtcTracker.SetPreferredSource(preferredSource);

        int bitrateKbps = BitrateChoicesKbps[_qualityCombo.SelectedIndex];
        Recorder? recorder = null;

        try
        {
            // Construction resolves an explicit source PID and deliberately
            // fails before creating a session if isolation is unavailable.
            recorder = new Recorder(
                _gsmtcTracker,
                _outputDirBox.Text,
                bitrateKbps,
                _deleteWavCheckBox.Checked,
                preferredSource,
                SelectedSourceProcessName);
            recorder.LogEmitted += OnRecorderLog;
            recorder.CaptureFailed += OnRecorderCaptureFailed;
            await recorder.StartAsync();
            if (!recorder.IsRecording)
            {
                throw new InvalidOperationException("Audio capture stopped during startup.", recorder.CaptureFailure);
            }
            _recorder = recorder;
            _statusLabel.Text = "Status: Recording";
            _statusLabel.ForeColor = Color.DarkRed;
            _startStopButton.Text = "Stop Recording";
            _refreshTimer.Start();
            SaveSettings();
        }
        catch (Exception ex)
        {
            if (recorder != null)
            {
                recorder.LogEmitted -= OnRecorderLog;
                recorder.CaptureFailed -= OnRecorderCaptureFailed;
                await DisposeRecorderAsync(recorder);
            }
            MessageBox.Show(this, $"Failed to start recording:\n{ex.Message}", "Error",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            _outputDirBox.Enabled = true;
            _browseButton.Enabled = true;
            _qualityCombo.Enabled = true;
            _deleteWavCheckBox.Enabled = true;
            _sourceCombo.Enabled = true;
        }
        finally
        {
            _startStopButton.Enabled = true;
            _isBusy = false;
        }
    }

    private async Task StopRecordingAsync()
    {
        if (_recorder == null) return;

        _isBusy = true;
        _startStopButton.Enabled = false;
        _refreshTimer.Stop();
        _statusLabel.Text = "Status: Stopping...";

        var recorder = _recorder;
        _recorder = null;

        try
        {
            await recorder.StopAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Error while stopping:\n{ex.Message}", "Error",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            recorder.LogEmitted -= OnRecorderLog;
            recorder.CaptureFailed -= OnRecorderCaptureFailed;
            await DisposeRecorderAsync(recorder);
        }

        _statusLabel.Text = "Status: Idle";
        _statusLabel.ForeColor = SystemColors.ControlText;
        _nowPlayingLabel.Text = "Now playing: -";
        _startStopButton.Text = "Start Recording";
        _startStopButton.Enabled = true;
        _outputDirBox.Enabled = true;
        _browseButton.Enabled = true;
        _qualityCombo.Enabled = true;
        _deleteWavCheckBox.Enabled = true;
        _sourceCombo.Enabled = true;
        _isBusy = false;
    }

    private void RefreshLiveStats()
    {
        var recorder = _recorder;
        if (recorder == null || !recorder.IsRecording) return;

        var track = recorder.CurrentTrack;
        _nowPlayingLabel.Text = track?.Title != null
            ? $"Now playing: {track.Artist} - {track.Title} ({AudioSourceDisplayName.GetDisplayName(track.SourceAppId)})"
            : "Now playing: (no GSMTC session)";

        _statsLabel.Text = $"Overruns: {recorder.OverrunCount}  |  Discontinuities: {recorder.DiscontinuityCount}";
        _statsLabel.ForeColor = recorder.OverrunCount > 0 ? Color.DarkOrange : SystemColors.ControlText;
    }

    private string? SelectedSourceId
        => (_sourceCombo.SelectedItem as AudioSourceOption)?.SourceAppId;

    private string? SelectedSourceProcessName
        => (_sourceCombo.SelectedItem as AudioSourceOption)?.ProcessName;

    private int FindSourceIndex(string sourceAppId)
    {
        for (int index = 0; index < _sourceCombo.Items.Count; index++)
        {
            if (_sourceCombo.Items[index] is AudioSourceOption option &&
                string.Equals(option.SourceAppId, sourceAppId, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }
        return -1;
    }

    private void OnRecorderLog(string message)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(message));
        }
        else
        {
            AppendLog(message);
        }
    }

    private void OnRecorderCaptureFailed(Recorder recorder, Exception exception)
    {
        if (InvokeRequired)
        {
            if (IsHandleCreated && !IsDisposed)
            {
                BeginInvoke(() => OnRecorderCaptureFailed(recorder, exception));
            }
            return;
        }

        if (!ReferenceEquals(_recorder, recorder)) return;

        _refreshTimer.Stop();
        _statusLabel.Text = "Status: Capture failed — finalizing...";
        _statusLabel.ForeColor = Color.DarkRed;
        AppendLog($"Audio capture failed: {exception.Message}. Finalizing the current WAV file.");
        MessageBox.Show(this,
            $"Audio capture stopped unexpectedly. The current recording will be finalized.\n\n{exception.Message}",
            "Recording stopped",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
        _ = StopRecordingAsync();
    }

    private async Task DisposeRecorderAsync(Recorder recorder)
    {
        try
        {
            await recorder.DisposeAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"Recorder cleanup was incomplete: {ex.Message}");
        }
    }

    private void AppendLog(string message)
    {
        _logBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
    }

    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_recorder != null)
        {
            e.Cancel = true;
            MessageBox.Show(this, "Stop the recording before closing.", "Recording in progress",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
