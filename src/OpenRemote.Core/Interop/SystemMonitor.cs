using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using static OpenRemote.Core.Interop.Win32Native;

namespace OpenRemote.Core.Interop;

public sealed record DriveTelemetry(
    string Name,
    double UsedPercent,
    double FreeGb,
    double TotalGb);

public sealed record DeviceSpecs(
    string MachineName,
    string CpuName,
    int CpuCores,
    string GpuName,
    double TotalRamGb,
    string OsName,
    string OsBuild,
    string Architecture,
    string PrimaryResolution,
    int MonitorCount,
    string Motherboard = "",
    string BiosVersion = "");

public sealed record RunningAppInfo(
    int ProcessId,
    string Name,
    string WindowTitle,
    double MemoryMb);

public sealed record SystemTelemetry(
    double CpuPercent,
    double MemoryUsedPercent,
    ulong MemoryUsedMb,
    ulong MemoryTotalMb,
    int? BatteryPercent,
    bool? IsCharging,
    long UptimeSeconds,
    string ActiveWindowTitle,
    int CpuCores = 0,
    ulong MemoryAvailableMb = 0,
    double NetDownKbps = 0,
    double NetUpKbps = 0,
    int ProcessCount = 0,
    string MachineName = "",
    string OsDescription = "",
    IReadOnlyList<DriveTelemetry>? Drives = null,
    DeviceSpecs? Specs = null,
    bool CapsLock = false);

