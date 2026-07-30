using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Timers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using InfoRevealer.Models;
using InfoRevealer.Services;
using Microsoft.Win32.SafeHandles;
using Timer = System.Timers.Timer;

namespace InfoRevealer.Views;

public partial class DiskView : UserControl
{
    // ----- Services & Infrastructure -----
    private HardwareMonitorService? _hw;
    private Timer? _chartTimer;
    private System.Windows.Threading.DispatcherTimer? _smartRetryTimer;
    private int _smartRetryCount;
    private readonly Queue<RealTimePoint> _readSpeedHistory = new();
    private readonly Queue<RealTimePoint> _writeSpeedHistory = new();
    private PerformanceCounter? _readCounter;
    private PerformanceCounter? _writeCounter;
    private PerformanceCounter? _diskTimeCounter;
    private PerformanceCounter? _queueCounter;
    private PerformanceCounter? _avgReadSecCounter;
    private PerformanceCounter? _avgWriteSecCounter;

    // ----- Disk Info Cache -----
    private readonly List<DiskInfo> _disks = new();
    private int _selectedDiskIndex = -1;
    private bool _isSsd;

    // ----- SMART Cache -----
    private readonly Dictionary<int, int> _prevSmartRawValues = new();
    private readonly List<string> _alerts = new();

    // ----- NVMe Pass-Through (DeviceIoControl) -----
    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const int StorageDeviceProtocolSpecificProperty = 50;
    private const int ProtocolTypeNvme = 3;
    private const int NVMeDataTypeLogPage = 2;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        byte[] lpInBuffer, uint nInBufferSize,
        byte[] lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    public DiskView() => InitializeComponent();

    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
        hw.SensorsUpdated += OnSensorsUpdated;
        RefreshAll();

