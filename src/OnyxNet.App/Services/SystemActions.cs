using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Windows;

namespace OnyxNet.App.Services;

/// <summary>
/// User-triggered actions that touch the OS. Nothing here runs automatically, and nothing terminates
/// connections or processes.
/// </summary>
public static partial class SystemActions
{
    public static bool TryCopy(string text)
    {
        // The clipboard can be locked by another app; retry briefly, then report failure instead of crashing.
        for (var i = 0; i < 5; i++)
        {
            try { Clipboard.SetDataObject(text, true); return true; }
            catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(40); }
        }
        return false;
    }

    public static bool TryOpenLocation(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return false; }
    }

    public static void OpenFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }

    /// <summary>
    /// Reads the embedded Authenticode certificate. This does NOT verify the file hash and cannot see
    /// catalog-signed files (most Windows system binaries), so the wording says exactly that.
    /// </summary>
#pragma warning disable SYSLIB0057 // X509CertificateLoader cannot read the certificate embedded in a signed PE file; CreateFromSignedFile is the only API for it.
    public static Task<string> GetSignatureAsync(string? path) => Task.Run(() =>
    {
        if (string.IsNullOrEmpty(path)) return "Unavailable (executable path not accessible)";
        if (!File.Exists(path)) return "Unavailable (file no longer exists)";
        try
        {
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // never contact CRL/OCSP servers implicitly
            var trusted = chain.Build(cert);
            var signer = cert.GetNameInfo(X509NameType.SimpleName, false);
            return $"Signed by {signer} ({(trusted ? "certificate chain trusted" : "certificate chain not trusted")}; file hash not verified)";
        }
        catch (CryptographicException)
        {
            return "No embedded signature found (Windows system files are often catalog-signed, which is not checked)";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Unavailable (file could not be read)";
        }
    });

#pragma warning restore SYSLIB0057

    public static async Task<string> ReverseDnsAsync(IPAddress address)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var entry = await Dns.GetHostEntryAsync(address.ToString(), cts.Token).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(entry.HostName) || entry.HostName == address.ToString() ? "No reverse DNS record" : entry.HostName;
        }
        catch (OperationCanceledException) { return "Lookup timed out"; }
        catch (System.Net.Sockets.SocketException) { return "No reverse DNS record"; }
    }

    public static IReadOnlyList<DialogField> ProcessFields(int pid, string? path)
    {
        var fields = new List<DialogField> { new("PID", pid.ToString()) };
        try
        {
            using var p = Process.GetProcessById(pid);
            fields.Add(new("Name", p.ProcessName));
            TryAdd(fields, "Started", () => p.StartTime.ToString("g"));
            TryAdd(fields, "Threads", () => p.Threads.Count.ToString());
            TryAdd(fields, "Working set", () => $"{p.WorkingSet64 / 1024 / 1024:N0} MB");
            TryAdd(fields, "Responding", () => p.Responding ? "Yes" : "No");
        }
        catch (ArgumentException) { fields.Add(new("Status", "Process has exited")); }
        catch (Win32Exception) { fields.Add(new("Status", "Details not accessible with current permissions")); }

        fields.Add(new("Executable", path ?? "Unavailable"));
        if (path is not null && File.Exists(path))
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            if (!string.IsNullOrWhiteSpace(v.FileDescription)) fields.Add(new("Description", v.FileDescription!));
            if (!string.IsNullOrWhiteSpace(v.CompanyName)) fields.Add(new("Company", v.CompanyName!));
            if (!string.IsNullOrWhiteSpace(v.FileVersion)) fields.Add(new("Version", v.FileVersion!));
        }
        return fields;
    }

    private static void TryAdd(List<DialogField> list, string label, Func<string> get)
    {
        try { list.Add(new(label, get())); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
    }

    // ---- Firewall ----

    public sealed record FirewallRulePlan(string RuleName, string Arguments, string DisplayCommand);

    /// <summary>
    /// Builds a "block outbound to this remote IP" rule. All values are validated or sanitised because they end up
    /// on a command line; the IP comes from IPAddress.ToString(), the program path must be an existing file.
    /// </summary>
    public static FirewallRulePlan? PlanBlockRule(string processName, string? exePath, IPAddress remote)
    {
        var safeName = SafeNameRegex().Replace(processName, "");
        if (safeName.Length == 0) safeName = "process";
        var ruleName = $"ONYXNET block {safeName} to {remote}";

        var args = $"advfirewall firewall add rule name=\"{ruleName}\" dir=out action=block remoteip={remote} enable=yes";
        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath) && !exePath.Contains('"'))
            args += $" program=\"{exePath}\"";
        return new FirewallRulePlan(ruleName, args, "netsh " + args);
    }

    /// <summary>Runs netsh elevated (UAC prompt). Only called after the user confirmed in a dialog.</summary>
    public static async Task<(bool Ok, string Message)> ApplyFirewallRuleAsync(FirewallRulePlan plan)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", plan.Arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, "Windows did not start the firewall tool.");
            await p.WaitForExitAsync().ConfigureAwait(false);
            return p.ExitCode == 0
                ? (true, $"Firewall rule created: {plan.RuleName}. You can remove it in Windows Defender Firewall with Advanced Security.")
                : (false, $"The firewall tool reported an error (exit code {p.ExitCode}). No rule was confirmed.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "Administrator permission was declined. No firewall rule was created.");
        }
        catch (Win32Exception ex)
        {
            return (false, $"Could not start the firewall tool: {ex.Message}");
        }
    }

    [GeneratedRegex(@"[^A-Za-z0-9._ -]")]
    private static partial Regex SafeNameRegex();
}
