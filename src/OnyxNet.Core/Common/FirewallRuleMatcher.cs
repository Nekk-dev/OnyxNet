using OnyxNet.Core.Interfaces;

namespace OnyxNet.Core.Common;

public static class FirewallRuleMatcher
{
    /// <summary>
    /// A rule is "relevant" when it names the executable of a listening process, covers one of the listening ports,
    /// or allows inbound traffic on every port for every program.
    /// </summary>
    public static bool IsRelevant(FirewallRuleInfo rule, IReadOnlySet<int> listeningPorts, IReadOnlySet<string> listeningPaths)
    {
        if (!string.IsNullOrWhiteSpace(rule.ProgramPath) && listeningPaths.Contains(rule.ProgramPath.Trim().ToLowerInvariant()))
            return true;

        var ports = ParsePorts(rule.LocalPorts, out var any);
        if (any) return string.IsNullOrWhiteSpace(rule.ProgramPath); // allows everything inbound for all programs
        return ports.Overlaps(listeningPorts);
    }

    /// <summary>Parses firewall port specs such as "80,443,5000-5010", "*" or "RPC". Non-numeric special values are ignored.</summary>
    public static HashSet<int> ParsePorts(string? spec, out bool any)
    {
        var set = new HashSet<int>();
        any = string.IsNullOrWhiteSpace(spec) || spec.Trim() == "*";
        if (any) return set;

        foreach (var part in spec!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-');
            if (dash > 0 && int.TryParse(part[..dash], out var a) && int.TryParse(part[(dash + 1)..], out var b) && b >= a && b - a <= 20000)
                for (var p = a; p <= b; p++) set.Add(p);
            else if (int.TryParse(part, out var single))
                set.Add(single);
        }
        return set;
    }
}
