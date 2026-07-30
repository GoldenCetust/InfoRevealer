namespace InfoRevealer.Models;

public class SensorReading
{
    public string SensorType { get; set; } = "";
    public string Name { get; set; } = "";
    public string HardwareName { get; set; } = "";
    public string HardwareType { get; set; } = "";
    public double? Value { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public string Unit { get; set; } = "";
    public int SensorIndex { get; set; }
    public string Identifier { get; set; } = "";
}

public class SmartAttribute
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int RawValue { get; set; }
    public string HexRaw => $"0x{RawValue:X8}";
    public int Threshold { get; set; }
    public int Worst { get; set; }
    public bool IsCritical { get; set; }
}

public class HardwareSnapshot
{
    public DateTime Timestamp { get; set; }
    public List<SnapshotItem> Items { get; set; } = new();
    public List<SensorReading> Readings { get; set; } = new();
    public Dictionary<string, string> SystemInfo { get; set; } = new();
}

public class SnapshotItem
{
    public string Category { get; set; } = "";
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public class RealTimePoint
{
    public DateTime Time { get; set; }
    public double Value { get; set; }
}

public class NetworkPingResult
{
    public string Target { get; set; } = "";
    public int Sent { get; set; }
    public int Received { get; set; }
    public int Lost => Sent - Received;
    public double LossRate => Sent > 0 ? (double)Lost / Sent * 100 : 0;
    public long MinLatency { get; set; }
    public long MaxLatency { get; set; }
    public long AvgLatency { get; set; }
    public string Status { get; set; } = "";
}
