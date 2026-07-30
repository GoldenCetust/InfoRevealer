using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Timers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using InfoRevealer.Models;
using InfoRevealer.Services;
using Timer = System.Timers.Timer;

namespace InfoRevealer.Views;

public partial class StorageView : UserControl
{
    private HardwareMonitorService? _hw;
    private readonly Dictionary<string, Queue<RealTimePoint>> _readHistory = new();
    private readonly Dictionary<string, Queue<RealTimePoint>> _writeHistory = new();
    private readonly Dictionary<string, PerformanceCounter?> _readCounters = new();
    private readonly Dictionary<string, PerformanceCounter?> _writeCounters = new();
    private Timer? _ioTimer;

    public StorageView() => InitializeComponent();

    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
        hw.SensorsUpdated += OnSensorsUpdated;
        LoadDiskInfo();

        _ioTimer = new Timer(300);
        _ioTimer.Elapsed += (_, _) => Dispatcher.Invoke(SampleIo);
        _ioTimer.Start();
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        LoadDiskInfo();
        if (_hw != null) OnSensorsUpdated(_hw.GetAllReadings());
    }

    private void LoadDiskInfo()
    {
        TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");
        DiskCardsPanel.Children.Clear();

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_DiskDrive");
            foreach (ManagementObject disk in searcher.Get().Cast<ManagementObject>())
            {
                string model = disk["Model"]?.ToString()?.Trim() ?? "Unknown";
                string ifType = disk["InterfaceType"]?.ToString() ?? "";
                ulong size = Convert.ToUInt64(disk["Size"] ?? 0UL);
                string serial = disk["SerialNumber"]?.ToString()?.Trim() ?? "";
                string mediaType = disk["MediaType"]?.ToString() ?? "";
                bool isSsd = mediaType.Contains("SSD") || mediaType.Contains("Fixed hard disk");

                var card = new Border { Style = (Style)FindResource("CardBorder"), Width = 340, Margin = new Thickness(0, 0, 6, 6) };
                var sp = new StackPanel();

                sp.Children.Add(new TextBlock { Text = model, Foreground = new SolidColorBrush(Color.FromRgb(0x89, 0xB4, 0xFA)), FontSize = 13, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis });
                sp.Children.Add(new TextBlock { Text = $"{(size / 1000000000.0):F0} GB  |  {ifType}  |  {(isSsd ? "SSD" : "HDD")}", Style = (Style)FindResource("InfoLabel") });

                // S.M.A.R.T. health
                var healthSp = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
                try
                {
                    using var smartSearcher = new ManagementObjectSearcher(
                        $"SELECT * FROM MSStorageDriver_ATAPISmartData WHERE __PATH LIKE '%{serial.Replace("\\","\\\\")}%'");
                    var smartObj = smartSearcher.Get().Cast<ManagementObject>().FirstOrDefault();
                    if (smartObj != null)
                    {
                        healthSp.Children.Add(new TextBlock { Text = "S.M.A.R.T.", Style = (Style)FindResource("InfoLabel"), FontWeight = FontWeights.Bold });

                        var smartItems = new List<string>();
                        byte[]? vendorData = smartObj["VendorSpecific"] as byte[];
                        if (vendorData != null && vendorData.Length >= 512)
                        {
                            for (int i = 2; i < Math.Min(vendorData.Length / 12, 30); i++)
                            {
                                int offset = i * 12;
                                if (offset + 11 >= vendorData.Length) break;
                                byte id = vendorData[offset];
                                byte raw0 = vendorData[offset + 5], raw1 = vendorData[offset + 6],
                                     raw2 = vendorData[offset + 7], raw3 = vendorData[offset + 8];
                                uint rawVal = (uint)(raw0 | (raw1 << 8) | (raw2 << 16) | (raw3 << 24));
                                byte current = vendorData[offset + 3], worst = vendorData[offset + 4];

                                if (id == 0 || rawVal == 0) continue;

                                string attrName = SmartAttrName(id);
                                string warn = current < 50 || worst < 50 ? " [WARN]" : "";
                                smartItems.Add($"{id:D3} {attrName}: {current}/{worst}  RAW=0x{rawVal:X8} ({rawVal}){warn}");
                            }
                        }

                        foreach (var s in smartItems.Take(6))
                            healthSp.Children.Add(new TextBlock { Text = s, Style = (Style)FindResource("InfoLabel"), FontSize = 10, FontFamily = new FontFamily("Consolas") });
                    }
                }
                catch { }
                sp.Children.Add(healthSp);
                card.Child = sp;
                DiskCardsPanel.Children.Add(card);
            }
        }
        catch { }
    }

    private static string SmartAttrName(byte id) => id switch
    {
        0x01 => "Read Error Rate", 0x03 => "Spin-Up Time", 0x05 => "Reallocated Sectors",
        0x09 => "Power-On Hours", 0x0A => "Spin Retry Count", 0x0C => "Power Cycle Count",
        0xAA => "Reserved Blocks", 0xAB => "Program Fail", 0xAC => "Erase Fail",
        0xAD => "Wear Level", 0xAE => "Unexp Power Loss", 0xB7 => "SATA Downshift",
        0xBB => "Uncorrectable", 0xBC => "Cmd Timeout", 0xBD => "High Fly Writes",
        0xBE => "Airflow Temp", 0xBF => "G-Sense Error", 0xC0 => "Power-Off Retract",
        0xC1 => "Load/Unload", 0xC2 => "Temperature", 0xC4 => "Realloc Event",
        0xC5 => "Current Pending", 0xC6 => "Uncorrectable Offline", 0xC7 => "UDMA CRC Error",
        0xC8 => "Write Error Rate", 0xCA => "Data Address Mark", 0xCB => "Run Out Cancel",
        0xCC => "Soft ECC Correct", 0xCD => "Thermal Asperity", 0xCE => "Flying Height",
        0xCF => "Spin High Current", 0xD0 => "Spin Buzz", 0xD1 => "Offline Seek Perf",
        0xDC => "Disk Shift", 0xDD => "G-Sense Error Rate", 0xDE => "Loaded Hours",
        0xDF => "Load/Unload Retry", 0xE0 => "Load Friction", 0xE1 => "Load/Unload Cycles",
        0xE2 => "Load In Time", 0xE3 => "Torque Amp Count", 0xE4 => "Power-Off Retract",
        0xE6 => "GMR Head Amp", 0xE7 => "Temperature", 0xE8 => "Endurance Remaining",
        0xE9 => "Media Wearout", 0xF0 => "Head Flying Hours", 0xF1 => "Total LBAs Written",
        0xF2 => "Total LBAs Read", 0xF3 => "Total LBAs Written Expanded",
        0xF4 => "Total LBAs Read Expanded", 0xF9 => "NAND Writes (GB)",
        _ => $"Attr 0x{id:X2}"
    };

    private void SampleIo()
    {
        if (_readHistory.Count == 0) return;
        foreach (var kv in _readHistory.ToList())
        {
            float read = 0, write = 0;
            try { read = _readCounters.GetValueOrDefault(kv.Key)?.NextValue() ?? 0; } catch { }
            try { write = _writeCounters.GetValueOrDefault(kv.Key)?.NextValue() ?? 0; } catch { }
            kv.Value.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = read });
            if (_writeHistory.TryGetValue(kv.Key, out var wq))
                wq.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = write });
        }
        DrawIoChart();
    }

    private void OnSensorsUpdated(List<SensorReading> readings)
    {
        Dispatcher.Invoke(() =>
        {
            TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");

            // Init perf counters for each physical disk
            try
            {
                var cat = new PerformanceCounterCategory("PhysicalDisk");
                foreach (var instance in cat.GetInstanceNames().Where(i => i != "_Total"))
                {
                    string key = instance;
                    if (!_readHistory.ContainsKey(key))
                    {
                        _readHistory[key] = new Queue<RealTimePoint>();
                        _writeHistory[key] = new Queue<RealTimePoint>();
                        try { _readCounters[key] = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", instance); } catch { _readCounters[key] = null; }
                        try { _writeCounters[key] = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", instance); } catch { _writeCounters[key] = null; }
                        _readCounters[key]?.NextValue();
                        _writeCounters[key]?.NextValue();
                    }
                }
            }
            catch { }
        });
    }

    private void DrawIoChart()
    {
        IoChart.Children.Clear();
        double w = IoChart.ActualWidth, h = IoChart.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double margin = 30, topMargin = 10, bottomMargin = 25, chartW = w - margin - 8, chartH = h - topMargin - bottomMargin;

        double maxVal = 1;
        foreach (var q in _readHistory.Values) if (q.Count > 0) maxVal = Math.Max(maxVal, q.Max(p => p.Value));
        foreach (var q in _writeHistory.Values) if (q.Count > 0) maxVal = Math.Max(maxVal, q.Max(p => p.Value));
        maxVal = maxVal < 1 ? 1 : maxVal;
        double scale = (maxVal > 10_000_000) ? 1048576.0 : 1024.0; // MB/s or KB/s
        string unit = scale > 1000000 ? "MB/s" : "KB/s";

        for (int i = 0; i <= 4; i++)
        {
            double y = topMargin + chartH * i / 4;
            IoChart.Children.Add(new Line { X1 = margin, Y1 = y, X2 = margin + chartW, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)), StrokeThickness = 0.5 });
            double labelVal = (maxVal / scale) * (1 - i / 4.0);
            IoChart.Children.Add(new TextBlock { Text = $"{labelVal:F1}", FontSize = 8, FontFamily = new FontFamily("Consolas"),
                Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(2, y - 6, 0, 0) });
        }
        IoChart.Children.Add(new TextBlock { Text = unit, FontSize = 8,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(4, 2, 0, 0) });

        var readColors = new[] { Color.FromRgb(0x89, 0xB4, 0xFA), Color.FromRgb(0xA6, 0xE3, 0xA1) };
        var writeColors = new[] { Color.FromRgb(0xF3, 0x8B, 0xA8), Color.FromRgb(0xF9, 0xE2, 0xAF) };
        int ci = 0;

        foreach (var kv in _readHistory)
        {
            DrawSeries(kv.Value, readColors[ci % 2], margin, topMargin, chartW, chartH, maxVal, 150);
            if (_writeHistory.TryGetValue(kv.Key, out var wq))
                DrawSeries(wq, writeColors[ci % 2], margin, topMargin, chartW, chartH, maxVal, 150);
            ci++;
        }
    }

    private void DrawSeries(Queue<RealTimePoint> queue, Color color, double margin, double topMargin, double chartW, double chartH, double maxVal, int maxPoints)
    {
        var points = queue.ToList();
        if (points.Count < 2) return;
        var poly = new Polyline { Stroke = new SolidColorBrush(color), StrokeThickness = 1.2 };
        for (int i = 0; i < points.Count; i++)
        {
            double x = margin + chartW * i / maxPoints;
            double y = topMargin + chartH * (1 - Math.Min(points[i].Value / maxVal, 1));
            poly.Points.Add(new Point(x, y));
        }
        IoChart.Children.Add(poly);

        // Trim history
        while (queue.Count > 150) queue.Dequeue();
    }
}
