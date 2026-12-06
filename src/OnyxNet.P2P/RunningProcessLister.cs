using System.Diagnostics;
using OnyxNet.Core.Interfaces;

namespace OnyxNet.P2P;

public sealed class RunningProcessLister : IRunningProcessLister
{
    public IReadOnlyList<int> FindByName(string processName)
    {
        Process[] found;
        try { found = Process.GetProcessesByName(processName); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException) { return []; }
        try { return found.Select(p => p.Id).ToList(); }
        finally { foreach (var p in found) p.Dispose(); }
    }
}
