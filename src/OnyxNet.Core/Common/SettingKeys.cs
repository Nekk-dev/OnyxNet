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
}