/// <summary>
/// Samples Windows CPU, RAM, storage, live network speed, battery, specs, and user-facing running apps.
/// </summary>
public sealed class SystemMonitor
{
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression",
        "csrss", "wininit", "winlogon", "services", "lsass", "smss",
        "svchost", "dwm", "fontdrvhost", "sihost", "ctfmon", "audiodg",
        "explorer", "SearchHost", "SearchApp", "StartMenuExperienceHost",
        "ShellExperienceHost", "TextInputHost", "ApplicationFrameHost",
        "RuntimeBroker", "SystemSettings", "SecurityHealthService",
        "SecurityHealthSystray", "dllhost", "taskhostw", "conhost",
        "OpenRemote", "OpenRemote.Server"
    };

    private readonly WindowController _windows;
    private readonly object _gate = new();
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevCpu;

    private long _prevNetRx;
    private long _prevNetTx;
    private long _prevNetTickMs;
    private bool _hasPrevNet;

    private int _cachedProcCount;
    private DateTimeOffset _procCachedAt = DateTimeOffset.MinValue;
    private IReadOnlyList<DriveTelemetry> _cachedDrives = Array.Empty<DriveTelemetry>();
    private DateTimeOffset _drivesCachedAt = DateTimeOffset.MinValue;
    private DeviceSpecs? _cachedSpecs;

    public SystemMonitor(WindowController windows)
    {
        _windows = windows;
    }

    public SystemTelemetry Sample()
    {
        double cpu = SampleCpu();
        var (downKbps, upKbps) = SampleNetworkSpeed();

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref mem);
        ulong totalMb = mem.ullTotalPhys / (1024 * 1024);
        ulong availMb = mem.ullAvailPhys / (1024 * 1024);
        ulong usedMb = totalMb >= availMb ? totalMb - availMb : 0;

        int? batteryPct = null;
        bool? charging = null;
        var pwr = SystemInformation.PowerStatus;
        if (pwr.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery && pwr.BatteryLifePercent <= 1.0f)
        {
            batteryPct = (int)Math.Round(pwr.BatteryLifePercent * 100f);
            charging = pwr.PowerLineStatus == PowerLineStatus.Online;
        }

        return new SystemTelemetry(
            CpuPercent: Math.Round(cpu, 1),
            MemoryUsedPercent: mem.dwMemoryLoad,
            MemoryUsedMb: usedMb,
            MemoryTotalMb: totalMb,
            BatteryPercent: batteryPct,
            IsCharging: charging,
            UptimeSeconds: Environment.TickCount64 / 1000,
            ActiveWindowTitle: _windows.GetForegroundWindowTitle(),
            CpuCores: Environment.ProcessorCount,
            MemoryAvailableMb: availMb,
            NetDownKbps: Math.Round(downKbps, 1),
            NetUpKbps: Math.Round(upKbps, 1),
            ProcessCount: GetCachedProcessCount(),
            MachineName: Environment.MachineName,
            OsDescription: RuntimeInformation.OSDescription,
            Drives: GetCachedDrives(),
            Specs: GetSpecs(totalMb),
            CapsLock: (GetKeyState(0x14) & 1) != 0);
    }

    public DeviceSpecs GetSpecs(ulong totalRamMb = 0)
    {
        if (_cachedSpecs != null) return _cachedSpecs;

        if (totalRamMb == 0)
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            GlobalMemoryStatusEx(ref mem);
            totalRamMb = mem.ullTotalPhys / (1024 * 1024);
        }

        var cpuName = ReadRegistryString(
            Registry.LocalMachine,
            @"HARDWARE\DESCRIPTION\System\CentralProcessor\0",
            "ProcessorNameString") ?? "Unknown CPU";
        var gpuName = ReadGpuName();
        var primary = Screen.PrimaryScreen?.Bounds;
        var res = primary.HasValue ? $"{primary.Value.Width}×{primary.Value.Height}" : "Unknown";
        var osBuild = $"{Environment.OSVersion.Version.Major}.{Environment.OSVersion.Version.Minor}.{Environment.OSVersion.Version.Build}";
        var (motherboard, biosVersion) = ReadMotherboardAndBios();

        _cachedSpecs = new DeviceSpecs(
            MachineName: Environment.MachineName,
            CpuName: cpuName.Trim(),
            CpuCores: Environment.ProcessorCount,
            GpuName: gpuName,
            TotalRamGb: Math.Round(totalRamMb / 1024.0, 1),
            OsName: RuntimeInformation.OSDescription,
            OsBuild: osBuild,
            Architecture: RuntimeInformation.OSArchitecture.ToString(),
            PrimaryResolution: res,
            MonitorCount: Screen.AllScreens.Length,
            Motherboard: motherboard,
            BiosVersion: biosVersion);
        return _cachedSpecs;
    }

    private static (string Motherboard, string BiosVersion) ReadMotherboardAndBios()
    {
        const string biosKey = @"HARDWARE\DESCRIPTION\System\BIOS";
        var vendor = ReadRegistryString(Registry.LocalMachine, biosKey, "BaseBoardManufacturer")?.Trim() ?? "";
        var model = ReadRegistryString(Registry.LocalMachine, biosKey, "BaseBoardProduct")?.Trim() ?? "";
        var board = $"{vendor} {model}".Trim();
        if (string.IsNullOrWhiteSpace(board)) board = "Unknown";

        var bios = ReadRegistryString(Registry.LocalMachine, biosKey, "BIOSVersion")?.Trim() ?? "";
        var biosDate = ReadRegistryString(Registry.LocalMachine, biosKey, "BIOSReleaseDate")?.Trim() ?? "";
        var biosFull = string.IsNullOrWhiteSpace(bios)
            ? "Unknown"
            : string.IsNullOrWhiteSpace(biosDate) ? bios : $"{bios} ({biosDate})";

        return (board, biosFull);
    }

    /// <summary>
    /// Lists user-facing running apps that have visible desktop windows, excluding Windows core/system services.
    /// </summary>
    public IReadOnlyList<RunningAppInfo> GetRunningApps()
    {
        var selfPid = Environment.ProcessId;
        var wins = _windows.ListWindows();
        var byPid = new Dictionary<int, RunningAppInfo>();

        foreach (var w in wins)
        {
            int pid = (int)w.ProcessId;
            if (pid <= 4 || pid == selfPid) continue;
            if (byPid.ContainsKey(pid)) continue;
            if (ProtectedProcesses.Contains(w.ProcessName)) continue;

            double memMb = 0;
            string name = w.ProcessName;
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) continue;
                name = p.ProcessName;
                if (ProtectedProcesses.Contains(name)) continue;
                memMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1);
            }
            catch
            {
                continue;
            }

            byPid[pid] = new RunningAppInfo(pid, name, w.Title, memMb);
        }

        return byPid.Values
            .OrderByDescending(a => a.MemoryMb)
            .ToList();
    }

    public (bool Ok, string Message) KillApp(int pid)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
            return (false, "Cannot close protected system process.");

        try
        {
            using var p = Process.GetProcessById(pid);
            if (ProtectedProcesses.Contains(p.ProcessName))
                return (false, $"'{p.ProcessName}' is protected.");
            var name = p.ProcessName;
            p.Kill(entireProcessTree: true);
            return (true, $"Closed {name}");
        }
        catch (ArgumentException)
        {
            return (false, "App is no longer running.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string ReadGpuName()
    {
        try
        {
            const string gpuClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002b13a318}";
            using var baseKey = Registry.LocalMachine.OpenSubKey(gpuClass);
            if (baseKey != null)
            {
                foreach (var sub in baseKey.GetSubKeyNames())
                {
                    if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
                    using var k = baseKey.OpenSubKey(sub);
                    var desc = k?.GetValue("DriverDesc")?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(desc) &&
                        !desc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase))
                    {
                        return desc;
                    }
                }
            }
        }
        catch { }
        return "Standard Display Adapter";
    }

    private static string? ReadRegistryString(RegistryKey root, string subKey, string valueName)
    {
        try
        {
            using var key = root.OpenSubKey(subKey);
            return key?.GetValue(valueName)?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private double SampleCpu()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return 0;

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        lock (_gate)
        {
            if (!_hasPrevCpu)
            {
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasPrevCpu = true;
                return 0;
            }

            ulong dIdle = idle - _prevIdle;
            ulong dKernel = kernel - _prevKernel;
            ulong dUser = user - _prevUser;
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            ulong total = dKernel + dUser;
            if (total == 0) return 0;
            double busy = (double)(total - dIdle) / total * 100.0;
            return Math.Clamp(busy, 0.0, 100.0);
        }
    }

    private (double DownKbps, double UpKbps) SampleNetworkSpeed()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = ni.GetIPStatistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }
        }
        catch
        {
            return (0, 0);
        }

        long nowMs = Environment.TickCount64;
        lock (_gate)
        {
            if (!_hasPrevNet)
            {
                _prevNetRx = rx;
                _prevNetTx = tx;
                _prevNetTickMs = nowMs;
                _hasPrevNet = true;
                return (0, 0);
            }

            double dtSec = (nowMs - _prevNetTickMs) / 1000.0;
            if (dtSec < 0.2) return (0, 0);

            long dRx = Math.Max(0, rx - _prevNetRx);
            long dTx = Math.Max(0, tx - _prevNetTx);
            _prevNetRx = rx;
            _prevNetTx = tx;
            _prevNetTickMs = nowMs;

            return (dRx / 1024.0 / dtSec, dTx / 1024.0 / dtSec);
        }
    }

    private int GetCachedProcessCount()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _procCachedAt < TimeSpan.FromSeconds(5) && _cachedProcCount > 0)
            return _cachedProcCount;
        try
        {
            _cachedProcCount = Process.GetProcesses().Length;
            _procCachedAt = now;
        }
        catch { }
        return _cachedProcCount;
    }

    private IReadOnlyList<DriveTelemetry> GetCachedDrives()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _drivesCachedAt < TimeSpan.FromSeconds(15) && _cachedDrives.Count > 0)
            return _cachedDrives;

        var list = new List<DriveTelemetry>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed || d.TotalSize <= 0) continue;
                double totalGb = d.TotalSize / (1024.0 * 1024 * 1024);
                double freeGb = d.AvailableFreeSpace / (1024.0 * 1024 * 1024);
                double usedPct = Math.Clamp((totalGb - freeGb) / totalGb * 100.0, 0, 100);
                list.Add(new DriveTelemetry(
                    d.Name.TrimEnd('\\'),
                    Math.Round(usedPct, 1),
                    Math.Round(freeGb, 1),
                    Math.Round(totalGb, 1)));
            }
            _cachedDrives = list;
            _drivesCachedAt = now;
        }
        catch { }
        return _cachedDrives;
    }
}
