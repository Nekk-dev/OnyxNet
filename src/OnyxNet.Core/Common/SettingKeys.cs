namespace OnyxNet.Core.Common;

public static class SettingKeys
{
    public const string RefreshIntervalMs = "monitoring.refreshIntervalMs";
    public const int DefaultRefreshIntervalMs = 2000;
    public const int MinRefreshIntervalMs = 500;
    public const int MaxRefreshIntervalMs = 30000;

    public const string TrafficRetentionDays = "traffic.retentionDays";
    public const int DefaultTrafficRetentionDays = 30;
    public const int MinTrafficRetentionDays = 1;
    public const int MaxTrafficRetentionDays = 365;

    public const string P2PRetentionDays = "p2p.retentionDays";
    public const int DefaultP2PRetentionDays = 90;

    public const string AlertRetentionDays = "security.retentionDays";
    public const int DefaultAlertRetentionDays = 30;
    public const string MinimumRisk = "security.minimumRisk";
    public const string UiScalePercent = "appearance.scalePercent";
    public const int DefaultUiScalePercent = 100;
    public const string DebugLogging = "advanced.debugLogging";

    public const string MaskAddresses = "privacy.maskAddresses";

    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 365;
}