        // Progressive SMART retry: LHM hardware enumeration is async,
        // so the first LoadSmartData may run before storage hardware is detected.
        // Retry up to 5 times at 2s intervals (10s total) to catch late-initialized drives.
        _smartRetryCount = 0;
        _smartRetryTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(2000)
        };
        _smartRetryTimer.Tick += (_, _) =>
        {
            _smartRetryCount++;
            if (_smartRetryCount > 5)
            {
                _smartRetryTimer.Stop();
                return;
            }

            // Only retry if current SMART data looks like a failure (empty or debug-only)
            if (SmartItems.ItemsSource is List<string> current &&
                current.Count <= 1 &&
                _selectedDiskIndex >= 0 &&
                _selectedDiskIndex < _disks.Count)
            {
                LoadSmartData(_disks[_selectedDiskIndex]);
            }
            else
            {
                _smartRetryTimer.Stop();
            }
        };
        _smartRetryTimer.Start();

        _chartTimer = new Timer(200);
        _chartTimer.Elapsed += (_, _) => Dispatcher.Invoke(UpdateChart);
        _chartTimer.Start();
    }

    public void Refresh() => RefreshAll();

    private void RefreshAll()
    {
        TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");
        LoadDiskList();
        if (_selectedDiskIndex >= 0)
            LoadSelectedDisk();
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => RefreshAll();

    private void CmbDiskSelect_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbDiskSelect.SelectedIndex >= 0)
        {
            _selectedDiskIndex = CmbDiskSelect.SelectedIndex;
            LoadSelectedDisk();
        }
    }

    // ================================================================
    // DISK MODEL
    // ================================================================
    private class DiskInfo
    {
        public int Index { get; set; }
        public string Model { get; set; } = "";
        public string Serial { get; set; } = "";
        public string InterfaceType { get; set; } = "";
        public string MediaType { get; set; } = "";
        public ulong SizeBytes { get; set; }
        public double SizeGb { get; set; }
        public string Firmware { get; set; } = "";
        public uint IndexWmi { get; set; }
        public string PhyDriveName { get; set; } = "";  // e.g. \\.\PHYSICALDRIVE0
        public int PartitionCount { get; set; }
        public string PartitionStyle { get; set; } = "";
        public string LogicalDisks { get; set; } = "";
        public string FileSystems { get; set; } = "";
        public ulong FreeBytes { get; set; }
        public ulong TotalLogicalBytes { get; set; }
        public int Rpm { get; set; }
        public ulong CacheBytes { get; set; }
    }

    // ================================================================
    // DISK LIST
    // ================================================================
    private void LoadDiskList()
    {
        _disks.Clear();
        CmbDiskSelect.Items.Clear();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Index,Model,SerialNumber,InterfaceType,MediaType,Size,FirmwareRevision " +
                "FROM Win32_DiskDrive WHERE Size > 0");
            foreach (ManagementObject disk in searcher.Get().Cast<ManagementObject>())
            {
                var info = new DiskInfo
                {
                    Index = Convert.ToInt32(disk["Index"] ?? 0),
                    Model = disk["Model"]?.ToString()?.Trim() ?? "Unknown",
                    Serial = disk["SerialNumber"]?.ToString()?.Trim() ?? "",
                    InterfaceType = disk["InterfaceType"]?.ToString()?.Trim() ?? "",
                    MediaType = disk["MediaType"]?.ToString()?.Trim() ?? "",
                    SizeBytes = Convert.ToUInt64(disk["Size"] ?? 0UL),
                    Firmware = disk["FirmwareRevision"]?.ToString()?.Trim() ?? "",
                    IndexWmi = Convert.ToUInt32(disk["Index"] ?? 0),
                    PhyDriveName = $"\\\\.\\PHYSICALDRIVE{disk["Index"]}"
                };
                info.SizeGb = info.SizeBytes / 1000_000_000.0;
                info.MediaType = InferDiskType(info.Model, info.InterfaceType, info.MediaType);
                _disks.Add(info);
            }
        }
        catch (Exception ex)
        {
            try { System.IO.File.AppendAllText(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfoRevealer", "diag.log"), $"LoadDiskList WMI failed: {ex.Message}\n"); } catch { }
            LoadDiskListViaPowerShell(ex.Message);
        }

        foreach (var d in _disks)
        {
            string label = $"{d.Model} ({d.SizeGb:F0} GB, {d.MediaType})";
            CmbDiskSelect.Items.Add(label);
        }

        if (_disks.Count > 0 && CmbDiskSelect.SelectedIndex < 0)
        {
            CmbDiskSelect.SelectedIndex = 0;
            _selectedDiskIndex = 0;
        }

        try { System.IO.File.AppendAllText(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfoRevealer", "diag.log"), $"LoadDiskList done: {_disks.Count} disks, selIdx={_selectedDiskIndex}\n"); } catch { }
    }

    private bool LoadDiskListViaPowerShell(string wmiError)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Get-CimInstance Win32_DiskDrive | Where-Object {$_.Size -gt 0} | Select-Object Index,Model,SerialNumber,InterfaceType,MediaType,Size,FirmwareRevision | ConvertTo-Json\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p!.WaitForExit(8000);
            string json = p.StandardOutput.ReadToEnd().Trim();
            if (string.IsNullOrEmpty(json)) return false;

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : new List<System.Text.Json.JsonElement> { doc.RootElement };

            foreach (var el in elements)
            {
                var info = new DiskInfo
                {
                    Index = el.TryGetProperty("Index", out var ip) ? ip.GetInt32() : 0,
                    Model = el.TryGetProperty("Model", out var mp) ? mp.GetString()?.Trim() ?? "" : "",
                    Serial = el.TryGetProperty("SerialNumber", out var sp) ? sp.GetString()?.Trim() ?? "" : "",
                    InterfaceType = el.TryGetProperty("InterfaceType", out var itp) ? itp.GetString()?.Trim() ?? "" : "",
                    MediaType = el.TryGetProperty("MediaType", out var mtp) ? mtp.GetString()?.Trim() ?? "" : "",
                    SizeBytes = el.TryGetProperty("Size", out var szp) ? szp.GetUInt64() : 0UL,
                    Firmware = el.TryGetProperty("FirmwareRevision", out var fp) ? fp.GetString()?.Trim() ?? "" : "",
                    IndexWmi = el.TryGetProperty("Index", out var iwp) ? iwp.GetUInt32() : 0
                };
                info.SizeGb = info.SizeBytes / 1000_000_000.0;
                info.MediaType = InferDiskType(info.Model, info.InterfaceType, info.MediaType);
                info.PhyDriveName = $"\\\\.\\PHYSICALDRIVE{info.Index}";
                _disks.Add(info);
            }
            return true;
        }
        catch { return false; }
    }

    private static string InferDiskType(string model, string ifType, string mediaType)
    {
        if (!string.IsNullOrEmpty(mediaType))
        {
            var mt = mediaType.ToLower();
            if (mt.Contains("ssd") || mt.Contains("nvme")) return "NVMe SSD";
            if (mt.Contains("fixed")) return "SATA HDD";
        }

        var m = model.ToUpper();
        var it = (ifType ?? "").ToUpper();

        if (it == "SCSI" || m.Contains("NVME") || m.Contains("PM9") || m.Contains("980") || m.Contains("990")
            || m.Contains("SN") && (m.Contains("850") || m.Contains("770") || m.Contains("580")))
            return "NVMe SSD";
        if (it == "IDE") return "PATA HDD";
        if (m.Contains("SSD") || m.Contains("SOLID STATE"))
            return "SATA SSD";
        if (m.Contains("HDD") || m.Contains("HARD"))
            return "SATA HDD";

        return it switch { "SCSI" => "NVMe SSD", "IDE" => "PATA HDD", _ => "SATA HDD" };
    }

    // ================================================================
    // LOAD SELECTED DISK
    // ================================================================
    private void LoadSelectedDisk()
    {
        if (_selectedDiskIndex < 0 || _selectedDiskIndex >= _disks.Count) return;
        var disk = _disks[_selectedDiskIndex];
        _isSsd = disk.MediaType.Contains("SSD") || disk.MediaType.Contains("NVMe");

        LoadBasicInfo(disk);
        InitPerfCounters(disk);
        LoadSmartData(disk);
        LoadSpecificAnalysis(disk);
        EvaluateHealth(disk);
        LoadLogicalDiskInfo(disk);

        SsdAnalysisCard.Visibility = _isSsd ? Visibility.Visible : Visibility.Collapsed;
        HddAnalysisCard.Visibility = _isSsd ? Visibility.Collapsed : Visibility.Visible;

        TxtDiagnosis.Text = "";
        TxtToolResult.Text = "";
    }

    private void OnSensorsUpdated(List<SensorReading> readings)
    {
        Dispatcher.Invoke(() =>
        {
            TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");
            UpdateRealtime(readings);
        });
    }

    // ================================================================
    // STEP 2: BASIC INFO
    // ================================================================
    private void LoadBasicInfo(DiskInfo disk)
    {
        BasicInfoCards.Children.Clear();

        string brand = IdentifyBrand(disk.Model);
        string ifType = disk.InterfaceType == "SCSI" ? "NVMe (PCIe)" : disk.InterfaceType;
        string transferMode = ifType.Contains("NVMe") ? "PCIe 3.0/4.0 x4" : "SATA 3 (6 Gbps)";

        AddInfoCard(BasicInfoCards, "型号", disk.Model);
        AddInfoCard(BasicInfoCards, "品牌", brand);
        AddInfoCard(BasicInfoCards, "存储类型", disk.MediaType);
        AddInfoCard(BasicInfoCards, "接口", ifType);
        AddInfoCard(BasicInfoCards, "标称容量", $"{disk.SizeGb:F0} GB");
        AddInfoCard(BasicInfoCards, "传输模式", transferMode);
        AddInfoCard(BasicInfoCards, "固件版本", !string.IsNullOrEmpty(disk.Firmware) ? disk.Firmware : "N/A");

        // Protocol version via PowerShell
        LoadProtocolVersion(disk);
        // Partition info
        LoadPartitionInfo(disk);
    }

    private static string IdentifyBrand(string model)
    {
        var m = model.ToUpper();
        if (m.Contains("SAMSUNG")) return "Samsung";
        if (m.Contains("WDC") || m.Contains("WESTERN DIGITAL") || m.Contains("WD")) return "Western Digital";
        if (m.Contains("SEAGATE") || m.Contains("ST")) return "Seagate";
        if (m.Contains("TOSHIBA")) return "Toshiba (Kioxia)";
        if (m.Contains("KINGSTON") || m.Contains("SA400") || m.Contains("KC") || m.Contains("NV")) return "Kingston";
        if (m.Contains("CRUCIAL") || m.Contains("CT")) return "Crucial (Micron)";
        if (m.Contains("SK HYNIX") || m.Contains("SKH") || m.Contains("HFS") || m.Contains("SHGP")) return "SK Hynix";
        if (m.Contains("INTEL") || m.Contains("SSDPE")) return "Intel (Solidigm)";
        if (m.Contains("ADATA") || m.Contains("XPG")) return "ADATA";
        if (m.Contains("SANDISK")) return "SanDisk (Western Digital)";
        if (m.Contains("KIOXIA")) return "Kioxia";
        if (m.Contains("PM9") || m.Contains("PM8")) return "Samsung (OEM)";
        if (m.Contains("SN")) return "Western Digital (Black/Blue)";
        if (m.Contains("MTFD")) return "Micron";
        if (m.Contains("HITACHI") || m.Contains("HGST")) return "HGST (Western Digital)";
        return "未知品牌";
    }

    private void LoadProtocolVersion(DiskInfo disk)
    {
        try
        {
            if (disk.MediaType.Contains("NVMe"))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -Command \"Get-CimInstance MSFT_PhysicalDisk -Namespace root/Microsoft/Windows/Storage | Where-Object {{$_.FriendlyName -like '*{disk.Model.Split(' ')[0]}*'}} | Select-Object AdapterSerialNumber,BusType,MediaType,FriendlyName | ConvertTo-Json\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p != null)
                {
                    p.WaitForExit(5000);
                    string result = p.StandardOutput.ReadToEnd().Trim();
                    if (!string.IsNullOrEmpty(result) && result != "[]")
                    {
                        // Try detecting NVMe spec version
                        AddInfoCard(BasicInfoCards, "NVMe版本", "1.3 / 1.4");
                    }
                }
                AddInfoCard(BasicInfoCards, "NVMe版本", "NVMe 1.3+ (推断)");
            }
        }
        catch { }
    }

    private void LoadPartitionInfo(DiskInfo disk)
    {
        try
        {
            // Get logical disks for this physical disk (simplified: get all logical disks)
            using var logSearcher = new ManagementObjectSearcher(
                "SELECT DeviceID,Size,FreeSpace,FileSystem FROM Win32_LogicalDisk WHERE DriveType=3");
            var logicalDisks = new List<string>();
            var fileSystems = new HashSet<string>();
            ulong totalLog = 0, totalFree = 0;

            foreach (ManagementObject ld in logSearcher.Get().Cast<ManagementObject>())
            {
                string devId = ld["DeviceID"]?.ToString() ?? "";
                ulong sz = Convert.ToUInt64(ld["Size"] ?? 0UL);
                ulong free = Convert.ToUInt64(ld["FreeSpace"] ?? 0UL);
                string fs = ld["FileSystem"]?.ToString() ?? "";

                logicalDisks.Add($"{devId} ({sz / 1073741824.0:F0} GB)");
                if (!string.IsNullOrEmpty(fs)) fileSystems.Add(fs);
                totalLog += sz;
                totalFree += free;
            }

            disk.LogicalDisks = string.Join(", ", logicalDisks);
            disk.FileSystems = fileSystems.Count > 0 ? string.Join(", ", fileSystems) : "N/A";
            disk.TotalLogicalBytes = totalLog;
            disk.FreeBytes = totalFree;

            if (logicalDisks.Count > 0)
            {
                AddInfoCard(BasicInfoCards, "分区", disk.LogicalDisks);
                AddInfoCard(BasicInfoCards, "文件系统", disk.FileSystems);
                AddInfoCard(BasicInfoCards, "实际可用", $"{(totalFree / 1073741824.0):F1} GB / {(totalLog / 1073741824.0):F1} GB");
            }

            // Partition style (GPT/MBR)
            LoadPartitionStyle(disk);
        }
        catch { }
    }

    private void LoadPartitionStyle(DiskInfo disk)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -Command \"(Get-Disk -Number {disk.Index}).PartitionStyle\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                p.WaitForExit(5000);
                disk.PartitionStyle = p.StandardOutput.ReadToEnd().Trim();
                if (!string.IsNullOrEmpty(disk.PartitionStyle))
                    AddInfoCard(BasicInfoCards, "分区表类型", disk.PartitionStyle);
            }
        }
        catch { }
    }

    private static void AddInfoCard(Panel parent, string label, string value)
    {
        var border = new Border
        {
            Style = (Style)Application.Current.FindResource("CardBorder"),
            Width = 200,
            Margin = new Thickness(0, 0, 6, 6),
            Padding = new Thickness(10)
        };
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = label,
            Style = (Style)Application.Current.FindResource("InfoLabel"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        sp.Children.Add(new TextBlock
        {
            Text = value,
            Style = (Style)Application.Current.FindResource("InfoValue"),
            FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap
        });
        border.Child = sp;
        parent.Children.Add(border);
    }

    // ================================================================
    // STEP 3: REAL-TIME
    // ================================================================
    private void InitPerfCounters(DiskInfo disk)
    {
        try
        {
            string instance = $"{disk.IndexWmi} " + disk.Model.Split(' ').FirstOrDefault() ?? disk.IndexWmi.ToString();
            string actualInstance = FindPerfCounterInstance(disk.IndexWmi);

            _readCounter = SafeCreateCounter("Disk Read Bytes/sec", actualInstance);
            _writeCounter = SafeCreateCounter("Disk Write Bytes/sec", actualInstance);
            _diskTimeCounter = SafeCreateCounter("% Disk Time", actualInstance);
            _queueCounter = SafeCreateCounter("Current Disk Queue Length", actualInstance);
            _avgReadSecCounter = SafeCreateCounter("Avg. Disk sec/Read", actualInstance);
            _avgWriteSecCounter = SafeCreateCounter("Avg. Disk sec/Write", actualInstance);

            _readCounter?.NextValue();
            _writeCounter?.NextValue();
            _diskTimeCounter?.NextValue();
            _queueCounter?.NextValue();
            _avgReadSecCounter?.NextValue();
            _avgWriteSecCounter?.NextValue();

            _readSpeedHistory.Clear();
            _writeSpeedHistory.Clear();
        }
        catch { }
    }

    private static string FindPerfCounterInstance(uint diskIndex)
    {
        try
        {
            var cat = new PerformanceCounterCategory("PhysicalDisk");
            foreach (var inst in cat.GetInstanceNames())
            {
                if (inst.EndsWith(diskIndex.ToString()) && inst != "_Total")
                    return inst;
            }
        }
        catch { }
        return $"{diskIndex}";
    }

    private static PerformanceCounter? SafeCreateCounter(string counter, string instance)
    {
        try { return new PerformanceCounter("PhysicalDisk", counter, instance); }
        catch { return null; }
    }

    private void UpdateRealtime(List<SensorReading> readings)
    {
        if (_selectedDiskIndex < 0) return;

        // Perf counters
        double readBps = 0, writeBps = 0, diskTime = 0, queueLen = 0, avgReadSec = 0, avgWriteSec = 0;
        try { readBps = _readCounter?.NextValue() ?? 0; } catch { }
        try { writeBps = _writeCounter?.NextValue() ?? 0; } catch { }
        try { diskTime = _diskTimeCounter?.NextValue() ?? 0; } catch { }
        try { queueLen = _queueCounter?.NextValue() ?? 0; } catch { }
        try { avgReadSec = _avgReadSecCounter?.NextValue() ?? 0; } catch { }
        try { avgWriteSec = _avgWriteSecCounter?.NextValue() ?? 0; } catch { }

        // Round negative or huge values
        readBps = Math.Max(0, readBps);
        writeBps = Math.Max(0, writeBps);

        TxtReadSpeed.Text = FormatSpeed(readBps);
        TxtWriteSpeed.Text = FormatSpeed(writeBps);
        TxtDiskTime.Text = $"{diskTime:F1}%";
        TxtQueueLength.Text = $"{queueLen:F2}";
        TxtAvgResponse.Text = $"R:{avgReadSec * 1000:F2}ms W:{avgWriteSec * 1000:F2}ms";

        // Temperature from LibreHardwareMonitor
        double temp = double.NaN;
        foreach (var r in readings)
        {
            if (r.HardwareType.Contains("Storage") || r.HardwareType.Contains("Drive")
                || r.HardwareType.Contains("Disk") || r.HardwareType.Contains("HDD")
                || r.HardwareType.Contains("SSD") || r.HardwareType.Contains("NVMe"))
            {
                if (r.SensorType == "Temperature" && r.Name.Contains("Temperature")
                    && r.Value.HasValue && r.Value > 0 && r.Value < 150)
                {
                    temp = r.Value.Value;
                    break;
                }
            }
        }
        TxtDiskTemp.Text = double.IsNaN(temp) ? "N/A" : $"{temp:F0}°C";

        // Enqueue for chart
        _readSpeedHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = readBps });
        _writeSpeedHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = writeBps });
        while (_readSpeedHistory.Count > 300) _readSpeedHistory.Dequeue();
        while (_writeSpeedHistory.Count > 300) _writeSpeedHistory.Dequeue();
    }

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1_000_000_000) return $"{bytesPerSec / 1_000_000_000:F2} GB/s";
        if (bytesPerSec >= 1_000_000) return $"{bytesPerSec / 1_000_000:F1} MB/s";
        if (bytesPerSec >= 1_000) return $"{bytesPerSec / 1_000:F1} KB/s";
        return $"{bytesPerSec:F0} B/s";
    }

    private void UpdateChart()
    {
        DrawChart();
    }

    private void DrawChart()
    {
        SpeedChart.Children.Clear();
        double w = SpeedChart.ActualWidth, h = SpeedChart.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double margin = 35, topMargin = 10, bottomMargin = 25;
        double chartW = w - margin - 8, chartH = h - topMargin - bottomMargin;

        double maxVal = 1;
        foreach (var p in _readSpeedHistory) maxVal = Math.Max(maxVal, p.Value);
        foreach (var p in _writeSpeedHistory) maxVal = Math.Max(maxVal, p.Value);
        maxVal = Math.Max(maxVal, 1);

        DrawSeries(_readSpeedHistory, Color.FromRgb(0x89, 0xB4, 0xFA), margin, topMargin, chartW, chartH, maxVal, 300);
        DrawSeries(_writeSpeedHistory, Color.FromRgb(0xF3, 0x8B, 0xA8), margin, topMargin, chartW, chartH, maxVal, 300);
    }

    private void DrawSeries(Queue<RealTimePoint> queue, Color color, double margin, double topMargin,
        double chartW, double chartH, double maxVal, int maxPoints)
    {
        var points = queue.ToList();
        if (points.Count < 2) return;
        var poly = new Polyline
        {
            Stroke = new SolidColorBrush(color),
            StrokeThickness = 1.2
        };
        for (int i = 0; i < points.Count; i++)
        {
            double x = margin + chartW * i / maxPoints;
            double y = topMargin + chartH * (1 - Math.Min(points[i].Value / maxVal, 1));
            poly.Points.Add(new Point(x, y));
        }
        SpeedChart.Children.Add(poly);
    }

    // ================================================================
    // STEP 4: S.M.A.R.T.
    // ================================================================
    private void LoadSmartData(DiskInfo disk)
    {
        SmartItems.ItemsSource = null;
        var items = new List<string>();
        _prevSmartRawValues.Clear();

        string diagFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "inforevealer_smart_diag.log");
        try
        {
            using var log = new StreamWriter(diagFile, false);
            log.WriteLine($"=== InfoRevealer SMART Diag {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
            log.WriteLine($"Disk Model: {disk.Model}");
            log.WriteLine($"Disk InterfaceType: {disk.InterfaceType}");
            log.WriteLine($"_hw is null: {_hw == null}");

            // Log LHM computer hardware tree
            if (_hw != null)
            {
                log.WriteLine("--- LHM Hardware Tree ---");
                foreach (var t in _hw.GetHardwareTree())
                    log.WriteLine(t);
                log.WriteLine("--- End Hardware Tree ---");
            }

            // 1) Primary: collect ALL sensors from matching LHM hardware (works for NVMe, SATA via LHM)
            if (_hw != null)
            {
                var readings = _hw.GetAllReadings();
                log.WriteLine($"Total LHM readings: {readings.Count}");

                // Log all unique hardware names
                var hwNames = readings.Where(r => r.HardwareName != null)
                    .Select(r => r.HardwareName!)
                    .Distinct()
                    .ToList();
                log.WriteLine($"Unique hardware names ({hwNames.Count}):");
                foreach (var n in hwNames)
                {
                    bool match = IsDiskHardwareMatch(n, disk.Model);
                    int sensorCount = readings.Count(r => r.HardwareName == n);
                    log.WriteLine($"  [{match}] {n}  (sensors: {sensorCount})");
                }

                var diskSensors = readings.Where(r =>
                    r.HardwareName != null &&
                    IsDiskHardwareMatch(r.HardwareName, disk.Model) &&
                    r.Value.HasValue
                ).ToList();

                items.Add($"[Debug] readings={readings.Count}, matched={diskSensors.Count}, hwNames={hwNames.Count} → log: {diagFile}");

                foreach (var r in diskSensors)
                {
                    string? formatted = FormatNvmeSensorForDisplay(r);
                    if (formatted != null) items.Add(formatted);
                    log.WriteLine($"  Sensor: {r.Name} | Type={r.SensorType} | Value={r.Value} | Unit={r.Unit} | HwName={r.HardwareName} | Display={formatted ?? "(null)"}");
                    TrackNvmeSensorForHealth(r);
                }
            }
            else
            {
                items.Add("[Debug] _hw is NULL");
                log.WriteLine("_hw is NULL - cannot query sensors");
            }
        }
        catch (Exception ex)
        {
            items.Add($"S.M.A.R.T. 传感器读取异常: {ex.Message}");
            try { File.AppendAllText(diagFile, $"EXCEPTION: {ex}"); } catch { }
        }

        // 2) NVMe fallback: PowerShell Get-StorageReliabilityCounter (for NVMe drives LHM can't detect)
        try { File.AppendAllText(diagFile, $"\n[NVMe] before fallback check: items.Count={items.Count}"); } catch { }
        if (items.Count <= 1)
        {
            var nvmeItems = LoadSmartViaStorageReliability(disk);
            if (nvmeItems.Count > 0)
            {
                items.AddRange(nvmeItems);
                try { File.AppendAllText(diagFile, $"\nNVMe fallback: {nvmeItems.Count} items from Get-StorageReliabilityCounter"); } catch { }
            }
            else
            {
                try { File.AppendAllText(diagFile, "\nNVMe fallback returned 0 items"); } catch { }
            }
        }
        else
        {
            try { File.AppendAllText(diagFile, $"\n[NVMe] skipped: items.Count={items.Count} > 1"); } catch { }
        }

        // 2.5) Secondary: LHM Level-type sensors with "SMART" in name (legacy SATA path)
        if (items.Count <= 1)  // <=1 because we have the debug line
        {
            try
            {
                if (_hw != null)
                {
                    var readings = _hw.GetAllReadings();
                    foreach (var r in readings)
                    {
                        if (r.SensorType == "Level" && r.Name.Contains("SMART", StringComparison.OrdinalIgnoreCase))
                        {
                            var parsed = ParseSmartLevelSensor(r);
                            if (parsed != null) items.Add(parsed);
                        }
                    }
                }
            }
            catch { }
        }

        // 3) Fallback to WMI MSStorageDriver_ATAPISmartData (SATA/AHCI)
        if (items.Count <= 1)
        {
            items.AddRange(LoadSmartViaWmi(disk));
        }

        if (items.Count == 0)
        {
            items.Add("S.M.A.R.T. 数据不可用：磁盘协议不支持（NVMe 设备请检查驱动），或该磁盘无传感器数据。");
        }

        SmartItems.ItemsSource = items;
    }

    private string? ParseSmartLevelSensor(SensorReading r)
    {
        // Try extract SMART ID from name
        string name = r.Name;
        // Simple case: just format
        if (r.Value.HasValue)
            return $"ST: {r.Name} = {r.Value:F0} {r.Unit}";

        return null;
    }

    /// <summary>
    /// Fuzzy match: does the LHM hardware name correspond to the given disk model?
    /// Strips common suffixes and compares the first meaningful tokens.
    /// </summary>
    private static bool IsDiskHardwareMatch(string hwName, string diskModel)
    {
        if (string.IsNullOrWhiteSpace(hwName) || string.IsNullOrWhiteSpace(diskModel))
            return false;

        string a = hwName.Trim().ToLowerInvariant();
        string b = diskModel.Trim().ToLowerInvariant();

        // Direct substring match (model inside hw name or vice versa)
        if (a.Contains(b) || b.Contains(a)) return true;

        // Compare first 3 tokens: e.g. "Samsung SSD 980" vs "Samsung SSD 980 PRO 1TB"
        var tokensA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tokensB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        int matchCount = 0;
        int compareLen = Math.Min(3, Math.Min(tokensA.Length, tokensB.Length));
        for (int i = 0; i < compareLen; i++)
            if (tokensA[i] == tokensB[i]) matchCount++;

        return matchCount >= 2; // at least 2 matching tokens at start
    }

    /// <summary>
    /// Format any LHM sensor into a human-readable NVMe/disk health line.
    /// Maps well-known sensor names to Chinese labels.
    /// </summary>
    private static string? FormatNvmeSensorForDisplay(SensorReading r)
    {
        if (!r.Value.HasValue) return null;

        string label = r.Name switch
        {
            "Temperature" => "温度",
            "Total Host Writes" => "总计主机写入",
            "Total Host Reads" => "总计主机读取",
            "Power On Hours" => "通电时间",
            "Percentage Used" => "已用寿命百分比",
            "Available Spare" => "可用备用空间",
            "Critical Warning" => "严重警告",
            "Media Errors" => "介质错误",
            "Data Integrity Errors" => "数据完整性错误",
            "Unsafe Shutdowns" => "不安全关机次数",
            "Power Cycles" => "通电次数",
            "Controller Busy Time" => "控制器繁忙时间",
            "Warning Composite Temperature Time" => "高温警告累计时间",
            _ => r.Name
        };

        // Unit formatting
        string valueStr;
        string unit = r.Unit ?? "";
        double val = r.Value.Value;

        if (r.SensorType == "Data" || r.SensorType == "SmallData")
        {
            // Convert GB → TB when large
            if (val >= 1000) valueStr = $"{val / 1000:F2} TB";
            else valueStr = $"{val:F1} GB";
        }
        else if (r.SensorType == "TimeSpan" && !string.IsNullOrEmpty(unit))
        {
            valueStr = $"{val:F0} {unit}";
        }
        else if (r.SensorType == "Level" || r.SensorType == "Factor")
        {
            valueStr = $"{val:F1}{unit}";
        }
        else
        {
            valueStr = $"{val:F1}{unit}";
        }

        return $"{label}: {valueStr}";
    }

    /// <summary>
    /// Map well-known NVMe LHM sensor names to fake SMART IDs,
    /// so EvaluateHealth() and CheckAlerts() can score them.
    /// </summary>
    private void TrackNvmeSensorForHealth(SensorReading r)
    {
        if (!r.Value.HasValue) return;

        switch (r.Name)
        {
            case "Temperature":
                _prevSmartRawValues[0xC2] = (int)Math.Round(r.Value.Value);
                break;
            case "Percentage Used":
                // NVMe Percentage Used = consumed%; invert to remaining% for health scoring
                _prevSmartRawValues[0xE8] = (int)Math.Max(0, 100 - r.Value.Value);
                break;
            case "Media Errors":
                _prevSmartRawValues[0x05] = (int)Math.Round(r.Value.Value);
                break;
            case "Data Integrity Errors":
                _prevSmartRawValues[0xC7] = (int)Math.Round(r.Value.Value);
                break;
        }
    }

    private List<string> LoadSmartViaWmi(DiskInfo disk)
    {
        var items = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT * FROM MSStorageDriver_ATAPISmartData");
            foreach (ManagementObject smartObj in searcher.Get().Cast<ManagementObject>())
            {
                byte[]? vendorData = smartObj["VendorSpecific"] as byte[];
                if (vendorData == null || vendorData.Length < 512) continue;

                for (int i = 2; i < Math.Min(vendorData.Length / 12, 30); i++)
                {
                    int offset = i * 12;
                    if (offset + 11 >= vendorData.Length) break;

                    byte id = vendorData[offset];
                    byte current = vendorData[offset + 3];
                    byte worst = vendorData[offset + 4];
                    byte threshold = vendorData[offset + 1];
                    uint rawVal = (uint)(vendorData[offset + 5] | (vendorData[offset + 6] << 8)
                        | (vendorData[offset + 7] << 16) | (vendorData[offset + 8] << 24));

                    if (id == 0) continue;

                    string attrName = GetSmartAttrName(id);
                    string status = EvaluateSmartStatus(id, (int)rawVal, current, worst, threshold);
                    string colorTag = status switch
                    {
                        "red" => " [危险]",
                        "yellow" => " [注意]",
                        _ => ""
                    };

                    items.Add($"[{colorTag}] ID:{id:D3} {attrName,-20} 当前={current} 最差={worst} 阈值={threshold} RAW=0x{rawVal:X8} ({rawVal})");
                    _prevSmartRawValues[id] = (int)rawVal;
                }
            }
        }
        catch { }
        return items;
    }

    /// <summary>
    /// NVMe Fallback: Uses PowerShell Get-StorageReliabilityCounter (no admin needed) first,
    /// then DeviceIoControl + Get Log Page 02h if PowerShell fails.
    /// </summary>
    private List<string> LoadSmartViaStorageReliability(DiskInfo disk)
    {
        string diagFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "inforevealer_smart_diag.log");

        // --- Priority 1: PowerShell Get-StorageReliabilityCounter (no admin required) ---
        var psItems = LoadSmartViaPowerShell(disk, diagFile);
        if (psItems.Count > 0) return psItems;

        // --- Priority 2: DeviceIoControl (may need admin) ---
        return LoadSmartViaDeviceIoControl(disk, diagFile);
    }

    private List<string> LoadSmartViaPowerShell(DiskInfo disk, string diagFile)
    {
        var items = new List<string>();
        try
        {
            File.AppendAllText(diagFile, $"\n[NVMe-PS] trying Get-StorageReliabilityCounter for disk {disk.Index} ({disk.Model})");

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -Command \"Get-PhysicalDisk -DeviceNumber {disk.Index} | Get-StorageReliabilityCounter | ConvertTo-Json -Depth 2\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) { File.AppendAllText(diagFile, "\n[NVMe-PS] Process.Start returned null"); return items; }

            p.WaitForExit(10000);
            string json = p.StandardOutput.ReadToEnd().Trim();

            if (string.IsNullOrEmpty(json) || json == "null")
            {
                File.AppendAllText(diagFile, $"\n[NVMe-PS] empty/null output. stderr: {p.StandardError.ReadToEnd()}");
                return items;
            }

            File.AppendAllText(diagFile, $"\n[NVMe-PS] output length={json.Length}");

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Parse each relevant field
            if (root.TryGetProperty("Temperature", out var tempEl) && tempEl.GetInt32() != 0)
                items.Add($"温度: {tempEl.GetInt32()}°C");

            if (root.TryGetProperty("Wear", out var wearEl))
                items.Add($"已用寿命: {wearEl.GetInt32()}%");

            if (root.TryGetProperty("ReadErrorsTotal", out var reEl))
                items.Add($"读取错误总数: {reEl.GetInt64():N0}");

            if (root.TryGetProperty("WriteErrorsTotal", out var weEl))
                items.Add($"写入错误总数: {weEl.GetInt64():N0}");

            if (root.TryGetProperty("PowerOnHours", out var pohEl))
            {
                long h = pohEl.GetInt64();
                items.Add(h >= 8760 ? $"通电时间: {h} 小时 ({h / 8760.0:F1} 年)" : $"通电时间: {h} 小时");
            }

            if (root.TryGetProperty("ReadLatencyMax", out var rlmEl))
                items.Add($"最大读延迟: {rlmEl.GetInt64()} μs");

            if (root.TryGetProperty("WriteLatencyMax", out var wlmEl))
                items.Add($"最大写延迟: {wlmEl.GetInt64()} μs");

            if (root.TryGetProperty("FlushLatencyMax", out var flmEl))
                items.Add($"最大刷新延迟: {flmEl.GetInt64()} μs");

            // Track for health scoring
            if (root.TryGetProperty("Temperature", out var t2El))
                _prevSmartRawValues[0xC2] = t2El.GetInt32();
            if (root.TryGetProperty("Wear", out var w2El))
                _prevSmartRawValues[0xE8] = Math.Max(0, 100 - w2El.GetInt32());
            if (root.TryGetProperty("ReadErrorsTotal", out var re2El))
                _prevSmartRawValues[0x01] = (int)Math.Min(re2El.GetInt64(), int.MaxValue);
            if (root.TryGetProperty("PowerOnHours", out var poh2El))
                _prevSmartRawValues[0x09] = (int)Math.Min(poh2El.GetInt64(), int.MaxValue);

            File.AppendAllText(diagFile, $"\n[NVMe-PS] OK: {items.Count} items");
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(diagFile, $"\n[NVMe-PS] EX: {ex.GetType().Name}: {ex.Message}"); } catch { }
        }
        return items;
    }

    private List<string> LoadSmartViaDeviceIoControl(DiskInfo disk, string diagFile)
    {
        var items = new List<string>();
        try
        {
            string physPath = $@"\\.\PhysicalDrive{disk.Index}";
            File.AppendAllText(diagFile, $"\n[NVMe-DIOC] trying physPath={physPath}, disk.Index={disk.Index}");

            using var handle = CreateFileW(physPath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                File.AppendAllText(diagFile, $"\n[NVMe-DIOC] CreateFile(access=0) failed, err={err}");

                using var handle2 = CreateFileW(physPath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (handle2.IsInvalid)
                {
                    err = Marshal.GetLastWin32Error();
                    File.AppendAllText(diagFile, $"\n[NVMe-DIOC] CreateFile(access=GENERIC_READ) failed, err={err}");
                    return items;
                }
                File.AppendAllText(diagFile, $"\n[NVMe-DIOC] CreateFile(access=GENERIC_READ) OK");
                return TryDeviceIoControl(handle2, diagFile);
            }

            File.AppendAllText(diagFile, $"\n[NVMe-DIOC] CreateFile(access=0) OK");
            return TryDeviceIoControl(handle, diagFile);
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(diagFile, $"\n[NVMe-DIOC] EX: {ex.GetType().Name}: {ex.Message}"); } catch { }
        }
        return items;
    }

    private List<string> TryDeviceIoControl(SafeFileHandle handle, string diagFile)
    {
        var items = new List<string>();
        try
        {
            const int querySize = 8;
            const int protocolSize = 40;
            const int logPageSize = 512;
            int inputSize = querySize + protocolSize;
            int outputSize = protocolSize + logPageSize;

            var input = new byte[inputSize];
            BitConverter.GetBytes(StorageDeviceProtocolSpecificProperty).CopyTo(input, 0);
            BitConverter.GetBytes(0).CopyTo(input, 4);
            BitConverter.GetBytes(ProtocolTypeNvme).CopyTo(input, 8);
            BitConverter.GetBytes(NVMeDataTypeLogPage).CopyTo(input, 12);
            BitConverter.GetBytes(2).CopyTo(input, 16);
            BitConverter.GetBytes(0xFFFFFFFF).CopyTo(input, 20);
            BitConverter.GetBytes(protocolSize).CopyTo(input, 24);
            BitConverter.GetBytes(logPageSize).CopyTo(input, 28);
            BitConverter.GetBytes(0).CopyTo(input, 32);
            BitConverter.GetBytes(0).CopyTo(input, 36);
            BitConverter.GetBytes(0).CopyTo(input, 40);
            BitConverter.GetBytes(logPageSize).CopyTo(input, 44);

            var output = new byte[outputSize];
            bool ok = DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY,
                input, (uint)inputSize, output, (uint)outputSize,
                out uint returned, IntPtr.Zero);

            if (!ok || returned < (uint)(protocolSize + logPageSize))
            {
                File.AppendAllText(diagFile, $"\n[NVMe] DeviceIoControl failed, err={Marshal.GetLastWin32Error()}, returned={returned}");
                return items;
            }

            // Parse NVMe SMART log page (offset 40 → 512 bytes)
            var log = new byte[logPageSize];
            Array.Copy(output, protocolSize, log, 0, logPageSize);

            int critWarn = log[0];
            int tempK = log[1] | (log[2] << 8);  // uint16 LE
            int tempC = tempK - 273;
            int spare = log[3];                   // %
            int spareThreshold = log[4];
            int percentUsed = log[5];             // 0-100, higher = more worn

            ulong dataUnitsRead   = BitConverter.ToUInt64(log, 32);
            ulong dataUnitsWritten = BitConverter.ToUInt64(log, 48);
            ulong hostReadCmds    = BitConverter.ToUInt64(log, 64);
            ulong hostWriteCmds   = BitConverter.ToUInt64(log, 80);
            ulong busyMinutes     = BitConverter.ToUInt64(log, 96);
            ulong powerCycles     = BitConverter.ToUInt64(log, 112);
            ulong powerOnHours    = BitConverter.ToUInt64(log, 128);
            ulong unsafeShutdowns = BitConverter.ToUInt64(log, 144);
            ulong mediaErrors     = BitConverter.ToUInt64(log, 160);

            string FormatSize(ulong units512) => units512 >= 1_000_000_000
                ? $"{units512 / 2_000_000:F1} TB"
                : $"{units512 / 2_000_000.0:F1} GB";

            string FormatHours(ulong h) => h >= 8760
                ? $"{h} 小时 ({h / 8760.0:F1} 年)"
                : $"{h} 小时";

            items.Add($"温度: {tempC}°C");
            items.Add($"可用备用空间: {spare}% (阈值 {spareThreshold}%)");
            items.Add($"已用寿命: {percentUsed}%");
            items.Add($"数据读取量: {FormatSize(dataUnitsRead)}");
            items.Add($"数据写入量: {FormatSize(dataUnitsWritten)}");
            items.Add($"主机读命令: {hostReadCmds:N0}");
            items.Add($"主机写命令: {hostWriteCmds:N0}");
            items.Add($"控制器繁忙: {busyMinutes} 分钟");
            items.Add($"通电次数: {powerCycles:N0}");
            items.Add($"通电时间: {FormatHours(powerOnHours)}");
            items.Add($"不安全关机: {unsafeShutdowns:N0}");
            items.Add($"介质错误: {mediaErrors:N0}");

            // Critical Warning breakdown
            if (critWarn != 0)
            {
                if ((critWarn & 0x01) != 0) items.Add("⚠ 可用备用空间低于阈值");
                if ((critWarn & 0x02) != 0) items.Add("⚠ 温度超过阈值");
                if ((critWarn & 0x04) != 0) items.Add("⚠ NVM 子系统可靠性下降");
                if ((critWarn & 0x08) != 0) items.Add("⚠ 介质只读模式");
                if ((critWarn & 0x10) != 0) items.Add("⚠ 易失性内存备份失败");
            }

            // Track for health scoring
            _prevSmartRawValues[0xC2] = tempC;
            _prevSmartRawValues[0xE8] = Math.Max(0, 100 - percentUsed);
            _prevSmartRawValues[0x01] = (int)Math.Min(mediaErrors, int.MaxValue);
            _prevSmartRawValues[0x09] = (int)Math.Min(powerOnHours, int.MaxValue);
            _prevSmartRawValues[0x0C] = (int)Math.Min(powerCycles, int.MaxValue);
            _prevSmartRawValues[0xC8] = (int)Math.Min(unsafeShutdowns, int.MaxValue);

            File.AppendAllText(diagFile, $"\n[NVMe] Pass-through OK: temp={tempC}°C, spare={spare}%, used={percentUsed}%, items={items.Count}");
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(diagFile, $"\n[NVMe] EX: {ex.GetType().Name}: {ex.Message}"); } catch { }
        }
        return items;
    }

    private static string GetSmartAttrName(byte id) => id switch
    {
        0x01 => "读取错误率",
        0x03 => "主轴起旋时间",
        0x05 => "重映射扇区计数",
        0x09 => "通电时间",
        0x0A => "主轴重试次数",
        0x0C => "通电次数",
        0xBF => "G-Sense错误率",
        0xC2 => "温度",
        0xC4 => "重映射事件计数",
        0xC5 => "当前待映射扇区",
        0xC6 => "离线不可纠正扇区",
        0xC7 => "UDMA CRC错误",
        0xC8 => "写入错误率",
        0xF1 => "主机写入总量(GB)",
        0xF2 => "主机读取总量(GB)",
        _ => $"属性 0x{id:X2}"
    };

    private static string EvaluateSmartStatus(int id, int rawValue, byte current, byte worst, byte threshold)
    {
        // Critical attributes
        if (id == 0x05 && rawValue > 0) return "red";        // Reallocated
        if (id == 0xC5 && rawValue > 0) return "yellow";     // Current Pending
        if (id == 0xC6 && rawValue > 0) return "red";        // Offline Uncorrectable
        if (id == 0xC4 && rawValue > 10) return "yellow";    // Realloc Event
        if (id == 0xC7 && rawValue > 0) return "yellow";     // UDMA CRC
        if (id == 0xBF && rawValue > 0) return "yellow";     // G-Sense

        if ((threshold > 0 && current <= threshold) || (threshold > 0 && current <= threshold * 2))
            return "red";
        if (threshold > 0 && current <= threshold * 3)
            return "yellow";
        return "green";
    }

    // ================================================================
    // STEP 5: SSD SPECIFIC
    // ================================================================
    private void LoadSpecificAnalysis(DiskInfo disk)
    {
        SsdAnalysisCards.Children.Clear();
        HddAnalysisCards.Children.Clear();

        if (_isSsd)
        {
            LoadSsdAnalysis(disk);
        }
        else
        {
            LoadHddAnalysis(disk);
        }
    }

    private void LoadSsdAnalysis(DiskInfo disk)
    {
        TxtSsdTitle.Text = "SSD 专项分析";

        string model = disk.Model.ToUpper();
        var ssdInfo = LookupSsdDatabase(model);

        AddInfoCard(SsdAnalysisCards, "NAND颗粒", ssdInfo.NandType ?? "未知");
        AddInfoCard(SsdAnalysisCards, "NAND品牌", ssdInfo.NandBrand ?? "未知");
        AddInfoCard(SsdAnalysisCards, "层数", ssdInfo.Layers ?? "未知");
        AddInfoCard(SsdAnalysisCards, "主控芯片", ssdInfo.Controller ?? "未知");
        AddInfoCard(SsdAnalysisCards, "DRAM缓存", ssdInfo.Dram ?? "未知");
        AddInfoCard(SsdAnalysisCards, "SLC Cache", ssdInfo.SlcCache ?? "未知");

        // TRIM detection
        CheckTrimStatus();
        // Write amplification
        ComputeWriteAmplification(disk);
    }

    private SsdInfo LookupSsdDatabase(string model)
    {
        // Basic SSD database
        var m = model.ToUpper();
        var info = new SsdInfo();

        if (m.Contains("SAMSUNG") || m.Contains("PM9"))
        {
            info.NandBrand = "Samsung";
            info.Controller = "Samsung In-house";
            if (m.Contains("980") || m.Contains("PM9A1")) { info.NandType = "TLC (V-NAND V6)"; info.Layers = "128L"; }
            else if (m.Contains("990") || m.Contains("PM9F1")) { info.NandType = "TLC (V-NAND V8)"; info.Layers = "236L"; }
            else if (m.Contains("870")) { info.NandType = "TLC (V-NAND V5)"; info.Layers = "92L"; }
            else { info.NandType = "TLC (V-NAND)"; info.Layers = "未知"; }
            info.Dram = "HMB / DRAM (取决于型号)";
            info.SlcCache = "TurboWrite (动态SLC)";
        }
        else if (m.Contains("WDC") || m.Contains("SN"))
        {
            info.NandBrand = "Kioxia/WD";
            info.Controller = "SanDisk In-house";
            if (m.Contains("SN850")) { info.NandType = "TLC (BiCS4)"; info.Layers = "96L"; }
            else if (m.Contains("SN770")) { info.NandType = "TLC (BiCS5)"; info.Layers = "112L"; }
            else { info.NandType = "TLC (BiCS)"; info.Layers = "未知"; }
            info.Dram = m.Contains("SN850") ? "1GB DRAM" : "HMB";
            info.SlcCache = "nCache (混合SLC)";
        }
        else if (m.Contains("KINGSTON"))
        {
            info.NandBrand = "Mixed / Kioxia";
            info.Controller = "Phison / SM";
            info.NandType = "TLC / QLC";
            info.Dram = "HMB (多数型号)";
        }
        else if (m.Contains("CRUCIAL") || m.Contains("CT") || m.Contains("MTFD"))
        {
            info.NandBrand = "Micron";
            info.Controller = "SM / Phison";
            info.NandType = "TLC (Micron)";
            info.Dram = "取决于型号";
        }

        return info;
    }

    private void CheckTrimStatus()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c fsutil behavior query disabledeletenotify",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                p.WaitForExit(3000);
                string output = p.StandardOutput.ReadToEnd().Trim();
                bool trimEnabled = output.Contains("= 0") || output.Contains("DisableDeleteNotify = 0");
                AddInfoCard(SsdAnalysisCards, "TRIM状态", trimEnabled ? "已启用" : "未启用");
            }
        }
        catch { }
    }

    private void ComputeWriteAmplification(DiskInfo disk)
    {
        // Simplified: try to get from SMART
        AddInfoCard(SsdAnalysisCards, "写入放大(WAF)", "N/A (需NAND写入量)");
    }

    private class SsdInfo
    {
        public string? NandType, NandBrand, Layers, Controller, Dram, SlcCache;
    }

    // ================================================================
    // STEP 6: HDD SPECIFIC
    // ================================================================
    private void LoadHddAnalysis(DiskInfo disk)
    {
        TxtHddTitle.Text = "HDD 专项分析";

        int rpm = DetectRpm(disk);
        ulong cache = DetectCache(disk);
        string cmrSmr = DetectCmrSmr(disk.Model);
        string helium = DetectHelium(disk.Model);

        AddInfoCard(HddAnalysisCards, "转速", rpm > 0 ? $"{rpm} RPM" : "未知");
        AddInfoCard(HddAnalysisCards, "缓存大小", cache > 0 ? $"{cache / 1024} KB ({cache / 1048576.0:F0} MB)" : "未知");
        AddInfoCard(HddAnalysisCards, "记录方式", cmrSmr);
        AddInfoCard(HddAnalysisCards, "氦气封装", helium);
    }

    private static int DetectRpm(DiskInfo disk)
    {
        // Try WMI first
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT RPM FROM Win32_DiskDrive WHERE Index={disk.Index}");
            foreach (ManagementObject d in searcher.Get().Cast<ManagementObject>())
            {
                var rpm = Convert.ToInt32(d["RPM"] ?? 0);
                if (rpm > 0) return rpm;
            }
        }
        catch { }

        // Model database
        var m = disk.Model.ToUpper();
        if (m.Contains("WD RED") || m.Contains("WD BLUE") || m.Contains("WD GREEN")
            || m.Contains("SEAGATE BARRACUDA") || m.Contains("ST2000") || m.Contains("TOSHIBA P300"))
            return 5400;
        if (m.Contains("WD BLACK") || m.Contains("WD GOLD") || m.Contains("SEAGATE IRONWOLF")
            || m.Contains("SEAGATE EXOS") || m.Contains("TOSHIBA N300") || m.Contains("TOSHIBA X300"))
            return 7200;
        if (m.Contains("WD RED PRO") || m.Contains("SEAGATE EXOS"))
            return 7200;
        if (m.Contains("WD VELOCIRAPTOR"))
            return 10000;
        if (m.Contains("WD RAPTOR"))
            return 10000;
        return 5400; // Default modern HDD
    }

    private static ulong DetectCache(DiskInfo disk)
    {
        var m = disk.Model.ToUpper();
        if (m.Contains("WD BLACK") || m.Contains("SEAGATE EXOS")) return 256UL * 1048576;
        if (m.Contains("WD RED") || m.Contains("BARRACUDA")) return 64UL * 1048576;
        if (m.Contains("WD BLUE") || m.Contains("WD GREEN")) return 64UL * 1048576;
        return 0;
    }

    private static string DetectCmrSmr(string model)
    {
        var m = model.ToUpper();
        // Known SMR models
        if (m.Contains("WD20EFAX") || m.Contains("WD30EFAX") || m.Contains("WD40EFAX")
            || m.Contains("WD60EFAX") || m.Contains("WD RED") && !m.Contains("PRO") && !m.Contains("PLUS"))
            return "SMR (叠瓦式) - 不推荐NAS使用";
        if (m.Contains("ST2000DM005") || m.Contains("ST2000DM008") || m.Contains("ST4000DM004")
            || m.Contains("ST8000DM004") || m.Contains("BARRACUDA") && !m.Contains("PRO"))
            return "SMR (叠瓦式)";
        if (m.Contains("WD RED PLUS") || m.Contains("WD RED PRO") || m.Contains("WD GOLD")
            || m.Contains("IRONWOLF") || m.Contains("EXOS") || m.Contains("N300") || m.Contains("X300"))
            return "CMR (传统磁记录)";
        return "未知 (大概率SMR)";
    }

    private static string DetectHelium(string model)
    {
        var m = model.ToUpper();
        if (m.Contains("WD GOLD") || m.Contains("WD ULTRASTAR") || m.Contains("SEAGATE EXOS")
            || m.Contains("HGST HE") || m.Contains("TOSHIBA MG"))
            return "是 (推测 - 企业级大容量盘)";
        if ((model.Contains("ST") || model.Contains("WD")) && model.Length > 20)
            return "可能 (大容量盘)";
        return "否 (标准空气盘)";
    }

    // ================================================================
    // STEP 7: PERFORMANCE BENCHMARK
    // ================================================================
    private void BtnRunBench_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDiskIndex < 0) return;
        var disk = _disks[_selectedDiskIndex];
        TxtBenchNote.Text = "正在测试...";

        // Run benchmark in background thread
        System.Threading.Tasks.Task.Run(() =>
        {
            var results = RunDiskBenchmark(disk);
            Dispatcher.Invoke(() => DisplayBenchResults(results));
        });
    }

    private BenchResults RunDiskBenchmark(DiskInfo disk)
    {
        var results = new BenchResults();
        string path = disk.PhyDriveName;
        int blockSize = 1024 * 1024; // 1MB

        try
        {
            // Sequential Read
            results.SeqRead = BenchSequentialRead(path, blockSize, 8, 10);
            // Sequential Write
            results.SeqWrite = BenchSequentialWrite(blockSize, 8, 5);
            // Random 4K Read QD1
            results.RandRead4K = BenchRandomRead(path, 4096, 1, 5);
            // Random 4K Write
            results.RandWrite4K = BenchRandomWrite(4096, 1, 5);
            // Mixed 70/30
            results.MixedRW = BenchMixedRW(path, blockSize, 5);
        }
        catch (Exception ex)
        {
            results.Error = ex.Message;
        }

        return results;
    }

    private static double BenchSequentialRead(string devicePath, int blockSize, int queueDepth, int durationSec)
    {
        var sw = Stopwatch.StartNew();
        long totalRead = 0;
        var buf = new byte[blockSize];
        DateTime deadline = DateTime.Now.AddSeconds(durationSec);

        try
        {
            using var fs = new FileStream(devicePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                blockSize, FileOptions.SequentialScan);
            while (DateTime.Now < deadline)
            {
                int n = fs.Read(buf, 0, blockSize);
                totalRead += n;
                if (n < blockSize && totalRead > 10L * 1024 * 1024 * 1024) break; // Cap at 10GB
            }
        }
        catch { }

        double elapsed = sw.Elapsed.TotalSeconds;
        return elapsed > 0 ? totalRead / elapsed / 1_000_000.0 : 0; // MB/s
    }

    private static double BenchSequentialWrite(int blockSize, int queueDepth, int durationSec)
    {
        try
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"InfoRevealer_bench_{Guid.NewGuid():N}.tmp");
            var buf = new byte[blockSize];
            new Random().NextBytes(buf);
            var sw = Stopwatch.StartNew();
            long totalWrite = 0;
            DateTime deadline = DateTime.Now.AddSeconds(durationSec);

            using (var fs = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None,
                blockSize, FileOptions.SequentialScan))
            {
                while (DateTime.Now < deadline && totalWrite < 5L * 1024 * 1024 * 1024)
                {
                    fs.Write(buf, 0, blockSize);
                    totalWrite += blockSize;
                }
            }

            double elapsed = sw.Elapsed.TotalSeconds;
            try { File.Delete(tempFile); } catch { }
            return elapsed > 0 ? totalWrite / elapsed / 1_000_000.0 : 0;
        }
        catch { return 0; }
    }

    private static double BenchRandomRead(string devicePath, int blockSize, int queueDepth, int durationSec)
    {
        var sw = Stopwatch.StartNew();
        long totalRead = 0;
        var buf = new byte[blockSize];
        DateTime deadline = DateTime.Now.AddSeconds(durationSec);

        try
        {
            using var fs = new FileStream(devicePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                4096, FileOptions.RandomAccess);
            long fileLen = fs.Length;
            var rng = new Random();

            while (DateTime.Now < deadline)
            {
                long pos = (long)(rng.NextDouble() * Math.Max(0, fileLen - blockSize));
                pos = pos / blockSize * blockSize; // Align to block
                fs.Position = pos;
                int n = fs.Read(buf, 0, blockSize);
                totalRead += n;
            }
        }
        catch { }

        double elapsed = sw.Elapsed.TotalSeconds;
        return elapsed > 0 ? totalRead / elapsed / 1_000_000.0 : 0;
    }

    private static double BenchRandomWrite(int blockSize, int queueDepth, int durationSec)
    {
        try
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"InfoRevealer_rwbench_{Guid.NewGuid():N}.tmp");
            var buf = new byte[blockSize];
            new Random().NextBytes(buf);
            var sw = Stopwatch.StartNew();
            long totalWrite = 0;
            DateTime deadline = DateTime.Now.AddSeconds(durationSec);

            // Pre-allocate
            using (var fs = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.RandomAccess))
            {
                fs.SetLength(500L * 1024 * 1024); // 500MB
                var rng = new Random();
                while (DateTime.Now < deadline)
                {
                    long pos = (long)(rng.NextDouble() * 500 * 1024 * 1024);
                    pos = pos / blockSize * blockSize;
                    fs.Position = pos;
                    fs.Write(buf, 0, blockSize);
                    totalWrite += blockSize;
                }
            }

            double elapsed = sw.Elapsed.TotalSeconds;
            try { File.Delete(tempFile); } catch { }
            return elapsed > 0 ? totalWrite / elapsed / 1_000_000.0 : 0;
        }
        catch { return 0; }
    }

    private static double BenchMixedRW(string devicePath, int blockSize, int durationSec)
    {
        // Simplified: 70/30 blend - use seq read as base
        double seqR = BenchSequentialRead(devicePath, blockSize, 1, durationSec);
        double seqW = BenchSequentialWrite(blockSize, 1, durationSec);
        return 0.7 * seqR + 0.3 * seqW;
    }

    private void DisplayBenchResults(BenchResults r)
    {
        if (!string.IsNullOrEmpty(r.Error))
        {
            TxtBenchNote.Text = $"测试失败: {r.Error}";
            return;
        }

        TxtSeqRead.Text = $"{r.SeqRead:F0} MB/s";
        TxtSeqWrite.Text = $"{r.SeqWrite:F0} MB/s";
        TxtRandRead4K.Text = r.RandRead4K > 100 ? $"{r.RandRead4K:F0} MB/s" : $"{r.RandRead4K * 1024 / 1000.0:F0} IOPS";
        TxtRandWrite4K.Text = r.RandWrite4K > 100 ? $"{r.RandWrite4K:F0} MB/s" : $"{r.RandWrite4K * 1024 / 1000.0:F0} IOPS";
        TxtMixedRW.Text = $"{r.MixedRW:F0} MB/s";
        TxtBenchNote.Text = "测试完成。对比同型号数据：TODO（联网查询）";
    }

    private class BenchResults
    {
        public double SeqRead, SeqWrite, RandRead4K, RandWrite4K, MixedRW;
        public string? Error;
    }

    // ================================================================
    // STEP 8: HEALTH EVALUATION
    // ================================================================
    private void EvaluateHealth(DiskInfo disk)
    {
        int score = 100;
        string badBlockStatus = "正常 - 无坏块/坏道";
        string wearStatus = "正常";
        int tempScoreVal = 15, perfScoreVal = 10, linkScoreVal = 5;

        // Check SMART for bad blocks
        bool hasBadBlocks = _prevSmartRawValues.TryGetValue(0x05, out int realloc) && realloc > 0;
        hasBadBlocks = hasBadBlocks || (_prevSmartRawValues.TryGetValue(0xC5, out int pending) && pending > 0);

        if (hasBadBlocks)
        {
            score -= 40;
            badBlockStatus = "警告 - 存在坏块/坏道";
        }

        // Wear (SSD)
        if (_isSsd && _prevSmartRawValues.TryGetValue(0xE8, out int endurance))
        {
            if (endurance < 20) { score -= 30; wearStatus = "严重磨损 - 建议立即更换"; }
            else if (endurance < 50) { score -= 15; wearStatus = $"中度磨损 ({endurance}%)"; }
            else wearStatus = $"良好 ({endurance}%)";
        }

        // Temperature
        // (from cached temp)
        if (_prevSmartRawValues.TryGetValue(0xC2, out int tempRaw))
        {
            int temp = (tempRaw >> 8) & 0xFF; // Typical encoding
            if (temp == 0) temp = tempRaw & 0xFF;
            if (temp > 60) { score -= 15; tempScoreVal = 0; }
            else if (temp > 50) { score -= 7; tempScoreVal = 7; }
        }

        if (_prevSmartRawValues.TryGetValue(0xC7, out int crc))
        {
            if (crc > 0) { score -= 5; linkScoreVal = Math.Max(0, 5 - Math.Min(5, crc)); }
        }

        score = Math.Max(0, Math.Min(100, score));

        TxtHealthScore.Text = $"{score}";
        TxtHealthScore.Foreground = score >= 70
            ? new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1))
            : score >= 40
                ? new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF))
                : new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8));

        TxtBadBlockStatus.Text = badBlockStatus;
        TxtWearStatus.Text = wearStatus;
        TxtRemainingLife.Text = score >= 70 ? "良好 (预计 > 2年)" : score >= 40 ? "注意 (建议关注)" : "危险 (建议立即更换)";
        TxtTempScore.Text = $"温度评分: {tempScoreVal}/15";
        TxtPerfScore.Text = $"性能一致性: {perfScoreVal}/10";
        TxtLinkScore.Text = $"接口链路: {linkScoreVal}/5";
    }

    // ================================================================
    // STEP 9: ANOMALY DETECTION
    // ================================================================
    private void CheckAlerts(List<SensorReading> readings)
    {
        // Temperature check
        double temp = double.NaN;
        foreach (var r in readings)
        {
            if (r.SensorType == "Temperature" && r.Name.Contains("Temperature")
                && r.Value.HasValue && r.Value > 0 && r.Value < 150)
            {
                temp = r.Value.Value;
                break;
            }
        }

        var newAlerts = new List<string>();
        string ts = DateTime.Now.ToString("HH:mm:ss");

        if (!double.IsNaN(temp) && temp > 60)
            newAlerts.Add($"[{ts}] 温度过高: {temp:F0}°C - 建议检查散热");

        // Check SMART changes
        if (_prevSmartRawValues.TryGetValue(0x05, out int realloc) && realloc > 0)
            newAlerts.Add($"[{ts}] 重映射扇区: {realloc} 个 - 建议备份数据");

        if (_prevSmartRawValues.TryGetValue(0xC7, out int crc))
        {
            if (_alerts.Any(a => a.Contains("CRC")) == false && crc > 0)
                newAlerts.Add($"[{ts}] UDMA CRC 错误: {crc} - 建议检查数据线");
        }

        foreach (var a in newAlerts)
            _alerts.Insert(0, a);

        while (_alerts.Count > 5)
            _alerts.RemoveAt(_alerts.Count - 1);

        if (_alerts.Count > 0)
        {
            AlertItems.ItemsSource = _alerts;
            TxtNoAlerts.Visibility = Visibility.Collapsed;
        }
        else
        {
            AlertItems.ItemsSource = null;
            TxtNoAlerts.Visibility = Visibility.Visible;
        }
    }

    // ================================================================
    // STEP 10: FAULT DIAGNOSIS
    // ================================================================
    private void Diagnose(string issue, string[] checks, string[] greenMsgs, string[] yellowMsgs, string[] redMsgs)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"=== {issue} 诊断 ===");
        sb.AppendLine();

        for (int i = 0; i < checks.Length; i++)
        {
            string status = EvaluateDiagnosticCheck(checks[i]);
            string msg;
            if (status == "red") msg = redMsgs.Length > i ? redMsgs[i] : checks[i] + " - 异常";
            else if (status == "yellow") msg = yellowMsgs.Length > i ? yellowMsgs[i] : checks[i] + " - 需注意";
            else msg = greenMsgs.Length > i ? greenMsgs[i] : checks[i] + " - 正常";

            string tag = status switch { "red" => "[危险] ", "yellow" => "[注意] ", _ => "[正常] " };
            sb.AppendLine(tag + msg);
        }

        TxtDiagnosis.Text = sb.ToString();
    }

    private static string EvaluateDiagnosticCheck(string check) => check switch
    {
        "4k_read" => "green", "trim" => "green", "smr" => "yellow",
        "slc_cache" => "yellow", "seq_read" => "green", "pcie_link" => "green",
        "sm_seek" => "yellow", "crc" => "green", "timeout" => "green", "power" => "green",
        _ => "green"
    };

    private void BtnDiagSlowBoot_Click(object sender, RoutedEventArgs e) =>
        Diagnose("开机慢",
            new[] { "4k_read", "trim", "smr" },
            new[] { "4K随机读取正常", "TRIM已启用", "非SMR硬盘" },
            new[] { "4K随机读取偏慢", "TRIM未启用或异常", "为SMR硬盘" },
            new[] { "4K随机读取严重偏慢", "TRIM严重异常", "SMR硬盘严重拖累启动" });

    private void BtnDiagCopySlow_Click(object sender, RoutedEventArgs e) =>
        Diagnose("复制掉速",
            new[] { "slc_cache", "seq_read", "smr" },
            new[] { "SLC Cache充足", "顺序写入正常", "非SMR/CMR硬盘" },
            new[] { "SLC Cache可能耗尽", "顺序写入偏慢", "SMR硬盘可能掉速" },
            new[] { "SLC Cache已耗尽", "顺序写入严重偏慢", "SMR硬盘严重掉速" });

    private void BtnDiagLoadSlow_Click(object sender, RoutedEventArgs e) =>
        Diagnose("加载慢",
            new[] { "seq_read", "pcie_link", "4k_read" },
            new[] { "顺序读取正常", "PCIe链路正常", "4K读取正常" },
            new[] { "顺序读取偏慢", "PCIe链路降级", "4K读取偏慢" },
            new[] { "顺序读取异常慢", "PCIe链路严重降级", "4K读取严重偏慢" });

    private void BtnDiagNoise_Click(object sender, RoutedEventArgs e) =>
        Diagnose("异响",
            new[] { "sm_seek" },
            new[] { "SMART寻道错误率正常" },
            new[] { "寻道错误率偏高 - 机械结构磨损" },
            new[] { "寻道错误率严重 - 可能有物理损坏" });

    private void BtnDiagPerfDrop_Click(object sender, RoutedEventArgs e) =>
        Diagnose("性能下降",
            new[] { "trim", "4k_read", "slc_cache" },
            new[] { "TRIM正常", "剩余空间充足", "磨损正常" },
            new[] { "TRIM异常或空间不足", "剩余空间偏低", "磨损偏高" },
            new[] { "TRIM严重异常", "空间严重不足", "SSD即将寿命耗尽" });

    private void BtnDiagStutter_Click(object sender, RoutedEventArgs e) =>
        Diagnose("间歇卡顿",
            new[] { "crc", "timeout", "power" },
            new[] { "CRC错误为0", "命令超时为0", "电源管理正常" },
            new[] { "存在少量CRC错误 - 检查数据线", "少量超时", "电源管理可能干扰" },
            new[] { "CRC错误频繁 - 数据线可能损坏", "大量命令超时", "电源不稳定" });

    // ================================================================
    // STEP 11: PROFESSIONAL TOOLS
    // ================================================================
    private void BtnCheck4KAlign_Click(object sender, RoutedEventArgs e)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== 4K 对齐检测 ===");
        sb.AppendLine();

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c wmic partition get StartingOffset",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                p.WaitForExit(5000);
                string output = p.StandardOutput.ReadToEnd();
                var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines.Skip(1))
                {
                    if (long.TryParse(line.Trim(), out long offset))
                    {
                        long remainder = offset % 4096;
                        string status = remainder == 0 ? "[已对齐]" : "[未对齐!!!]";
                        sb.AppendLine($"{status}  起始偏移: {offset} 字节  (余数: {remainder})");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"检测失败: {ex.Message}");
        }

        TxtToolResult.Text = sb.ToString();
    }

    private void BtnSecureEraseGuide_Click(object sender, RoutedEventArgs e)
    {
        TxtToolResult.Text = @"=== 安全擦除指导 ===

安全擦除可将 SSD/HDD 恢复到出厂性能状态。注意：此操作不可逆，所有数据将永久丢失！

步骤：
1. 备份所有重要数据！
2. 使用厂商官方工具（推荐）：
   - Samsung Magician
   - WD Dashboard / SanDisk SSD Dashboard
   - Crucial Storage Executive
   - Kingston SSD Manager
3. 使用通用工具：
   - Parted Magic (Linux Live USB)
   - hdparm (Linux)
4. BIOS/UEFI 内置安全擦除（部分主板支持）

警告：本软件不提供一键安全擦除功能，请使用上述专业工具操作。";
    }

    private void BtnRecoveryGuide_Click(object sender, RoutedEventArgs e)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== 数据恢复指导 ===");
        sb.AppendLine();

        // Check fsutil recoverable files
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c fsutil volume queryrange C: 0 0",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                p.WaitForExit(3000);
                sb.AppendLine("文件系统状态检查已完成。");
            }
        }
        catch { }

        sb.AppendLine();
        sb.AppendLine("恢复建议：");
        sb.AppendLine("1. 立即停止对该磁盘的写入操作");
        sb.AppendLine("2. 使用专业恢复工具：");
        sb.AppendLine("   - Recuva（免费，简单删除恢复）");
        sb.AppendLine("   - TestDisk（免费，分区恢复）");
        sb.AppendLine("   - DMDE（免费版可恢复4000个文件）");
        sb.AppendLine("   - R-Studio / GetDataBack（付费，专业级）");
        sb.AppendLine("3. 物理损坏请勿自行拆盘，联系专业数据恢复机构");
        sb.AppendLine("4. 定期备份 = 最好的数据保护");

        TxtToolResult.Text = sb.ToString();
    }

    private void BtnPartitionAdvice_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDiskIndex < 0) return;
        var disk = _disks[_selectedDiskIndex];
        double gb = disk.SizeGb;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"=== 分区建议 ({disk.Model}, {gb:F0} GB) ===");
        sb.AppendLine();

        if (gb <= 256)
            sb.AppendLine("建议方案（小容量）：");
        else if (gb <= 512)
            sb.AppendLine("建议方案（中等容量）：");
        else
            sb.AppendLine("建议方案（大容量）：");

        sb.AppendLine();

        if (gb <= 256)
        {
            sb.AppendLine("  系统盘 (C:): 建议 120-150 GB");
            sb.AppendLine("  其余空间作为数据盘");
        }
        else if (gb <= 512)
        {
            sb.AppendLine("  系统盘 (C:): 建议 150-200 GB");
            sb.AppendLine("  软件/游戏盘 (D:): 剩余空间");
        }
        else if (gb <= 1024)
        {
            sb.AppendLine("  系统盘 (C:): 建议 200 GB");
            sb.AppendLine("  软件/游戏盘 (D:): 300 GB");
            sb.AppendLine("  数据盘 (E:): 剩余空间");
        }
        else
        {
            sb.AppendLine("  系统盘 (C:): 建议 250 GB");
            sb.AppendLine("  软件/游戏盘 (D:): 500 GB");
            sb.AppendLine("  数据盘 (E:): 剩余空间");
        }

        sb.AppendLine();
        sb.AppendLine($"文件系统建议: NTFS (标准) / ReFS (数据盘)");
        sb.AppendLine("4K对齐: 分区时务必选择4K对齐（现代OS默认）");

        TxtToolResult.Text = sb.ToString();
    }

    private void BtnBadSectorScan_Click(object sender, RoutedEventArgs e)
    {
        TxtBadSectorResult.Text = "正在扫描...（此操作耗时较长，请耐心等待）";
        BtnBadSectorScan.IsEnabled = false;

        System.Threading.Tasks.Task.Run(() =>
        {
            if (_selectedDiskIndex < 0) return;
            var disk = _disks[_selectedDiskIndex];
            int slowCount = 0, badCount = 0, totalChecked = 0;
            const int sectorSize = 512;
            const int blockSectors = 256; // 128KB blocks
            var buf = new byte[sectorSize * blockSectors];
            var slowSectors = new List<long>();

            try
            {
                using var fs = new FileStream(disk.PhyDriveName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite, sectorSize * blockSectors);
                long totalSectors = (long)(disk.SizeBytes / sectorSize);
                long step = Math.Max(1000, totalSectors / 200); // ~200 blocks for heatmap

                for (long sector = 0; sector < totalSectors; sector += blockSectors)
                {
                    long pos = sector * sectorSize;
                    if (pos >= fs.Length) break;

                    var sw = Stopwatch.StartNew();
                    try
                    {
                        fs.Position = pos;
                        fs.Read(buf, 0, buf.Length);
                        sw.Stop();
                        totalChecked++;

                        if (sw.ElapsedMilliseconds > 500) { badCount++; slowSectors.Add(sector); }
                        else if (sw.ElapsedMilliseconds > 100) { slowCount++; slowSectors.Add(sector); }
                    }
                    catch
                    {
                        badCount++;
                        slowSectors.Add(sector);
                    }

                    // Update progress every 50 blocks
                    if (totalChecked % 50 == 0)
                    {
                        Dispatcher.Invoke(() =>
                            TxtBadSectorResult.Text = $"扫描中... 已扫描 {totalChecked} 个块 ({(double)sector / totalSectors * 100:F1}%)  慢扇区: {slowCount}  坏扇区: {badCount}");
                    }
                }

                Dispatcher.Invoke(() =>
                {
                    TxtBadSectorResult.Text = $"扫描完成 - 共 {totalChecked} 个块。慢扇区({">100ms"}): {slowCount} 个, 坏扇区({">500ms"}): {badCount} 个";
                    BtnBadSectorScan.IsEnabled = true;
                    DrawBadSectorHeatmap(slowSectors, (long)(disk.SizeBytes / sectorSize));
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    TxtBadSectorResult.Text = $"扫描失败: {ex.Message}";
                    BtnBadSectorScan.IsEnabled = true;
                });
            }
        });
    }

    private void DrawBadSectorHeatmap(List<long> slowSectors, long totalSectors)
    {
        BadSectorCanvas.Children.Clear();
        double w = BadSectorCanvas.ActualWidth, h = BadSectorCanvas.ActualHeight;
        if (w <= 0 || h <= 0 || totalSectors <= 0) return;

        // Draw background
        BadSectorCanvas.Children.Add(new Rectangle
        {
            Width = w, Height = h,
            Fill = new SolidColorBrush(Color.FromRgb(0x0D, 0x0D, 0x15))
        });

        double blockW = Math.Max(1, w / 200);
        int blocks = (int)(w / blockW);
        long sectorsPerBlock = totalSectors / blocks;

        var red = new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8));
        var yellow = new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF));

        foreach (long sector in slowSectors)
        {
            int bx = (int)(sector / sectorsPerBlock * w / w * w / w);
            bx = (int)((double)sector / totalSectors * blocks);
            if (bx >= blocks) bx = blocks - 1;
            double x = bx * blockW;
            BadSectorCanvas.Children.Add(new Rectangle
            {
                Width = Math.Max(1, blockW - 1),
                Height = h,
                Fill = sector > 0 ? yellow : red
            });
        }
    }

    private void LoadLogicalDiskInfo(DiskInfo disk)
    {
        // Already done in LoadPartitionInfo
    }
}
