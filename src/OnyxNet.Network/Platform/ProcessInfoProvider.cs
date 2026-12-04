using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.Network.Native;

namespace OnyxNet.Network.Platform;

/// <summary>
/// Resolves PID -> process name / executable path. Results are cached per PID and re-resolved only
/// when a PID is first seen, so a busy machine does not trigger thousands of OpenProcess calls per cycle.
/// A process can exit at any moment; every failure path degrades to "unknown" instead of throwing.
/// </summary>
public sealed class ProcessInfoProvider : IProcessInfoProvider
{
    private readonly ConcurrentDictionary<int, ProcessDetails> _cache = new();

    public ProcessDetails Resolve(int processId)
        => _cache.GetOrAdd(processId, static pid => ResolveCore(pid));

    public void Prune(IReadOnlySet<int> livePids)
    {
        foreach (var pid in _cache.Keys)
            if (!livePids.Contains(pid))
                _cache.TryRemove(pid, out _);
    }

    private static ProcessDetails ResolveCore(int pid)
    {
        // PID 0 and 4 are not normal user-mode processes and cannot be opened.
        if (pid == 0) return new ProcessDetails(0, "System Idle Process", null, false);
        if (pid == 4) return new ProcessDetails(4, "System", null, false);
        if (!OperatingSystem.IsWindows()) return new ProcessDetails(pid, $"PID {pid}", null, false);

        var path = TryGetImagePath(pid, out var denied);
        string? name = path is null ? null : Path.GetFileNameWithoutExtension(path);

        if (name is null)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                name = p.ProcessName;
            }
            catch (ArgumentException) { /* process already exited */ }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { denied = true; }
        }

        return new ProcessDetails(pid, name ?? $"PID {pid}", path, denied && path is null);
    }

    private static unsafe string? TryGetImagePath(int pid, out bool denied)
    {
        denied = false;
        using SafeProcessHandle handle = Kernel32.OpenProcess(Kernel32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle.IsInvalid)
        {
            // ERROR_ACCESS_DENIED (5): protected/elevated process. ERROR_INVALID_PARAMETER (87): process is gone.
            denied = System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 5;
            return null;
        }

        var buffer = stackalloc char[1024];
        uint size = 1024;
        return Kernel32.QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
    }
}
