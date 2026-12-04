namespace OnyxNet.Core.Common;

public static class SettingKeys
{
    public const string RefreshIntervalMs = "monitoring.refreshIntervalMs";
    public const int DefaultRefreshIntervalMs = 2000;
    public const int MinRefreshIntervalMs = 500;
    public const int MaxRefreshIntervalMs = 30000;
}
