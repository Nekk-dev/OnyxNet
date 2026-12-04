using Microsoft.Extensions.Logging;
using OnyxNet.Core.Interfaces;

namespace OnyxNet.Network.Platform;

/// <summary>
/// Reads Windows Defender Firewall through the HNetCfg.FwPolicy2 COM object. Reading rules works without administrator rights.
/// Any failure (COM unavailable, policy service stopped) is reported as "unavailable" instead of being guessed.
/// </summary>
public sealed class FirewallInspector : IFirewallInspector
{
    private const int DirectionIn = 1;
    private const int ActionAllow = 1;
    private readonly ILogger<FirewallInspector> _log;

    public FirewallInspector(ILogger<FirewallInspector> log) => _log = log;

    public Task<FirewallSnapshot> ReadAsync(CancellationToken ct = default) => Task.Run(() => Read(ct), ct);

    private FirewallSnapshot Read(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return new FirewallSnapshot(false, "Firewall inspection requires Windows.", [], []);

        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type is null) return new FirewallSnapshot(false, "The Windows Firewall API is not available.", [], []);
            dynamic policy = Activator.CreateInstance(type)!;

            var profiles = new List<FirewallProfileState>
            {
                new("Domain", (bool)policy.FirewallEnabled(1)),
                new("Private", (bool)policy.FirewallEnabled(2)),
                new("Public", (bool)policy.FirewallEnabled(4)),
            };

            var rules = new List<FirewallRuleInfo>();
            foreach (dynamic r in policy.Rules)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if ((int)r.Direction != DirectionIn || (int)r.Action != ActionAllow || !(bool)r.Enabled) continue;
                    rules.Add(new FirewallRuleInfo(
                        (string)(r.Name ?? ""),
                        (string?)r.ApplicationName,
                        ProtocolName((int)r.Protocol),
                        (string)(r.LocalPorts ?? "*"),
                        ProfileNames((int)r.Profiles)));
                }
                catch (Exception ex) when (ex is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or System.Runtime.InteropServices.COMException)
                {
                    // A malformed rule must not hide the others.
                }
            }
            return new FirewallSnapshot(true, null, profiles, rules);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Firewall policy could not be read");
            return new FirewallSnapshot(false, "Windows Firewall settings could not be read: " + ex.Message, [], []);
        }
    }

    private static string ProtocolName(int p) => p switch { 6 => "TCP", 17 => "UDP", 256 => "Any", _ => p.ToString() };

    private static string ProfileNames(int mask)
    {
        if (mask is -1 or 0x7FFFFFFF) return "All";
        var names = new List<string>();
        if ((mask & 1) != 0) names.Add("Domain");
        if ((mask & 2) != 0) names.Add("Private");
        if ((mask & 4) != 0) names.Add("Public");
        return names.Count == 0 ? "All" : string.Join(", ", names);
    }
}
