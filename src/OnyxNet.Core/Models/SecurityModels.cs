namespace OnyxNet.Core.Models;

public enum RiskLevel { Low = 1, Medium = 2, High = 3 }

public enum AlertStatus { New, Acknowledged, Dismissed }

/// <summary>
/// What a rule observed. Every finding carries the reason it was raised, the concrete evidence and a suggested next step,
/// so the user can judge it. A finding is a signal to look at, never a verdict that something is malicious.
/// </summary>
public sealed record SecurityFinding(
    string Key,
    string RuleId,
    RiskLevel Risk,
    string Category,
    string Title,
    string Why,
    string Evidence,
    string Recommendation,
    string? ProcessName = null,
    int? Pid = null,
    string? ExecutablePath = null,
    string? RemoteAddress = null,
    int? RemotePort = null,
    string? Protocol = null,
    string? ConnectionKey = null,
    string? DeviceKey = null,
    string? TrustKey = null);

/// <summary>A stored finding with its history. <see cref="IsActive"/> is true while the rule still observes the condition.</summary>
public sealed record SecurityAlert(
    long Id,
    SecurityFinding Finding,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    AlertStatus Status,
    bool IsActive);

public sealed record SecurityRuleInfo(string Id, RiskLevel MaxRisk, string Title, string Description);
