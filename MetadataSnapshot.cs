using System.Text.Json;
using System.Text.Json.Serialization;

namespace WasapiRecorder;

/// <summary>
/// GSMTC metadata captured once (at recording start, or at a track split) and
/// saved to disk next to the recording. This is what the post-record MP3
/// encoder reads to build ID3 tags -- GSMTC is never touched again once a
/// segment is being encoded.
/// </summary>
public sealed class MetadataSnapshot
{
    [JsonPropertyName("sourceAppId")]
    public string? SourceAppId { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("albumTitle")]
    public string? AlbumTitle { get; set; }

    [JsonPropertyName("albumArtist")]
    public string? AlbumArtist { get; set; }

    [JsonPropertyName("trackNumber")]
    public int? TrackNumber { get; set; }

    [JsonPropertyName("genres")]
    public List<string> Genres { get; set; } = new();

    [JsonPropertyName("thumbnailPath")]
    public string? ThumbnailPath { get; set; }

    [JsonPropertyName("capturedAt")]
    public DateTimeOffset CapturedAt { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public void Save(string path)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    public static MetadataSnapshot? Load(string path)
    {
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<MetadataSnapshot>(File.ReadAllText(path), JsonOptions);
    }
}
