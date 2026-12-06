using System.Text.Json;
using OnyxNet.Core.Models;

namespace OnyxNet.Core.Common;

/// <summary>The export/import format of a settings snapshot. Import is strict: unknown formats and oversized or malformed files are refused.</summary>
public static class SnapshotFile
{
    public const string Format = "onyxnet-network-snapshot";
    public const int Version = 1;
    public const int MaxBytes = 256 * 1024;
    private const int MaxTweaks = 64, MaxKeys = 256, MaxValueLength = 512;

    private sealed record Dto(string? Format, int Version, string? Id, DateTimeOffset At, string? Label, string? AdapterId, string? AdapterName, Dictionary<string, Dictionary<string, string?>>? Tweaks);

    public static string Serialize(SettingsSnapshot s) => JsonSerializer.Serialize(
        new Dto(Format, Version, s.Id, s.At, s.Label, s.AdapterId, s.AdapterName,
            s.Tweaks.ToDictionary(t => t.Key, t => t.Value.ToDictionary(v => v.Key, v => v.Value))),
        new JsonSerializerOptions { WriteIndented = true });

    public static SettingsSnapshot? TryParse(string json, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxBytes) { error = "The file is empty or too large to be a snapshot."; return null; }
        Dto? d;
        try { d = JsonSerializer.Deserialize<Dto>(json); }
        catch (JsonException) { error = "The file is not a valid snapshot (it could not be read as JSON)."; return null; }
        if (d is null || d.Format != Format) { error = "This is not an ONYXNET network snapshot."; return null; }
        if (d.Version != Version) { error = $"Snapshot version {d.Version} is not supported by this version of ONYXNET."; return null; }
        if (string.IsNullOrWhiteSpace(d.AdapterId) || d.AdapterId.Length > MaxValueLength || d.Tweaks is null || d.Tweaks.Count is 0 or > MaxTweaks)
        { error = "The snapshot has no adapter or no settings."; return null; }
        var tweaks = new Dictionary<string, IReadOnlyDictionary<string, string?>>();
        foreach (var (id, values) in d.Tweaks)
        {
            if (values is null || values.Count > MaxKeys || id.Length > 40 || values.Any(v => v.Key.Length > 100 || (v.Value?.Length ?? 0) > MaxValueLength))
            { error = "The snapshot contains values that are too long."; return null; }
            tweaks[id] = values;
        }
        var label = (d.Label ?? "Imported snapshot").Trim();
        return new SettingsSnapshot(string.IsNullOrWhiteSpace(d.Id) || d.Id.Length > 64 ? Guid.NewGuid().ToString("N") : d.Id,
            d.At, label.Length > 120 ? label[..120] : label, d.AdapterId, (d.AdapterName ?? "").Length > 200 ? "" : d.AdapterName ?? "", tweaks);
    }
}
