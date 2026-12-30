using LibreHardwareMonitor.Hardware;

namespace IslandOne;

public readonly record struct SensorReadings(double? CpuTempC, double? GpuTempC, int? FanRpm);

/// <summary>
/// Temperatures and fan speed through LibreHardwareMonitor. This is an optional add-on: it is only
/// created when the user switched it on in Settings AND the app runs with administrator permission.
/// </summary>
public sealed class SensorReader : IDisposable
{
    private Computer? _computer;

    public SensorReader()
    {
        try
        {
            var computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMotherboardEnabled = true,   // Super I/O chips usually expose the fans
                IsControllerEnabled = true,    // embedded fan controllers
            };
            computer.Open();
            _computer = computer;
        }
        catch
        {
            _computer = null; // driver / permission problem: values just stay empty
        }
    }

    public SensorReadings Read()
    {
        if (_computer == null) return default;

        var cpuTemps = new List<(string Name, float Value)>();
        var gpuTemps = new List<(string Name, float Value)>();
        float fanMax = 0;

        void Visit(IHardware hardware)
        {
            hardware.Update();

            foreach (var sensor in hardware.Sensors)
            {
                if (sensor.Value is not float value || float.IsNaN(value)) continue;

                if (sensor.SensorType == SensorType.Temperature && value > 0 && value < 150)
                {
                    if (hardware.HardwareType == HardwareType.Cpu)
                        cpuTemps.Add((sensor.Name, value));
                    else if (hardware.HardwareType is HardwareType.GpuNvidia
                                                   or HardwareType.GpuAmd
                                                   or HardwareType.GpuIntel)
                        gpuTemps.Add((sensor.Name, value));
                }
                else if (sensor.SensorType == SensorType.Fan && value > 0)
                {
                    fanMax = Math.Max(fanMax, value);
                }
            }

            foreach (var sub in hardware.SubHardware)
                Visit(sub);
        }

        try
        {
            foreach (var hardware in _computer.Hardware)
                Visit(hardware);
        }
        catch
        {
            // a sensor can fail mid-read; keep whatever we collected
        }

        return new SensorReadings(
            PickCpu(cpuTemps),
            PickGpu(gpuTemps),
            fanMax > 0 ? (int)Math.Round(fanMax) : null);
    }

    private static double? PickCpu(List<(string Name, float Value)> temps)
    {
        if (temps.Count == 0) return null;
        foreach (var key in new[] { "Package", "Tctl", "Tdie", "Core Max", "Average" })
        {
            var match = temps.FirstOrDefault(t => t.Name.Contains(key, StringComparison.OrdinalIgnoreCase));
            if (match.Name != null) return match.Value;
        }
        return temps.Max(t => t.Value);
    }

    private static double? PickGpu(List<(string Name, float Value)> temps)
    {
        if (temps.Count == 0) return null;
        var core = temps.FirstOrDefault(t => t.Name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase));
        return core.Name != null ? core.Value : temps.Max(t => t.Value);
    }

    public void Dispose()
    {
        try { _computer?.Close(); } catch { }
        _computer = null;
    }
}
