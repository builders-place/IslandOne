using System.Diagnostics;
using System.Runtime.InteropServices;

namespace IslandOne;

public enum SensorStatus
{
    /// <summary>The user has not switched the optional sensors add-on on.</summary>
    Disabled,
    /// <summary>Switched on, but the app is not running with administrator permission yet.</summary>
    NeedsAdmin,
    /// <summary>Switched on and running with permission.</summary>
    Ready,
}

public readonly record struct PowerInfo(bool HasBattery, int Percent, bool PluggedIn, bool Charging);

public readonly record struct SystemSnapshot(
    double CpuPercent,
    double CpuGhz,
    bool HasGpu,
    double GpuPercent,
    double MemoryUsedGb,
    double MemoryTotalGb,
    bool HasBattery,
    int BatteryPercent,
    bool Charging,
    TimeSpan Uptime,
    double? CpuTempC,
    double? GpuTempC,
    int? FanRpm,
    SensorStatus Sensors);

/// <summary>
/// Reads live CPU / GPU / memory / battery numbers using the same Windows counters Task Manager uses.
/// Call <see cref="Sample"/> about once a second from a background thread.
/// The first call only primes the counters, so its numbers can read 0.
/// Temperatures and fan speed are an optional add-on, see <see cref="SetSensorsEnabled"/>.
/// </summary>
public sealed class SystemMonitor : IDisposable
{
    private readonly object _lock = new();
    private bool _initialised;
    private volatile bool _sensorsWanted;
    private SensorReader? _sensors;

    private PerformanceCounter? _cpuUtility;
    private PerformanceCounter? _cpuPerformance;
    private PerformanceCounter? _cpuBaseMhz;

    private readonly List<PerformanceCounter> _gpuCounters = new();
    private DateTime _gpuRefreshedAt = DateTime.MinValue;
    private bool _gpuAvailable;

    // fallback CPU reading (used if the counters are unavailable)
    private long _lastIdle, _lastKernel, _lastUser;

    /// <summary>Turns the optional sensors add-on on or off. Takes effect on the next sample.</summary>
    public void SetSensorsEnabled(bool wanted) => _sensorsWanted = wanted;

    public SystemSnapshot Sample()
    {
        lock (_lock)
        {
            EnsureInitialised();

            double cpu = ReadCpu(out double ghz);
            double gpu = ReadGpu(out bool hasGpu);
            ReadMemory(out double usedGb, out double totalGb);
            var power = ReadPower();

            SensorReadings readings = default;
            SensorStatus status;
            if (!_sensorsWanted)
            {
                DisposeSensors();
                status = SensorStatus.Disabled;
            }
            else if (!AppLauncher.IsElevated)
            {
                DisposeSensors();
                status = SensorStatus.NeedsAdmin;
            }
            else
            {
                _sensors ??= new SensorReader(); // only ever created when switched on AND elevated
                readings = _sensors.Read();
                status = SensorStatus.Ready;
            }

            return new SystemSnapshot(
                cpu, ghz, hasGpu, gpu, usedGb, totalGb,
                power.HasBattery, power.Percent, power.Charging,
                TimeSpan.FromMilliseconds(Environment.TickCount64),
                readings.CpuTempC, readings.GpuTempC, readings.FanRpm, status);
        }
    }

    public void Dispose()
    {
        lock (_lock)
            DisposeSensors();
    }

    private void DisposeSensors()
    {
        _sensors?.Dispose();
        _sensors = null;
    }

    // ------------------------------------------------------------------ setup

    private void EnsureInitialised()
    {
        if (_initialised) return;
        _initialised = true;

        try
        {
            _cpuUtility = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total");
            _cpuUtility.NextValue();
        }
        catch { _cpuUtility = null; }

        try
        {
            _cpuPerformance = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total");
            _cpuBaseMhz = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total");
            _cpuPerformance.NextValue();
            _cpuBaseMhz.NextValue();
        }
        catch { _cpuPerformance = null; _cpuBaseMhz = null; }

        FallbackCpu(); // prime the fallback too
        RefreshGpuCounters();
    }

    // ------------------------------------------------------------------ CPU

    private double ReadCpu(out double ghz)
    {
        ghz = 0;
        double usage = 0;
        try
        {
            usage = _cpuUtility != null ? _cpuUtility.NextValue() : FallbackCpu();

            if (_cpuPerformance != null && _cpuBaseMhz != null)
            {
                double mhz = _cpuBaseMhz.NextValue() * _cpuPerformance.NextValue() / 100.0;
                ghz = mhz / 1000.0;
            }
        }
        catch
        {
            usage = FallbackCpu();
        }
        return Math.Clamp(usage, 0, 100);
    }

    private double FallbackCpu()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) return 0;

        long idleDelta = idle - _lastIdle;
        long totalDelta = (kernel - _lastKernel) + (user - _lastUser); // kernel time already includes idle
        _lastIdle = idle; _lastKernel = kernel; _lastUser = user;

        if (totalDelta <= 0) return 0;
        return (totalDelta - idleDelta) * 100.0 / totalDelta;
    }

    // ------------------------------------------------------------------ GPU

    private double ReadGpu(out bool available)
    {
        if (DateTime.UtcNow - _gpuRefreshedAt > TimeSpan.FromSeconds(10))
            RefreshGpuCounters(); // GPU counters are per-process, so the list changes over time

        available = _gpuAvailable;
        if (!_gpuAvailable) return 0;

        double total = 0;
        for (int i = _gpuCounters.Count - 1; i >= 0; i--)
        {
            try { total += _gpuCounters[i].NextValue(); }
            catch
            {
                // that process ended
                _gpuCounters[i].Dispose();
                _gpuCounters.RemoveAt(i);
            }
        }
        return Math.Clamp(total, 0, 100);
    }

    private void RefreshGpuCounters()
    {
        _gpuRefreshedAt = DateTime.UtcNow;

        foreach (var c in _gpuCounters) c.Dispose();
        _gpuCounters.Clear();

        try
        {
            if (!PerformanceCounterCategory.Exists("GPU Engine"))
            {
                _gpuAvailable = false;
                return;
            }

            var category = new PerformanceCounterCategory("GPU Engine");
            foreach (var name in category.GetInstanceNames())
            {
                if (!name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", name, true);
                    counter.NextValue(); // prime
                    _gpuCounters.Add(counter);
                }
                catch { /* instance vanished while we were looking */ }
            }
            _gpuAvailable = true;
        }
        catch
        {
            _gpuAvailable = false;
        }
    }

    // ------------------------------------------------------------------ memory & power

    private static void ReadMemory(out double usedGb, out double totalGb)
    {
        usedGb = totalGb = 0;
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status)) return;

        const double gb = 1024.0 * 1024 * 1024;
        totalGb = status.ullTotalPhys / gb;
        usedGb = (status.ullTotalPhys - status.ullAvailPhys) / gb;
    }

    /// <summary>Cheap enough to call every couple of seconds from the UI thread.</summary>
    public static PowerInfo ReadPower()
    {
        if (!GetSystemPowerStatus(out var power)) return default;

        // BatteryFlag 128 = no battery, BatteryLifePercent 255 = unknown
        bool hasBattery = power.BatteryFlag != 128 && power.BatteryLifePercent <= 100;
        int percent = hasBattery ? power.BatteryLifePercent : 0;
        bool plugged = power.ACLineStatus == 1;
        bool charging = hasBattery && (power.BatteryFlag & 8) != 0;
        return new PowerInfo(hasBattery, percent, plugged, charging);
    }

    // ------------------------------------------------------------------ Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
