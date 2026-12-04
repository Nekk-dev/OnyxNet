using System.Security.Principal;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Platform;

public static class PrivilegeDetector
{
    public static PrivilegeLevel Detect()
    {
        if (!OperatingSystem.IsWindows()) return PrivilegeLevel.Unknown;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
                ? PrivilegeLevel.Administrator
                : PrivilegeLevel.StandardUser;
        }
        catch
        {
            return PrivilegeLevel.Unknown;
        }
    }
}
