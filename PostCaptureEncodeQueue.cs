using System.Threading.Channels;

namespace WasapiRecorder;

/// <summary>
/// One bounded, sequential background worker for finalized track segments.
/// A split can start encoding while capture continues, but the worker never
/// runs more than one encoder process and never touches the capture thread.
/// </summary>
internal sealed class PostCaptureEncodeQueue
{
    internal const int DefaultCapacity = 8;

    private readonly object _sync = new();
    private readonly Channel<WorkItem> _channel;
    private readonly Task<IReadOnlyList<Outcome>> _worker;
    private bool _completionRequested;

    internal sealed record Outcome(string Description, bool Success, Exception? Exception);
    private sealed record WorkItem(string Description, Func<Task<bool>> Run);

    public PostCaptureEncodeQueue(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _channel = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        _worker = Task.Run(RunWorkerAsync);
    }

    public void Enqueue(string description, Func<Task<bool>> work)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(work);
        lock (_sync)
        {
            if (_completionRequested)
            {
                throw new InvalidOperationException("The track-end encoder worker is already completing.");
            }
            if (!_channel.Writer.TryWrite(new WorkItem(description, work)))
            {
                throw new InvalidOperationException(
                    "The track-end encoder queue is full. Recording continues, but this segment could not be queued for MP3 conversion.");
            }
        }
    }

    public async Task<IReadOnlyList<Outcome>> CompleteAndDrainAsync()
    {
        lock (_sync)
        {
            if (_completionRequested)
            {
                throw new InvalidOperationException("The track-end encoder worker can only be completed once.");
            }
            _completionRequested = true;
            _channel.Writer.TryComplete();
        }
        return await _worker.ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<Outcome>> RunWorkerAsync()
    {
        var outcomes = new List<Outcome>();
        await foreach (WorkItem item in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                outcomes.Add(new Outcome(item.Description, await item.Run().ConfigureAwait(false), null));
            }
            catch (Exception ex)
            {
                outcomes.Add(new Outcome(item.Description, false, ex));
            }
        }
        return outcomes;
    }
}
