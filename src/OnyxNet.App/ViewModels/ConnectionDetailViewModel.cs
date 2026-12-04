using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Services;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

/// <summary>Detail panel for one selected connection. Every action is explicit; nothing is terminated or blocked automatically.</summary>
public sealed partial class ConnectionDetailViewModel : ObservableObject
{
    private readonly ITrustedItemStore _trusted;
    private readonly IDialogService _dialogs;
    private readonly Action<string> _notify;

    public ConnectionDetailViewModel(ConnectionRowViewModel row, ITrustedItemStore trusted, IDialogService dialogs, Action<string> notify)
    {
        Row = row;
        _trusted = trusted;
        _dialogs = dialogs;
        _notify = notify;
        _ = LoadAsync();
    }

    public ConnectionRowViewModel Row { get; }
    public bool HasRemote => Row.Entry.Connection.RemoteAddress is not null;
    public bool IsUdp => Row.Entry.Connection.Protocol == TransportProtocol.Udp;
    public bool CanOpenLocation => Row.Entry.Process.ExecutablePath is not null;

    [ObservableProperty] private string _signature = "Checking…";
    [ObservableProperty] private string _reverseDns = "Not resolved";
    [ObservableProperty] private bool _isResolvingDns;
    [ObservableProperty] private bool _isTrusted;

    public string TrafficStats => "Not available in this version. Per-connection byte counters need the traffic engine planned for Phase 4.";
    public string EndpointNote => IsUdp
        ? "UDP is connectionless. Windows reports only the local endpoint of a bound socket, so ONYXNET does not show a remote device for it."
        : Row.Scope;

    private string? TrustKey => Row.Entry.Process.ExecutablePath ?? (Row.Entry.Process.Name.StartsWith("PID ") ? null : Row.Entry.Process.Name);

    private async Task LoadAsync()
    {
        Signature = "Checking…";
        var sigTask = SystemActions.GetSignatureAsync(Row.Entry.Process.ExecutablePath);
        if (TrustKey is { } key)
            IsTrusted = await _trusted.IsTrustedAsync(TrustedKinds.Process, key).ConfigureAwait(true);
        Signature = await sigTask.ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        ReverseDns = "Not resolved";
        await LoadAsync();
    }

    [RelayCommand]
    private void CopyIp()
    {
        var ip = Row.Entry.Connection.RemoteAddress?.ToString() ?? Row.LocalIp;
        _notify(SystemActions.TryCopy(ip) ? $"Copied {ip}" : "Clipboard is busy. Try again.");
    }

    [RelayCommand]
    private void CopyDetails()
        => _notify(SystemActions.TryCopy(BuildDetailsText()) ? "Connection details copied" : "Clipboard is busy. Try again.");

    [RelayCommand]
    private void OpenLocation()
        => _notify(SystemActions.TryOpenLocation(Row.Entry.Process.ExecutablePath) ? "Opened process location" : "Executable location is not available.");

    [RelayCommand]
    private void ViewProcess()
        => _dialogs.Show($"{Row.Process} (PID {Row.Pid})", "Information read from Windows right now.",
            SystemActions.ProcessFields(Row.Pid, Row.Entry.Process.ExecutablePath));

    [RelayCommand]
    private async Task ResolveDnsAsync()
    {
        if (Row.Entry.Connection.RemoteAddress is not { } ip) return;
        IsResolvingDns = true;
        ReverseDns = "Resolving…";
        // Only runs on request: a PTR lookup tells your DNS resolver which IP you are inspecting.
        ReverseDns = await SystemActions.ReverseDnsAsync(ip);
        IsResolvingDns = false;
    }

    [RelayCommand]
    private async Task ToggleTrustedAsync()
    {
        if (TrustKey is not { } key) { _notify("This process cannot be identified, so it cannot be trusted."); return; }
        if (IsTrusted)
        {
            await _trusted.RemoveAsync(TrustedKinds.Process, key);
            IsTrusted = false;
            _notify($"{Row.Process} removed from trusted list");
        }
        else
        {
            await _trusted.AddAsync(TrustedKinds.Process, key, $"Added from Connections on {DateTime.Now:g}");
            IsTrusted = true;
            _notify($"{Row.Process} added to trusted list");
        }
    }

    [RelayCommand]
    private async Task CreateFirewallRuleAsync()
    {
        if (Row.Entry.Connection.RemoteAddress is not { } remote) return;
        var plan = SystemActions.PlanBlockRule(Row.Process, Row.Entry.Process.ExecutablePath, remote);
        if (plan is null) return;

        var hasProgram = plan.Arguments.Contains("program=");
        var message = "This creates a Windows Firewall rule that blocks outbound traffic to " + remote +
                      (hasProgram ? $" for {Row.Process} only." : " for ALL programs, because the executable path is not available.") +
                      " Windows will ask for administrator permission. ONYXNET never changes the firewall without this confirmation, and the rule can be removed in Windows Defender Firewall with Advanced Security.";

        if (!_dialogs.Confirm("Create firewall rule?", message, "Create rule",
                [new("Process", Row.Process), new("Remote IP", remote.ToString()), new("Rule name", plan.RuleName)], plan.DisplayCommand))
            return;

        var (ok, msg) = await SystemActions.ApplyFirewallRuleAsync(plan);
        _dialogs.Show(ok ? "Firewall rule created" : "Firewall rule not created", msg);
    }

    private string BuildDetailsText()
    {
        var c = Row.Entry.Connection;
        var sb = new StringBuilder();
        sb.AppendLine($"Process: {Row.Process}");
        sb.AppendLine($"PID: {Row.Pid}");
        sb.AppendLine($"Executable: {Row.Path}");
        sb.AppendLine($"Signature: {Signature}");
        sb.AppendLine($"Protocol: {Row.Protocol}");
        sb.AppendLine($"Local: {c.LocalAddress}:{c.LocalPort}");
        sb.AppendLine(c.RemoteAddress is null ? "Remote: none reported" : $"Remote: {c.RemoteAddress}:{c.RemotePort}");
        sb.AppendLine($"State: {Row.State}");
        sb.AppendLine($"First observed: {Row.FirstObserved:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Reverse DNS: {ReverseDns}");
        return sb.ToString();
    }
}
