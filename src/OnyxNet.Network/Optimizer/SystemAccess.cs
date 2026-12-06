using System.Diagnostics;
using System.Text;
using Microsoft.Win32;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Optimizer;

/// <summary>Runs Windows PowerShell with a fixed script. Variable parts travel in environment variables, never inside the script text.</summary>
public sealed class WindowsPowerShellRunner : ISystemCommandRunner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(40);

    public async Task<CommandResult> RunPowerShellAsync(string script, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return new CommandResult(-1, "", "PowerShell tweaks need Windows.");

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; " + script })
            psi.ArgumentList.Add(a);
        if (environment is not null)
            foreach (var (k, v) in environment) psi.Environment[k] = v;

        try
        {
            using var p = Process.Start(psi);
            if (p is null) return new CommandResult(-1, "", "PowerShell could not be started.");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = p.StandardError.ReadToEndAsync(cts.Token);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new CommandResult(-1, "", "PowerShell did not finish in time.");
            }
            return new CommandResult(p.ExitCode, (await stdout.ConfigureAwait(false)).Trim(), (await stderr.ConfigureAwait(false)).Trim());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new CommandResult(-1, "", ex.Message);
        }
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsMachineRegistry : IMachineRegistry
{
    private static RegistryKey? Open(string path, bool write)
    {
        return Registry.LocalMachine.OpenSubKey(path, write);
    }

    public int? GetDword(string path, string name)
    {
        try
        {
            using var k = Open(path, false);
            return k?.GetValue(name) is int i ? i : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    public string? GetString(string path, string name)
    {
        try
        {
            using var k = Open(path, false);
            return k?.GetValue(name) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    public void SetDword(string path, string name, int value)
    {
        using var k = Registry.LocalMachine.CreateSubKey(path, writable: true) ?? throw new IOException("The registry key could not be opened.");
        k.SetValue(name, value, RegistryValueKind.DWord);
    }

    public void DeleteValue(string path, string name)
    {
        using var k = Open(path, true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }

    public IReadOnlyList<string> GetSubKeyNames(string path)
    {
        try
        {
            using var k = Open(path, false);
            return k?.GetSubKeyNames() ?? [];
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return []; }
    }
}
