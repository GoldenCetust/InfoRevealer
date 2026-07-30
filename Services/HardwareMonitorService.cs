using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibreHardwareMonitor.Hardware;
using InfoRevealer.Models;

namespace InfoRevealer.Services;

public class HardwareMonitorService : IDisposable
{
    private Computer _computer;
    private readonly Timer _updateTimer;
    private readonly object _lock = new();
    private bool _isInitialized;

    public event Action<List<SensorReading>>? SensorsUpdated;

    public HardwareMonitorService()
    {
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true,
            IsNetworkEnabled = true,
            IsBatteryEnabled = true,
            IsPsuEnabled = true,
            IsControllerEnabled = true
        };

        _updateTimer = new Timer(_ => UpdateSensors(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        try
        {
            _computer.Open();
            _computer.Accept(new UpdateVisitor());
            _isInitialized = true;
            _updateTimer.Change(1000, 1000);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"HardwareMonitor init failed: {ex.Message}");
        }
    }

    private void UpdateSensors()
    {
        if (!_isInitialized) return;
        try
        {
            lock (_lock)
            {
                _computer.Accept(new UpdateVisitor());
            }
            NotifySensorsUpdated();
        }
        catch { }
    }

    private void NotifySensorsUpdated()
    {
        var readings = GetAllReadings();
        SensorsUpdated?.Invoke(readings);
    }

    public List<string> GetHardwareTree()
    {
        var result = new List<string>();
        lock (_lock)
        {
            foreach (var hw in _computer.Hardware)
                CollectTree(hw, result, 0);
        }
        return result;
    }

    private static void CollectTree(IHardware hw, List<string> result, int depth)
    {
        string indent = new string(' ', depth * 2);
        result.Add($"{indent}[{hw.HardwareType}] {hw.Name} (sensors={hw.Sensors.Count()}, sub={hw.SubHardware.Length})");
        foreach (var sub in hw.SubHardware)
            CollectTree(sub, result, depth + 1);
    }

    public List<SensorReading> GetAllReadings()
    {
        var result = new List<SensorReading>();
        lock (_lock)
        {
            foreach (var hw in _computer.Hardware)
                CollectReadings(hw, result);
        }
        return result;
    }

    private static void CollectReadings(IHardware hw, List<SensorReading> result)
    {
        int idx = 0;
        foreach (var sensor in hw.Sensors)
        {
            if (!IsValidSensorName(sensor.Name)) continue;
            result.Add(new SensorReading
            {
                HardwareName = hw.Name,
                HardwareType = hw.HardwareType.ToString(),
                Name = sensor.Name,
                SensorType = sensor.SensorType.ToString(),
                Value = sensor.Value,
                Min = sensor.Min,
                Max = sensor.Max,
                Unit = GetUnit(sensor.SensorType),
                Identifier = sensor.Identifier?.ToString() ?? $"{hw.Name}/{sensor.Name}/{idx}",
                SensorIndex = idx++
            });
        }
        foreach (var sub in hw.SubHardware)
            CollectReadings(sub, result);
    }

    /// <summary>
    /// Filters out garbled/corrupted sensor names (e.g. "OraylddDrivce").
    /// </summary>
    private static bool IsValidSensorName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.Length > 80) return false;

        // Reject names with non-printable / control characters
        foreach (char c in name)
        {
            if (char.IsControl(c) && c != '\t' && c != '\r' && c != '\n')
                return false;
        }

        // Detect random garbled strings: alternating case with no recognizable words
        // Count transitions between upper/lower/digit
        int transitions = 0;
        int upperRun = 0, lowerRun = 0;
        bool hasVowel = false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c == ' ') { upperRun = lowerRun = 0; continue; }
            if ("AEIOUaeiou".Contains(c)) hasVowel = true;
            if (char.IsUpper(c)) { upperRun++; lowerRun = 0; }
            else if (char.IsLower(c)) { lowerRun++; upperRun = 0; }
            if (i > 0)
            {
                char prev = name[i - 1];
                if ((char.IsUpper(prev) && char.IsLower(c)) || (char.IsLower(prev) && char.IsUpper(c)))
                    transitions++;
            }
        }

        // If name > 10 chars, has no vowels, and is all mixed case → likely garbled
        if (name.Length > 10 && !hasVowel && name.All(c => char.IsLetter(c) || c == ' '))
            return false;

        // Excessive case transitions with no spaces → likely garbled
        if (name.Length > 10 && transitions > name.Length / 2 && !name.Contains(' '))
            return false;

        return true;
    }

    private static string GetUnit(SensorType type) => type switch
    {
        SensorType.Temperature => "°C",
        SensorType.Fan => "RPM",
        SensorType.Voltage => "V",
        SensorType.Power => "W",
        SensorType.Clock => "MHz",
        SensorType.Load => "%",
        SensorType.Level => "%",
        SensorType.Control => "%",
        SensorType.Data => "GB",
        SensorType.SmallData => "MB",
        SensorType.Throughput => "B/s",
        SensorType.Current => "A",
        SensorType.Frequency => "Hz",
        SensorType.Flow => "L/h",
        SensorType.Factor => "",
        _ => ""
    };

    public IHardware? GetHardware(HardwareType type)
    {
        lock (_lock)
        {
            return _computer.Hardware.FirstOrDefault(h => h.HardwareType == type);
        }
    }

    public List<IHardware> GetAllHardware()
    {
        lock (_lock)
        {
            return _computer.Hardware.ToList();
        }
    }

    public List<SensorReading> GetSensorReadings(HardwareType type)
    {
        var result = new List<SensorReading>();
        lock (_lock)
        {
            foreach (var hw in _computer.Hardware)
                CollectReadingsByType(hw, type, result);
        }
        return result;
    }

    private static void CollectReadingsByType(IHardware hw, HardwareType type, List<SensorReading> result)
    {
        if (hw.HardwareType == type)
            CollectReadings(hw, result);
        foreach (var sub in hw.SubHardware)
            CollectReadingsByType(sub, type, result);
    }

    public void Dispose()
    {
        _updateTimer.Dispose();
        try { _computer.Close(); } catch { }
    }

    private class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer)
        {
            computer.Traverse(this);
        }

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var subHw in hardware.SubHardware)
                subHw.Accept(this);
        }

        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }
}
