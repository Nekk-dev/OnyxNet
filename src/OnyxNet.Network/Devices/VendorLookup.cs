using System.Globalization;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;

namespace OnyxNet.Network.Devices;

/// <summary>
/// Maps MAC prefixes to vendor names using an IEEE OUI list that the user places in the data folder
/// (oui.csv from the IEEE registry, or a plain "AA:BB:CC&lt;tab&gt;Vendor" text file). No list is bundled and no names are guessed:
/// without the file the vendor stays "Unknown".
/// </summary>
public sealed class VendorLookup : IVendorLookup
{
    private static readonly string[] FileNames = ["oui.csv", "oui.txt", "manuf"];
    private readonly string _directory;
    private readonly ILogger<VendorLookup> _log;
    private readonly Lazy<Dictionary<string, string>> _table;

    public VendorLookup(string directory, ILogger<VendorLookup> log)
    {
        _directory = directory;
        _log = log;
        _table = new Lazy<Dictionary<string, string>>(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public bool IsLoaded => _table.Value.Count > 0;

    public string StatusText => IsLoaded
        ? $"Vendor names from local IEEE list ({_table.Value.Count:N0} entries)"
        : $"Vendor names unavailable: place the IEEE oui.csv file in {_directory} and restart";

    public string? Lookup(string macAddress)
    {
        if (MacHelper.IsLocallyAdministered(macAddress)) return null; // randomized/private address: no vendor information
        var oui = MacHelper.Oui(macAddress);
        return oui is not null && _table.Value.TryGetValue(oui, out var v) ? v : null;
    }

    private Dictionary<string, string> Load()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in FileNames)
        {
            var path = Path.Combine(_directory, name);
            if (!File.Exists(path)) continue;
            try
            {
                foreach (var line in File.ReadLines(path)) ParseLine(line, map);
                _log.LogInformation("Loaded {Count} vendor prefixes from {File}", map.Count, path);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning(ex, "Could not read vendor list {File}", path);
            }
        }
        return map;
    }

    internal static void ParseLine(string line, Dictionary<string, string> map)
    {
        if (line.Length == 0 || line[0] == '#') return;

        if (line.StartsWith("MA-", StringComparison.Ordinal) || line.StartsWith("IAB", StringComparison.Ordinal) || line.StartsWith("Registry", StringComparison.Ordinal))
        {
            // IEEE csv: Registry,Assignment,Organization Name,Organization Address
            var fields = SplitCsv(line);
            if (fields.Count >= 3 && fields[1].Length == 6 && fields[1].All(Uri.IsHexDigit))
                map[fields[1].ToUpperInvariant()] = fields[2].Trim();
            return;
        }

        var parts = line.Split(['\t', ' '], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2)
        {
            var oui = MacHelper.Oui(parts[0]);
            // Only plain 24-bit entries (AA:BB:CC) are supported; longer masks are skipped.
            if (oui is not null && parts[0].Length <= 8)
            {
                var name = parts[1].Split('\t', 2)[0].Trim();
                if (name.Length > 0) map[oui] = name;
            }
        }
    }

    private static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields;
    }
}
