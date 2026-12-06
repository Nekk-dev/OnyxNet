using System.Globalization;

namespace OnyxNet.Core.Common;

/// <summary>Human-readable byte counts and rates. Uses binary units (1 KB = 1024 B), like Windows Explorer.</summary>
public static class ByteFormat
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Size(long bytes) => Scale(bytes, "");

    public static string Rate(double bytesPerSecond) => Scale(bytesPerSecond, "/s");

    /// <summary>The same rate in megabits per second, the unit internet plans and link speeds are quoted in.</summary>
    public static string Megabits(double bytesPerSecond) =>
        (bytesPerSecond * 8 / 1_000_000).ToString(bytesPerSecond * 8 < 10_000_000 ? "0.00" : "0.0", CultureInfo.CurrentCulture) + " Mbps";

    public static string LinkSpeed(long? bitsPerSecond)
    {
        if (bitsPerSecond is not > 0) return "Unknown";
        var v = bitsPerSecond.Value;
        return v >= 1_000_000_000 ? (v / 1_000_000_000d).ToString("0.#", CultureInfo.CurrentCulture) + " Gbps"
             : (v / 1_000_000d).ToString("0.#", CultureInfo.CurrentCulture) + " Mbps";
    }

    private static string Scale(double value, string suffix)
    {
        if (value < 0 || double.IsNaN(value)) value = 0;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1) { value /= 1024; unit++; }
        var format = unit == 0 ? "0" : value < 10 ? "0.00" : value < 100 ? "0.0" : "0";
        return value.ToString(format, CultureInfo.CurrentCulture) + " " + Units[unit] + suffix;
    }
}
