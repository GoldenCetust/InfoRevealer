using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using InfoRevealer.Models;
using InfoRevealer.Services;
using Microsoft.Win32;

namespace InfoRevealer.Views;

public partial class GpuView : UserControl
{
    private HardwareMonitorService? _hw;
    private bool _staticLoaded;

    // History queues for charts (60s, sampled every 200ms = 300 points)
    private readonly ConcurrentQueue<RealTimePoint> _coreClockHistory = new();
    private readonly ConcurrentQueue<RealTimePoint> _memClockHistory = new();
    private readonly ConcurrentQueue<RealTimePoint> _vramHistory = new();
    private readonly ConcurrentQueue<RealTimePoint> _powerHistory = new();
    private readonly ConcurrentQueue<RealTimePoint> _stressTempHistory = new();
    private readonly ConcurrentQueue<RealTimePoint> _stressFreqHistory = new();
    private readonly ConcurrentQueue<RealTimePoint> _stressPowerHistory = new();

    // V-F samples for silicon analysis
    private readonly List<(double voltage, double freq)> _vfSamples = new();

    // GPU static info cache
    private string _gpuName = "";
    private double _ratedBoostMHz = 0;
    private double _ratedVramMHz = 0;
    private string _gpuVendor = "";  // "NVIDIA" or "AMD" or "Intel"
    private string _memType = "";    // GDDR6X / GDDR6 / GDDR5 etc.

    // Stress test state
    private CancellationTokenSource? _stressCts;
    private DateTime _stressStart;
    private double _stressPeakTemp;
    private double _stressPeakPower;
    private double _stressMinFreq;
    private bool _stressRunning;
    private double _lastPowerValue = -1;
    private double _currentCoreClock;
    private double _currentMemClock;

    // Chart timer
    private System.Timers.Timer? _chartTimer;

    public GpuView() => InitializeComponent();

    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
        hw.SensorsUpdated += OnSensorsUpdated;
        LoadAllStaticInfo();
        _chartTimer = new System.Timers.Timer(200);
        _chartTimer.Elapsed += (_, _) => Dispatcher.Invoke(DrawAllCharts);
        _chartTimer.Start();
    }


    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        _staticLoaded = false;
        _vfSamples.Clear();
        _pcieStaticSearched = false;
        _pcieStatic = (0, 0);
        LoadAllStaticInfo();
        if (_hw != null) OnSensorsUpdated(_hw.GetAllReadings());
    }

    // ── Layer 1: Basic Info ──

    private void LoadAllStaticInfo()
    {
        if (_staticLoaded) return;
        TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");
        LoadWmiGpuInfo();
        LoadDisplayInfo();
        LoadDriverBiosInfo();
        _staticLoaded = true;
    }

    private void LoadWmiGpuInfo()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name,DriverVersion,AdapterRAM,VideoProcessor,PNPDeviceID FROM Win32_VideoController");
            var candidates = new List<(string name, string driver, ulong vramBytes, string videoProc, string pnpId)>();

            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                string rawName = obj["Name"]?.ToString() ?? "";
                string name = CleanGpuName(rawName);
                if (string.IsNullOrEmpty(name))
                    name = CleanGpuName(obj["Caption"]?.ToString() ?? "");
                string driver = obj["DriverVersion"]?.ToString() ?? "--";
                ulong vramBytes = Convert.ToUInt64(obj["AdapterRAM"] ?? 0UL);
                string videoProc = obj["VideoProcessor"]?.ToString() ?? "";
                string pnpId = obj["PNPDeviceID"]?.ToString() ?? "";

                // Filter virtual/non-physical adapters (satisfies any condition → skip)
                bool isVirtual = false;
                if (IsVirtualGpuName(rawName) || (string.IsNullOrEmpty(name) && IsVirtualGpuName(obj["Caption"]?.ToString() ?? "")))
                    isVirtual = true;
                else if (vramBytes == 0)                               // No physical VRAM
                    isVirtual = true;
                else if (string.IsNullOrWhiteSpace(videoProc))         // No real video processor
                    isVirtual = true;
                else if (pnpId.Contains("ROOT\\DISPLAY", StringComparison.OrdinalIgnoreCase)) // MS Basic Display
                    isVirtual = true;

                if (isVirtual) continue;

                candidates.Add((name, driver, vramBytes, videoProc, pnpId));
            }

            int filteredCount;
            try
            {
                using var searcher2 = new ManagementObjectSearcher(
                    "SELECT Name FROM Win32_VideoController");
                filteredCount = searcher2.Get().Count - candidates.Count;
            }
            catch { filteredCount = 0; }

            // Pick the candidate with largest VRAM (real physical GPU)
            (string name, string driver, ulong vramBytes, string videoProc, string pnpId) best;
            if (candidates.Count > 0)
                best = candidates.OrderByDescending(c => c.vramBytes).First();
            else
            {
                // Fallback: no physical GPU found
                _gpuName = "未检测到物理显卡";
                TxtGpuName.Text = _gpuName;
                TxtDriver.Text = "--";
                TxtVramTotal.Text = "--";
                TxtCodename.Text = "--";
                TxtLithography.Text = "--";
                TxtReleaseYear.Text = "--";
                TxtCudaCores.Text = "--";
                TxtTransistors.Text = "--";
                TxtDieSize.Text = "--";
                TxtDxSupport.Text = "--";
                TxtBusWidth.Text = "--";
                TxtBandwidth.Text = "--";
                _ratedBoostMHz = 0;
                _ratedVramMHz = 0;
                _memType = "";
                TxtMemType.Text = "--";
                if (filteredCount > 0)
                    TxtFilteredInfo.Text = $"已过滤 {filteredCount} 个虚拟/非物理适配器";
                return;
            }

            _gpuName = best.name;
            double vramGB = best.vramBytes / 1073741824.0;

            TxtGpuName.Text = _gpuName;
            TxtDriver.Text = best.driver;
            TxtVramTotal.Text = best.vramBytes > 0 ? $"{vramGB:F1} GB" : "--";

            _gpuVendor = _gpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "NVIDIA" :
                         _gpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                         _gpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ? "AMD" :
                         _gpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel" : "";

            var info = LookupGpuInfo(_gpuName);
            TxtCodename.Text = info.codename;
            TxtLithography.Text = info.lithography;
            TxtReleaseYear.Text = info.releaseYear;
            TxtCudaCores.Text = info.cudaCores;
            TxtTransistors.Text = info.transistors;
            TxtDieSize.Text = info.dieSize;
            TxtDxSupport.Text = info.dxSupport;
            TxtBusWidth.Text = info.busWidth;
            TxtBandwidth.Text = info.bandwidth;
            _ratedBoostMHz = info.boostMhz;
            _ratedVramMHz = info.vramMhz;
            _memType = info.vramType;
            TxtMemType.Text = string.IsNullOrEmpty(_memType) ? "--" : _memType;

            TxtFilteredInfo.Text = filteredCount > 0
                ? $"已过滤 {filteredCount} 个虚拟/非物理适配器"
                : "";
        }
        catch { }
    }

    private void LoadDisplayInfo()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT CurrentHorizontalResolution,CurrentVerticalResolution,CurrentRefreshRate,CurrentBitsPerPixel FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                if (obj["CurrentHorizontalResolution"] == null) continue;
                int w = Convert.ToInt32(obj["CurrentHorizontalResolution"]);
                int h = Convert.ToInt32(obj["CurrentVerticalResolution"]);
                int rr = Convert.ToInt32(obj["CurrentRefreshRate"] ?? 0);
                int bpp = Convert.ToInt32(obj["CurrentBitsPerPixel"] ?? 0);
                TxtResolution.Text = $"{w} x {h}";
                TxtRefreshRate.Text = rr > 0 ? $"{rr} Hz" : "--";
                TxtColorDepth.Text = bpp > 0 ? $"{bpp} bit" : "--";
                break;
            }
        }
        catch { }
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\NVIDIA Corporation\Global\GSync");
            bool gsync = key != null;
            TxtSyncStatus.Text = gsync ? "G-Sync 已启用" : "FreeSync 未检测到";
        }
        catch { TxtSyncStatus.Text = "--"; }
    }

    private void LoadDriverBiosInfo()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (key != null)
            {
                foreach (var subName in key.GetSubKeyNames())
                {
                    using var subKey = key.OpenSubKey(subName);
                    if (subKey == null) continue;
                    var vbios = subKey.GetValue("VideoBiosVersion")?.ToString();
                    var vbiosDate = subKey.GetValue("VideoBiosDate")?.ToString();
                    if (!string.IsNullOrEmpty(vbios))
                    {
                        TxtVbios.Text = string.IsNullOrEmpty(vbiosDate) ? vbios : $"{vbios} ({vbiosDate})";
                        break;
                    }
                }
            }
        }
        catch { TxtVbios.Text = "--"; }
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
            if (key != null)
            {
                var hwSchMode = key.GetValue("HwSchMode") as int?;
                TxtHags.Text = hwSchMode == 2 ? "已启用 (2)" :
                               hwSchMode == 1 ? "已禁用 (1)" :
                               hwSchMode == null ? "未设置" : $"未知 ({hwSchMode})";
            }
            else TxtHags.Text = "注册表项不存在";
        }
        catch { TxtHags.Text = "读取失败"; }
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DriverVersion,DriverDate FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                string dv = obj["DriverVersion"]?.ToString() ?? "";
                string dd = obj["DriverDate"]?.ToString() ?? "";
                if (!string.IsNullOrEmpty(dv))
                {
                    TxtDriverVersion.Text = string.IsNullOrEmpty(dd) ? dv :
                        $"{dv} ({dd.Substring(0, Math.Min(10, dd.Length))})";
                }
                break;
            }
        }
        catch { TxtDriverVersion.Text = "--"; }
    }

    // ── Virtual GPU Detection ──

    private static readonly string[] _virtualGpuKeywords =
    [
        "oray", "idd",                    // 向日葵 OrayIddDriver / OraylddDriver
        "virtual", "virtualbox", "vmware", // 虚拟机
        "parsec",                          // 远程游戏
        "rdp", "remote",                   // 远程桌面
        "citrix",                          // Citrix
        "mirror",                          // 镜像驱动
        "indirect display",                // 间接显示驱动 (IddCx)
        "hype-v", "hyperv",                // Hyper-V
    ];

    private static bool IsVirtualGpuName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        var lower = name.ToLowerInvariant();
        foreach (var kw in _virtualGpuKeywords)
            if (lower.Contains(kw, StringComparison.Ordinal))
                return true;
        return false;
    }

    // ── GPU Name Cleaning ──

    private static string CleanGpuName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        // Remove control chars except normal whitespace
        var chars = raw.Where(c => c >= ' ' || c == '\t').ToArray();
        var cleaned = new string(chars);
        // Collapse multiple spaces
        while (cleaned.Contains("  "))
            cleaned = cleaned.Replace("  ", " ");
        // Strip leading/trailing whitespace and quotes
        cleaned = cleaned.Trim().Trim('\'', '"');
        // Filter obviously garbled names: too long without sensible structure
        if (cleaned.Length > 200) cleaned = cleaned[..200];
        return cleaned;
    }

    // ── GPU Database ──

    private static (string codename, string lithography, string releaseYear,
        string cudaCores, string transistors, string dieSize, string dxSupport,
        string busWidth, string bandwidth, double boostMhz, double vramMhz,
        string vramType)
        LookupGpuInfo(string name)
    {
        if (name.Contains("RTX 4090", StringComparison.OrdinalIgnoreCase))
            return ("AD102", "4nm TSMC", "2022", "16384", "76.3B", "608mm²", "12 Ultimate", "384-bit", "1008 GB/s", 2520, 10501, "GDDR6X");
        if (name.Contains("RTX 4080 SUPER", StringComparison.OrdinalIgnoreCase))
            return ("AD103", "4nm TSMC", "2024", "10240", "45.9B", "379mm²", "12 Ultimate", "256-bit", "736 GB/s", 2550, 11501, "GDDR6X");
        if (name.Contains("RTX 4080", StringComparison.OrdinalIgnoreCase))
            return ("AD103", "4nm TSMC", "2022", "9728", "45.9B", "379mm²", "12 Ultimate", "256-bit", "717 GB/s", 2505, 11201, "GDDR6X");
        if (name.Contains("RTX 4070 Ti SUPER", StringComparison.OrdinalIgnoreCase))
            return ("AD103", "4nm TSMC", "2024", "8448", "45.9B", "379mm²", "12 Ultimate", "256-bit", "672 GB/s", 2610, 10501, "GDDR6X");
        if (name.Contains("RTX 4070 Ti", StringComparison.OrdinalIgnoreCase))
            return ("AD104", "4nm TSMC", "2023", "7680", "35.8B", "295mm²", "12 Ultimate", "192-bit", "504 GB/s", 2610, 10501, "GDDR6X");
        if (name.Contains("RTX 4070 SUPER", StringComparison.OrdinalIgnoreCase))
            return ("AD104", "4nm TSMC", "2024", "7168", "35.8B", "295mm²", "12 Ultimate", "192-bit", "504 GB/s", 2475, 10501, "GDDR6X");
        if (name.Contains("RTX 4070", StringComparison.OrdinalIgnoreCase))
            return ("AD104", "4nm TSMC", "2023", "5888", "35.8B", "295mm²", "12 Ultimate", "192-bit", "504 GB/s", 2475, 10501, "GDDR6X");
        if (name.Contains("RTX 4060 Ti", StringComparison.OrdinalIgnoreCase))
            return ("AD106", "4nm TSMC", "2023", "4352", "22.9B", "188mm²", "12 Ultimate", "128-bit", "288 GB/s", 2535, 9001, "GDDR6");
        if (name.Contains("RTX 4060", StringComparison.OrdinalIgnoreCase))
            return ("AD107", "4nm TSMC", "2023", "3072", "18.9B", "159mm²", "12 Ultimate", "128-bit", "272 GB/s", 2460, 8001, "GDDR6");
        if (name.Contains("RTX 3090 Ti", StringComparison.OrdinalIgnoreCase))
            return ("GA102", "8nm Samsung", "2022", "10752", "28.3B", "628mm²", "12 Ultimate", "384-bit", "1008 GB/s", 1860, 10501, "GDDR6X");
        if (name.Contains("RTX 3090", StringComparison.OrdinalIgnoreCase))
            return ("GA102", "8nm Samsung", "2020", "10496", "28.3B", "628mm²", "12 Ultimate", "384-bit", "936 GB/s", 1695, 9751, "GDDR6X");
        if (name.Contains("RTX 3080 Ti", StringComparison.OrdinalIgnoreCase))
            return ("GA102", "8nm Samsung", "2021", "10240", "28.3B", "628mm²", "12 Ultimate", "384-bit", "912 GB/s", 1665, 9501, "GDDR6X");
        if (name.Contains("RTX 3080", StringComparison.OrdinalIgnoreCase))
            return ("GA102", "8nm Samsung", "2020", "8704", "28.3B", "628mm²", "12 Ultimate", "320-bit", "760 GB/s", 1710, 9501, "GDDR6X");
        if (name.Contains("RTX 3070 Ti", StringComparison.OrdinalIgnoreCase))
            return ("GA104", "8nm Samsung", "2021", "6144", "17.4B", "392mm²", "12 Ultimate", "256-bit", "608 GB/s", 1770, 9501, "GDDR6X");
        if (name.Contains("RTX 3070", StringComparison.OrdinalIgnoreCase))
            return ("GA104", "8nm Samsung", "2020", "5888", "17.4B", "392mm²", "12 Ultimate", "256-bit", "448 GB/s", 1725, 7001, "GDDR6");
        if (name.Contains("RTX 3060 Ti", StringComparison.OrdinalIgnoreCase))
            return ("GA104", "8nm Samsung", "2020", "4864", "17.4B", "392mm²", "12 Ultimate", "256-bit", "448 GB/s", 1665, 7001, "GDDR6");
        if (name.Contains("RTX 3060", StringComparison.OrdinalIgnoreCase))
            return ("GA106", "8nm Samsung", "2021", "3584", "12B", "276mm²", "12 Ultimate", "192-bit", "360 GB/s", 1777, 7501, "GDDR6");
        if (name.Contains("RTX 3050", StringComparison.OrdinalIgnoreCase))
            return ("GA106", "8nm Samsung", "2022", "2560", "12B", "276mm²", "12 Ultimate", "128-bit", "224 GB/s", 1777, 7001, "GDDR6");
        if (name.Contains("RTX 20", StringComparison.OrdinalIgnoreCase) && name.Contains("2080 Ti", StringComparison.OrdinalIgnoreCase))
            return ("TU102", "12nm TSMC", "2018", "4352", "18.6B", "754mm²", "12 Ultimate", "352-bit", "616 GB/s", 1545, 7001, "GDDR6");
        if (name.Contains("RTX 20", StringComparison.OrdinalIgnoreCase) && name.Contains("2080", StringComparison.OrdinalIgnoreCase))
            return ("TU104", "12nm TSMC", "2018", "2944", "13.6B", "545mm²", "12 Ultimate", "256-bit", "448 GB/s", 1710, 7001, "GDDR6");
        if (name.Contains("RX 7900 XTX", StringComparison.OrdinalIgnoreCase))
            return ("Navi 31", "5nm+6nm TSMC", "2022", "6144 SP", "57.7B", "529mm²", "12 Ultimate", "384-bit", "960 GB/s", 2500, 10000, "GDDR6");
        if (name.Contains("RX 7900 XT", StringComparison.OrdinalIgnoreCase))
            return ("Navi 31", "5nm+6nm TSMC", "2022", "5376 SP", "57.7B", "529mm²", "12 Ultimate", "320-bit", "800 GB/s", 2400, 10000, "GDDR6");
        if (name.Contains("RX 7800 XT", StringComparison.OrdinalIgnoreCase))
            return ("Navi 32", "5nm+6nm TSMC", "2023", "3840 SP", "28.1B", "346mm²", "12 Ultimate", "256-bit", "624 GB/s", 2430, 9750, "GDDR6");
        if (name.Contains("RX 7700 XT", StringComparison.OrdinalIgnoreCase))
            return ("Navi 32", "5nm+6nm TSMC", "2023", "3456 SP", "28.1B", "346mm²", "12 Ultimate", "192-bit", "432 GB/s", 2544, 9000, "GDDR6");
        if (name.Contains("RX 7600", StringComparison.OrdinalIgnoreCase))
            return ("Navi 33", "6nm TSMC", "2023", "2048 SP", "13.3B", "204mm²", "12 Ultimate", "128-bit", "288 GB/s", 2655, 9000, "GDDR6");
        if (name.Contains("RX 69", StringComparison.OrdinalIgnoreCase))
            return ("Navi 21", "7nm TSMC", "2020", "5120 SP", "26.8B", "520mm²", "12 Ultimate", "256-bit", "512 GB/s", 2250, 8000, "GDDR6");
        if (name.Contains("RX 68", StringComparison.OrdinalIgnoreCase))
            return ("Navi 21", "7nm TSMC", "2020", "3840 SP", "26.8B", "520mm²", "12 Ultimate", "256-bit", "512 GB/s", 2105, 8000, "GDDR6");
        if (name.Contains("RX 67", StringComparison.OrdinalIgnoreCase))
            return ("Navi 22", "7nm TSMC", "2021", "2560 SP", "17.2B", "335mm²", "12 Ultimate", "192-bit", "384 GB/s", 2424, 8000, "GDDR6");
        if (name.Contains("RX 66", StringComparison.OrdinalIgnoreCase))
            return ("Navi 23", "7nm TSMC", "2021", "2048 SP", "11.06B", "237mm²", "12 Ultimate", "128-bit", "256 GB/s", 2491, 8000, "GDDR6");
        if (name.Contains("Arc A770", StringComparison.OrdinalIgnoreCase))
            return ("ACM-G10", "6nm TSMC", "2022", "4096 Shaders", "21.7B", "406mm²", "12 Ultimate", "256-bit", "560 GB/s", 2100, 8750, "GDDR6");
        if (name.Contains("Arc A750", StringComparison.OrdinalIgnoreCase))
            return ("ACM-G10", "6nm TSMC", "2022", "3584 Shaders", "21.7B", "406mm²", "12 Ultimate", "256-bit", "512 GB/s", 2050, 8000, "GDDR6");
        if (name.Contains("Arc A580", StringComparison.OrdinalIgnoreCase))
            return ("ACM-G10", "6nm TSMC", "2023", "3072 Shaders", "21.7B", "406mm²", "12 Ultimate", "256-bit", "512 GB/s", 1700, 8000, "GDDR6");
        if (name.Contains("Arc A380", StringComparison.OrdinalIgnoreCase))
            return ("ACM-G11", "6nm TSMC", "2022", "1024 Shaders", "7.2B", "157mm²", "12 Ultimate", "96-bit", "186 GB/s", 2000, 7750, "GDDR6");
        if (name.Contains("Arc ", StringComparison.OrdinalIgnoreCase) || name.Contains("Intel Arc", StringComparison.OrdinalIgnoreCase))
            return ("Alchemist", "6nm TSMC", "2022-2023", "--", "--", "--", "12 Ultimate", "--", "--", 0, 0, "GDDR6");
        if (name.Contains("RTX 50", StringComparison.OrdinalIgnoreCase))
            return ("Blackwell", "4nm TSMC", "2025", "--", "--", "--", "12 Ultimate", "--", "--", 0, 0, "GDDR7");
        return ("--", "--", "--", "--", "--", "--", "--", "--", "--", 0, 0, "");
    }

    // ── Sensor Matching ──

    private static SensorReading? MatchSensor(List<SensorReading> sensors, string sensorType,
        string[] primary, string[]? secondary = null, string[]? exclude = null)
    {
        var candidates = sensors
            .Where(r => r.SensorType.Equals(sensorType, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return null;
        if (exclude != null)
            candidates = candidates.Where(r =>
                !exclude.Any(e => r.Name.Contains(e, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var token in primary)
        {
            var match = candidates.FirstOrDefault(r =>
                r.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        if (secondary != null)
            foreach (var token in secondary)
            {
                var match = candidates.FirstOrDefault(r =>
                    r.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }
        return null;
    }

    // ── Sensor Update ──

    private void OnSensorsUpdated(List<SensorReading> readings)
    {
        Dispatcher.Invoke(() =>
        {
            TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");
            var gpuGroups = readings
                .Where(r =>
                {
                    var ht = r.HardwareType;
                    return ht.Contains("GpuNvidia", StringComparison.OrdinalIgnoreCase) ||
                           ht.Contains("GpuAmd", StringComparison.OrdinalIgnoreCase) ||
                           ht.Contains("GpuIntel", StringComparison.OrdinalIgnoreCase) ||
                           (ht.Equals("Gpu", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(r.HardwareName));
                })
                .Where(r => !IsVirtualGpuName(r.HardwareName))
                .GroupBy(r => r.HardwareName)
                .ToList();
            if (gpuGroups.Count == 0) return;
            var gpuSensors = gpuGroups[0].ToList();
            UpdateLayer2(gpuSensors);
            UpdateLayer3(gpuSensors);
            UpdateLayer4(gpuSensors);
            UpdateLayer5(gpuSensors);
            UpdateLayer6(gpuSensors);
            UpdateLayer7(gpuSensors);
            UpdateVfSamples(gpuSensors);
            if (_stressRunning) UpdateStressMetrics(gpuSensors);
        });
    }

    private void UpdateLayer2(List<SensorReading> s)
    {
        var coreTemp = MatchSensor(s, "Temperature", primary: ["GPU Core", "Core"], secondary: ["GPU"]);
        var hotSpot  = MatchSensor(s, "Temperature", primary: ["Hot Spot"], secondary: ["Hot"]);
        var memTemp  = MatchSensor(s, "Temperature", primary: ["GPU Memory", "Memory"], exclude: ["Junction", "Hot"]);
        var vrmTemp  = MatchSensor(s, "Temperature", primary: ["VRM", "GPU VRM"], secondary: ["Temperature 2", "Temperature 3"]);
        SetTempLabel(TxtCoreTemp, coreTemp?.Value);
        SetTempLabel(TxtHotSpot, hotSpot?.Value);
        SetTempLabel(TxtMemTemp, memTemp?.Value);
        SetTempLabel(TxtVrmTemp, vrmTemp?.Value);

        var coreClock = MatchSensor(s, "Clock", primary: ["GPU Core", "Core"]);
        var memClock  = MatchSensor(s, "Clock", primary: ["GPU Memory", "Memory"]);
        TxtCoreClock.Text = FormatMHz(coreClock?.Value);
        TxtMemClock.Text  = FormatMHz(memClock?.Value);

        var gpuLoad  = MatchSensor(s, "Load", primary: ["GPU Core", "GPU"], secondary: ["Core"]);
        var vramLoad = MatchSensor(s, "Load", primary: ["GPU Memory", "Memory Controller", "Memory"]);
        TxtGpuLoad.Text  = FormatPct(gpuLoad?.Value);
        TxtVramLoad.Text = FormatPct(vramLoad?.Value);

        var voltage    = MatchSensor(s, "Voltage", primary: ["GPU Core", "GPU"], secondary: ["Core"]);
        var power      = MatchSensor(s, "Power", primary: ["GPU Package", "GPU Power", "GPU"], secondary: ["Power"]);
        var powerLimit = MatchSensor(s, "Power", primary: ["Power Limit"], secondary: ["Limit"]);
        var fan = MatchSensor(s, "Fan", primary: ["GPU", "Fan"]);
        if (fan == null) fan = s.FirstOrDefault(r => r.SensorType == "Fan" && r.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase));
        if (fan == null) fan = s.FirstOrDefault(r => r.SensorType == "Fan");
        TxtVoltage.Text    = voltage?.Value != null    ? $"{voltage.Value:F3} V" : "-- V";
        TxtPower.Text      = power?.Value != null      ? $"{power.Value:F1} W"   : "-- W";
        TxtPowerLimit.Text = powerLimit?.Value != null ? $"{powerLimit.Value:F0} W" : "-- W";
        TxtFan1.Text       = fan?.Value != null        ? $"{fan.Value:F0} RPM"  : "-- RPM";
    }

    private void UpdateLayer3(List<SensorReading> s)
    {
        var coreClock = MatchSensor(s, "Clock", primary: ["GPU Core", "Core"]);
        var memClock  = MatchSensor(s, "Clock", primary: ["GPU Memory", "Memory"]);
        if (coreClock?.Value != null)
        {
            _coreClockHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = coreClock.Value.Value });
            while (_coreClockHistory.Count > 300) _coreClockHistory.TryDequeue(out _);
            if (_ratedBoostMHz > 0)
                TxtBoostRatio.Text = $"{coreClock.Value.Value / _ratedBoostMHz * 100:F1}% (实际 {coreClock.Value.Value:F0} / 标称 {_ratedBoostMHz:F0} MHz)";
            else
                TxtBoostRatio.Text = $"{coreClock.Value.Value:F0} MHz (数据库无标称值)";
        }
        if (memClock?.Value != null)
        {
            _memClockHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = memClock.Value.Value });
            while (_memClockHistory.Count > 300) _memClockHistory.TryDequeue(out _);
        }
        var limitThermal  = MatchSensor(s, "Load", primary: ["Thermal Limit", "Thermal"]);
        var limitPower    = MatchSensor(s, "Load", primary: ["Power Limit", "SLI Power"]);
        var limitVoltage  = MatchSensor(s, "Load", primary: ["Voltage Limit", "Reliability Voltage"]);
        var reasons = new List<string>();
        if (limitThermal?.Value > 0.5) reasons.Add("温度墙");
        if (limitPower?.Value > 0.5) reasons.Add("功耗墙");
        if (limitVoltage?.Value > 0.5) reasons.Add("电压限制");
        if (reasons.Count > 0)
        { TxtThrottleStatus.Text = $"降频中: {string.Join(" + ", reasons)}"; TxtThrottleStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8)); }
        else
        { TxtThrottleStatus.Text = "正常运行"; TxtThrottleStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1)); }
    }

    private void UpdateLayer4(List<SensorReading> s)
    {
        var memVendor = s.FirstOrDefault(r =>
            r.Name.Contains("Memory Vendor", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("Memory Manufacturer", StringComparison.OrdinalIgnoreCase));
        TxtVramVendor.Text = memVendor?.Name ?? "--";

        // Priority: LibreHardwareMonitor sensor → database → WMI → "--"
        var memTypeSensor = s.FirstOrDefault(r =>
            r.Name.Contains("Memory Type", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("VRAM Type", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("MemoryType", StringComparison.OrdinalIgnoreCase));
        if (memTypeSensor != null)
        {
            // Extract type from sensor name (e.g. "GPU Memory Type GDDR6X" → "GDDR6X")
            string mt = memTypeSensor.Name;
            mt = mt.Replace("GPU Memory Type", "").Replace("Memory Type", "")
                   .Replace("VRAM Type", "").Replace("MemoryType", "").Trim(' ', ':', '-');
            if (!string.IsNullOrEmpty(mt) && mt.Length >= 4)
            {
                _memType = mt;
                TxtMemType.Text = mt;
            }
        }
        // If sensor didn't provide type, keep the database value (already set)
        var vramUsedMB  = MatchSensor(s, "SmallData", primary: ["GPU Memory Used", "GPU Memory", "Memory Used"], secondary: ["Used"]);
        var vramTotalMB = MatchSensor(s, "SmallData", primary: ["GPU Memory Total", "Memory Total"], secondary: ["Total"]);
        var vramUsedGB  = MatchSensor(s, "Data", primary: ["GPU Memory Used"]);
        var vramTotalGB = MatchSensor(s, "Data", primary: ["GPU Memory Total"]);
        double usedGB = 0, totalGB = 0;
        if (vramUsedMB?.Value != null) usedGB = vramUsedMB.Value.Value / 1024;
        else if (vramUsedGB?.Value != null) usedGB = vramUsedGB.Value.Value;
        if (vramTotalMB?.Value != null) totalGB = vramTotalMB.Value.Value / 1024;
        else if (vramTotalGB?.Value != null) totalGB = vramTotalGB.Value.Value;
        if (totalGB > 0) TxtVramUsedTotal.Text = $"{usedGB:F2} / {totalGB:F2} GB ({usedGB / totalGB * 100:F1}%)";
        else if (usedGB > 0) TxtVramUsedTotal.Text = $"~{usedGB:F2} GB 已用";
        else TxtVramUsedTotal.Text = "--";
        if (usedGB > 0)
        { _vramHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = usedGB }); while (_vramHistory.Count > 300) _vramHistory.TryDequeue(out _); }
    }

    private void UpdateLayer5(List<SensorReading> s)
    {
        var pin8_1 = MatchSensor(s, "Power", primary: ["8-pin #1", "8-pin 1", "PCIe 8-pin #1", "GPU 8-pin #1"]);
        var pciPower = MatchSensor(s, "Power", primary: ["PCIe Slot", "Slot Power", "PCIe Power", "GPU Slot"]);
        Txt8Pin1.Text = pin8_1?.Value != null ? $"{pin8_1.Value:F1} W" : "--";
        TxtPciePower.Text = pciPower?.Value != null ? $"{pciPower.Value:F1} W" : "--";
        var power = MatchSensor(s, "Power", primary: ["GPU Package", "GPU Power", "GPU"], secondary: ["Power"]);
        if (power?.Value != null)
        {
            _powerHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = power.Value.Value });
            while (_powerHistory.Count > 300) _powerHistory.TryDequeue(out _);
            if (_lastPowerValue > 0)
            {
                double change = Math.Abs(power.Value.Value - _lastPowerValue) / _lastPowerValue * 100;
                TxtPowerAnomaly.Text = change > 30 && power.Value.Value > 50 ? $"⚠ 功耗飙升 {change:F0}%" : "正常";
            }
            _lastPowerValue = power.Value.Value;
        }
    }

    // Cache PCIe static info (lazy)
    private (double gtps, double lanes) _pcieStatic = (0, 0);
    private bool _pcieStaticSearched;

    private void UpdateLayer6(List<SensorReading> s)
    {
        // ── Try LibreHardwareMonitor sensors first ──
        // Throughput sensors may report PCIe speed; Data/Factor may report lanes
        var pcieSpeed = MatchSensor(s, "Throughput",
            primary: ["PCIe Speed", "PCIe Link Speed", "PCIe", "GPU PCIe", "Link Speed"],
            secondary: ["PCIe", "GPU Bus"]);
        var pcieLanes = MatchSensor(s, "Data",
            primary: ["PCIe Lanes", "PCIe Link Width", "PCIe Width"]);
        if (pcieLanes == null)
            pcieLanes = MatchSensor(s, "Factor",
                primary: ["PCIe Lanes", "PCIe Link Width", "PCIe Width"]);
        // Also try "Control" type for lanes (some LibreHardwareMonitor versions)
        if (pcieLanes == null)
            pcieLanes = MatchSensor(s, "Control",
                primary: ["PCIe Lanes", "PCIe Link Width"]);

        double gtps = pcieSpeed?.Value ?? 0;
        double lanes = pcieLanes?.Value ?? 0;

        // ── NVIDIA registry fallback ──
        if (gtps <= 0 || lanes <= 0)
        {
            if (!_pcieStaticSearched)
            {
                _pcieStatic = ReadPcieFromRegistry();
                _pcieStaticSearched = true;
            }
            if (gtps <= 0 && _pcieStatic.gtps > 0) gtps = _pcieStatic.gtps;
            if (lanes <= 0 && _pcieStatic.lanes > 0) lanes = _pcieStatic.lanes;
        }

        // ── WMI GPU namespace fallback (root\wmi) ──
        if (gtps <= 0 || lanes <= 0)
        {
            var wmiResult = ReadPcieFromWmiGpuNamespace();
            if (gtps <= 0 && wmiResult.gtps > 0) gtps = wmiResult.gtps;
            if (lanes <= 0 && wmiResult.lanes > 0) lanes = wmiResult.lanes;
        }

        // ── Render results ──
        if (gtps > 0)
        {
            string gen = gtps >= 32 ? "Gen5" : gtps >= 16 ? "Gen4" : gtps >= 8 ? "Gen3" : gtps >= 5 ? "Gen2" : "Gen1";
            TxtPcieMode.Text = $"PCIe {gen}  x{lanes:F0} ({gtps:F0} GT/s)";
        }
        else
        {
            TxtPcieMode.Text = "N/A（驱动不支持此传感器）";
        }
        TxtPcieLanes.Text = lanes > 0 ? $"x{lanes:F0}" : "--";
        if (gtps > 0 && lanes > 0)
            TxtPcieBandwidth.Text = $"{gtps * lanes * (gtps >= 8 ? 0.985 : 0.8):F1} GB/s";
        else
            TxtPcieBandwidth.Text = "--";
        TxtPcieDowngrade.Text = (gtps > 0 && lanes > 0 && (gtps < 12.8 || lanes < 12))
            ? "注意: 链路可能降速" : gtps > 0 ? "正常" : "--";

        // ── ReBAR (same as before) ──
        try
        {
            bool rebar = false;
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (key != null)
                foreach (var sn in key.GetSubKeyNames())
                    using (var sk = key.OpenSubKey(sn))
                        if (sk?.GetValue("DriverDesc")?.ToString()?.Contains(
                            _gpuVendor, StringComparison.OrdinalIgnoreCase) == true)
                        {
                            rebar = !string.IsNullOrEmpty(
                                sk.GetValue("DeviceMemoryRange")?.ToString());
                            break;
                        }
            TxtReBar.Text = rebar ? "已启用" : "未检测到";
        }
        catch { TxtReBar.Text = "--"; }
    }

    private (double gtps, double lanes) ReadPcieFromRegistry()
    {
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (classKey == null) return (0, 0);
            foreach (var subName in classKey.GetSubKeyNames())
            {
                using var subKey = classKey.OpenSubKey(subName);
                if (subKey == null) continue;
                var desc = subKey.GetValue("DriverDesc")?.ToString() ?? "";
                if (!desc.Contains(_gpuVendor, StringComparison.OrdinalIgnoreCase)
                    && !desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                    && !desc.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                    && !desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                    continue;

                // Try NVIDIA-specific values (decimal)
                var linkSpeed = subKey.GetValue("LinkCurrentSpeed");
                var linkWidth = subKey.GetValue("LinkCurrentWidth");
                // Generic PCIe values
                if (linkSpeed == null) linkSpeed = subKey.GetValue("PcieLinkSpeed");
                if (linkWidth == null) linkWidth = subKey.GetValue("PcieLinkWidth");

                double gtps = 0, lanes = 0;
                if (linkSpeed != null && int.TryParse(linkSpeed.ToString(), out int ls))
                {
                    // NVIDIA: LinkCurrentSpeed values: 1=Gen1(2.5GT/s), 2=Gen2(5), 3=Gen3(8), 4=Gen4(16), 5=Gen5(32)
                    gtps = ls switch
                    {
                        1 => 2.5, 2 => 5, 3 => 8, 4 => 16, 5 => 32,
                        16 => 16, // some drivers report GT/s directly
                        8 => 8,
                        32 => 32,
                        _ => ls > 0 && ls <= 32 ? ls : 0
                    };
                }
                if (linkWidth != null && int.TryParse(linkWidth.ToString(), out int lw))
                {
                    lanes = lw > 0 && lw <= 32 ? lw : 0;
                }
                if (gtps > 0 || lanes > 0) return (gtps, lanes);
            }
        }
        catch { }
        return (0, 0);
    }

    private (double gtps, double lanes) ReadPcieFromWmiGpuNamespace()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\wmi", "SELECT * FROM WmiGPUSupportInfo");
            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                // This WMI class is experimental and may not exist on all systems
                if (obj.Properties["PcieLinkSpeed"] != null && obj.Properties["PcieLinkWidth"] != null)
                {
                    double gtps = 0, lanes = 0;
                    var speedVal = obj["PcieLinkSpeed"];
                    var widthVal = obj["PcieLinkWidth"];
                    if (speedVal != null && double.TryParse(speedVal.ToString(), out double sp))
                        gtps = sp;
                    if (widthVal != null && double.TryParse(widthVal.ToString(), out double wd))
                        lanes = wd;
                    if (gtps > 0 || lanes > 0) return (gtps, lanes);
                }
            }
        }
        catch { }
        return (0, 0);
    }

    private void UpdateLayer7(List<SensorReading> s)
    {
        var decoder = MatchSensor(s, "Load", primary: ["Video Decode", "Decoder", "NVDEC"], secondary: ["Video", "Decode"]);
        var encoder = MatchSensor(s, "Load", primary: ["Video Encode", "Encoder", "NVENC"], secondary: ["Video", "Encode"]);
        TxtDecoderLoad.Text = FormatPct(decoder?.Value);
        TxtEncoderLoad.Text = FormatPct(encoder?.Value);
        TxtCodecFormats.Text = _gpuVendor switch
        {
            "NVIDIA" => "NVENC: H.264, H.265/HEVC 8/10/12bit, AV1 | NVDEC: MPEG-2, VC-1, VP8/VP9, H.264, H.265/HEVC, AV1",
            "AMD" => "VCE/VCN: H.264, H.265/HEVC 8/10bit, AV1 (RDNA3+) | UVD: MPEG-2, VC-1, VP9, H.264, H.265",
            "Intel" => "QSV: H.264, H.265/HEVC 8/10/12bit, AV1, VP9 | Decode: MPEG-2, VC-1, VP8",
            _ => "--"
        };
    }

    private void UpdateVfSamples(List<SensorReading> s)
    {
        // Broadly match GPU voltage: try multiple sensor types and name patterns
        var voltage = MatchSensor(s, "Voltage",
            primary: ["GPU Core", "GPU VCore", "GPU Voltage", "GPU VDDC", "VDDC", "Core Voltage"],
            secondary: ["GPU", "Core"]);
        var freq = MatchSensor(s, "Clock",
            primary: ["GPU Core", "GPU Clock", "Core Clock"],
            secondary: ["Core", "GPU"]);

        if (voltage == null || freq == null)
        {
            // Show collecting status
            TxtVfGrade.Text = $"采集 V-F 数据中… ({_vfSamples.Count}/10)";
            TxtVfGrade.Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8));
            return;
        }

        double vVal = voltage.Value ?? 0;
        double fVal = freq.Value ?? 0;
        _currentCoreClock = fVal;
        if (vVal > 0.1 && fVal > 50)
        {
            _vfSamples.Add((vVal, fVal));
            if (_vfSamples.Count > 200) _vfSamples.RemoveAt(0);
        }

        // Capture memory clock for mining risk assessment
        var memClock = MatchSensor(s, "Clock",
            primary: ["GPU Memory", "Memory"],
            secondary: ["Memory"]);
        _currentMemClock = memClock?.Value ?? 0;

        // Show collecting progress
        if (_vfSamples.Count < 10)
        {
            TxtVfGrade.Text = $"采集 V-F 数据中… ({_vfSamples.Count}/10)";
            TxtVfGrade.Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8));
            return;
        }

        EvaluateSiliconQuality();
    }

    private void EvaluateSiliconQuality()
    {
        double n = _vfSamples.Count, sumV = 0, sumF = 0, sumVF = 0, sumV2 = 0;
        foreach (var (v, f) in _vfSamples) { sumV += v; sumF += f; sumVF += v * f; sumV2 += v * v; }
        double slope = (n * sumVF - sumV * sumF) / (n * sumV2 - sumV * sumV);
        // GPU V-F slope is much gentler than CPU: typical mV/GHz ranges 400-2000
        double mvPerGHz = slope > 0 ? 1000000.0 / slope : 9999;
        if (mvPerGHz <= 0 || mvPerGHz > 10000)
        {
            TxtVfGrade.Text = "数据不足，继续采集…";
            TxtVfGrade.Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8));
            return;
        }
        // GPU-adjusted thresholds: better silicon has lower mV/GHz (less voltage per GHz)
        string grade = mvPerGHz < 600 ? $"优秀 ({mvPerGHz:F0} mV/GHz)" :
                       mvPerGHz < 900 ? $"良好 ({mvPerGHz:F0} mV/GHz)" :
                       mvPerGHz < 1500 ? $"一般 ({mvPerGHz:F0} mV/GHz)" :
                       $"偏差 ({mvPerGHz:F0} mV/GHz)";
        TxtVfGrade.Text = grade;
        TxtVfGrade.Foreground = new SolidColorBrush(
            mvPerGHz < 600 ? Color.FromRgb(0xA6, 0xE3, 0xA1) :
            mvPerGHz < 900 ? Color.FromRgb(0xF9, 0xE2, 0xAF) :
            Color.FromRgb(0xF3, 0x8B, 0xA8));

        // ASIC quality — only available on some AMD GPUs via LMH
        var asic = _hw?.GetAllReadings()?
            .FirstOrDefault(r => r.Name.Contains("ASIC", StringComparison.OrdinalIgnoreCase));
        if (asic?.Value != null)
            TxtAsicScore.Text = $"{asic.Value:F1}%";
        else
            TxtAsicScore.Text = "N/A（仅部分 AMD 显卡支持）";

        TxtMiningRisk.Text = EvaluateMiningRisk();
    }

    private string EvaluateMiningRisk()
    {
        if (_vfSamples.Count < 10) return "-- (数据采集中)";

        var recentSamples = _vfSamples.Skip(Math.Max(0, _vfSamples.Count - 30)).ToList();
        double avgFreq = recentSamples.Average(s => s.freq);
        double avgVolt = recentSamples.Average(s => s.voltage);

        int riskScore = 0;
        var flags = new List<string>();

        // 1. Core frequency vs rated boost: <80% (was 90%, too sensitive for aged cards)
        if (_ratedBoostMHz > 0)
        {
            double freqRatio = avgFreq / _ratedBoostMHz;
            if (freqRatio < 0.65) { riskScore += 35; flags.Add($"核心频率严重偏低 ({freqRatio:P0})"); }
            else if (freqRatio < 0.80) { riskScore += 20; flags.Add($"核心频率偏低 ({freqRatio:P0})"); }
        }

        // 2. Memory clock above rated spec: >110% (was 105%, factory OC tolerance)
        if (_ratedVramMHz > 0 && _currentMemClock > 0)
        {
            double memRatio = _currentMemClock / _ratedVramMHz;
            if (memRatio > 1.15) { riskScore += 30; flags.Add($"显存大幅超频 ({memRatio:P0})"); }
            else if (memRatio > 1.10) { riskScore += 15; flags.Add($"显存轻微超频 ({memRatio:P0})"); }
        }

        // 3. VBIOS: only detect unambiguous mining BIOS markers (P10x series, explicit "mining")
        string vbios = TxtVbios.Text ?? "";
        if (!string.IsNullOrEmpty(vbios) && vbios != "--")
        {
            bool suspiciousVbios = vbios.Contains("mining", StringComparison.OrdinalIgnoreCase)
                || vbios.Contains("P104", StringComparison.OrdinalIgnoreCase)
                || vbios.Contains("P106", StringComparison.OrdinalIgnoreCase)
                || vbios.Contains("P102", StringComparison.OrdinalIgnoreCase);
            if (suspiciousVbios) { riskScore += 30; flags.Add("VBIOS 版本异常"); }
        }

        // 4. V-F slope outlier: excessive voltage per GHz suggests wear
        double n = _vfSamples.Count, sumV = 0, sumF = 0, sumVF = 0, sumV2 = 0;
        foreach (var (v, f) in _vfSamples) { sumV += v; sumF += f; sumVF += v * f; sumV2 += v * v; }
        double slope = (n * sumVF - sumV * sumF) / (n * sumV2 - sumV * sumV);
        double mvPerGHz = slope > 0 ? 1000000.0 / slope : 9999;
        if (mvPerGHz > 2000 && mvPerGHz <= 10000) { riskScore += 20; flags.Add("V-F 曲线异常 (高压低频)"); }

        // Score → label
        string risk;
        Color riskColor;
        if (riskScore >= 60)
        {
            risk = $"高风险 ({riskScore}) | {string.Join("; ", flags)}";
            riskColor = Color.FromRgb(0xF3, 0x8B, 0xA8);
        }
        else if (riskScore >= 30)
        {
            risk = $"中等风险 ({riskScore}) | {string.Join("; ", flags)}";
            riskColor = Color.FromRgb(0xF9, 0xE2, 0xAF);
        }
        else if (flags.Count > 0)
        {
            risk = $"低风险 ({riskScore}) | {string.Join("; ", flags)}（可能是正常老化，建议结合购买渠道判断）";
            riskColor = Color.FromRgb(0xF9, 0xE2, 0xAF);
        }
        else
        {
            risk = "未检测到风险";
            riskColor = Color.FromRgb(0xA6, 0xE3, 0xA1);
        }

        TxtMiningRisk.Foreground = new SolidColorBrush(riskColor);
        return risk;
    }

    // ── Stress Test ──

    private void UpdateStressMetrics(List<SensorReading> s)
    {
        var temp = MatchSensor(s, "Temperature", primary: ["GPU Core", "Core"], secondary: ["GPU"]);
        var freq = MatchSensor(s, "Clock", primary: ["GPU Core", "Core"]);
        var power = MatchSensor(s, "Power", primary: ["GPU Package", "GPU Power", "GPU"], secondary: ["Power"]);
        double t = temp?.Value ?? 0, f = freq?.Value ?? 0, p = power?.Value ?? 0;
        if (t > _stressPeakTemp) _stressPeakTemp = t;
        if (p > _stressPeakPower) _stressPeakPower = p;
        if (f > 0 && f < _stressMinFreq) _stressMinFreq = f;
        TxtStressPeakTemp.Text = $"{t:F0}°C (峰值 {_stressPeakTemp:F0}°C)";
        TxtStressFreq.Text = $"{f:F0} MHz";
        TxtStressPower.Text = $"{p:F1} W (峰值 {_stressPeakPower:F1} W)";
        _stressTempHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = t });
        _stressFreqHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = f });
        _stressPowerHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = p });
        while (_stressTempHistory.Count > 300) _stressTempHistory.TryDequeue(out _);
        while (_stressFreqHistory.Count > 300) _stressFreqHistory.TryDequeue(out _);
        while (_stressPowerHistory.Count > 300) _stressPowerHistory.TryDequeue(out _);
    }

    private void BtnStressStart_Click(object sender, RoutedEventArgs e)
    {
        _stressRunning = true; _stressStart = DateTime.Now;
        _stressPeakTemp = 0; _stressPeakPower = 0; _stressMinFreq = 9999;
        _stressTempHistory.Clear(); _stressFreqHistory.Clear(); _stressPowerHistory.Clear();
        BtnStressStart.IsEnabled = false; BtnStressStop.IsEnabled = true;
        TxtStressScore.Text = "测试中...";
        _stressCts = new CancellationTokenSource();
        var token = _stressCts.Token;
        Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                double x = 1.0;
                for (int i = 0; i < 500000; i++)
                {
                    x = Math.Sqrt(x * 1.0001 + i * 0.00001);
                    x = Math.Sin(x) * Math.Cos(x) + Math.Tan(x * 0.001);
                    x = Math.Exp(x * 0.000001) * Math.Log(Math.Abs(x) + 1);
                }
                if (token.IsCancellationRequested) break;
                Thread.Sleep(5);
            }
        }, token);
        Task.Delay(TimeSpan.FromMinutes(5), token).ContinueWith(_ =>
        { if (!token.IsCancellationRequested) Dispatcher.Invoke(StopStressTest); }, token);
        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(500, token);
                if (!token.IsCancellationRequested)
                    Dispatcher.Invoke(() => TxtStressTimer.Text = $"运行中: {(DateTime.Now - _stressStart).Minutes:D2}:{(DateTime.Now - _stressStart).Seconds:D2}");
            }
        }, token);
    }

    private void BtnStressStop_Click(object sender, RoutedEventArgs e) => StopStressTest();

    private void StopStressTest()
    {
        _stressCts?.Cancel(); _stressRunning = false;
        BtnStressStart.IsEnabled = true; BtnStressStop.IsEnabled = false;
        TxtStressTimer.Text = "已停止";
        var elapsed = DateTime.Now - _stressStart;
        int score = 100; var reasons = new List<string>();
        if (_stressPeakTemp > 85) { score -= 30; reasons.Add($"温度过高 ({_stressPeakTemp:F0}°C)"); }
        else if (_stressPeakTemp > 75) { score -= 15; reasons.Add($"温度偏高 ({_stressPeakTemp:F0}°C)"); }
        else reasons.Add($"温度正常 ({_stressPeakTemp:F0}°C)");
        if (_stressMinFreq < _ratedBoostMHz * 0.7 && _ratedBoostMHz > 0) { score -= 25; reasons.Add($"严重降频 ({_stressMinFreq:F0} MHz)"); }
        else if (_stressMinFreq < _ratedBoostMHz * 0.85 && _ratedBoostMHz > 0) { score -= 10; reasons.Add($"轻微降频 ({_stressMinFreq:F0} MHz)"); }
        else if (_stressMinFreq > 0) reasons.Add($"频率稳定 ({_stressMinFreq:F0} MHz)");
        else reasons.Add("频率数据不足");
        if (elapsed.TotalSeconds < 30) { score -= 10; reasons.Add("测试时间过短"); }
        else reasons.Add($"测试时长 {elapsed.Minutes} 分 {elapsed.Seconds} 秒");
        TxtStressScore.Text = $"评分: {(score >= 90 ? "S" : score >= 75 ? "A" : score >= 60 ? "B" : score >= 40 ? "C" : "D")} ({score}/100) | {string.Join(" | ", reasons)}";
    }

    // ── Charts ──

    private void DrawAllCharts()
    {
        DrawDualLineChart(FreqChart, _coreClockHistory, _memClockHistory,
            Color.FromRgb(0x89, 0xB4, 0xFA), Color.FromRgb(0xA6, 0xE3, 0xA1), 500);
        DrawLineChart(VramChart, _vramHistory, Color.FromRgb(0xFA, 0xB3, 0x87), 2);
        DrawLineChart(PowerChart, _powerHistory, Color.FromRgb(0xF3, 0x8B, 0xA8), 20);
        DrawVfScatter();
        DrawStressChart();
    }

    private static void DrawLineChart(Canvas canvas, ConcurrentQueue<RealTimePoint> queue, Color color, double minRange)
    {
        canvas.Children.Clear();
        double w = canvas.ActualWidth, h = canvas.ActualHeight;
        if (w <= 0 || h <= 0) return;
        var pts = queue.ToList();
        if (pts.Count < 2) return;
        double margin = 35, top = 10, bot = 22, cw = w - margin - 8, ch = h - top - bot;
        double maxV = Math.Ceiling(pts.Max(p => p.Value) / minRange) * minRange;
        if (maxV < minRange * 2) maxV = minRange * 2;
        for (int i = 0; i <= 4; i++)
        {
            double y = top + ch * i / 4;
            canvas.Children.Add(new Line { X1 = margin, Y1 = y, X2 = margin + cw, Y2 = y, Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)), StrokeThickness = 0.5 });
            canvas.Children.Add(new TextBlock { Text = $"{maxV - maxV * i / 4:F0}", FontSize = 9, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(2, y - 7, 0, 0) });
        }
        var poly = new Polyline { Stroke = new SolidColorBrush(color), StrokeThickness = 1.5 };
        for (int i = 0; i < pts.Count; i++)
            poly.Points.Add(new Point(margin + cw * i / 300, top + ch * (1 - pts[i].Value / maxV)));
        canvas.Children.Add(poly);
    }

    private static void DrawDualLineChart(Canvas canvas,
        ConcurrentQueue<RealTimePoint> q1, ConcurrentQueue<RealTimePoint> q2,
        Color c1, Color c2, double minRange)
    {
        canvas.Children.Clear();
        double w = canvas.ActualWidth, h = canvas.ActualHeight;
        if (w <= 0 || h <= 0) return;
        var p1 = q1.ToList(); var p2 = q2.ToList();
        if (p1.Count < 2 && p2.Count < 2) return;
        double margin = 35, top = 10, bot = 22, cw = w - margin - 8, ch = h - top - bot;
        double maxV = minRange * 2;
        if (p1.Count >= 2) maxV = Math.Max(maxV, p1.Max(x => x.Value));
        if (p2.Count >= 2) maxV = Math.Max(maxV, p2.Max(x => x.Value));
        maxV = Math.Ceiling(maxV / minRange) * minRange;
        if (maxV < minRange * 2) maxV = minRange * 2;
        for (int i = 0; i <= 4; i++)
        {
            double y = top + ch * i / 4;
            canvas.Children.Add(new Line { X1 = margin, Y1 = y, X2 = margin + cw, Y2 = y, Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)), StrokeThickness = 0.5 });
            canvas.Children.Add(new TextBlock { Text = $"{maxV - maxV * i / 4:F0}", FontSize = 9, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(2, y - 7, 0, 0) });
        }
        void Draw(List<RealTimePoint> pts, Color clr)
        {
            if (pts.Count < 2) return;
            var poly = new Polyline { Stroke = new SolidColorBrush(clr), StrokeThickness = 1.5 };
            for (int i = 0; i < pts.Count; i++)
                poly.Points.Add(new Point(margin + cw * i / 300, top + ch * (1 - pts[i].Value / maxV)));
            canvas.Children.Add(poly);
        }
        Draw(p1, c1); Draw(p2, c2);
        canvas.Children.Add(new TextBlock { Text = "核心频率", FontSize = 10, Foreground = new SolidColorBrush(c1), Margin = new Thickness(margin, 0, 0, 0) });
        canvas.Children.Add(new TextBlock { Text = "显存频率", FontSize = 10, Foreground = new SolidColorBrush(c2), Margin = new Thickness(margin + 60, 0, 0, 0) });
    }

    private void DrawVfScatter()
    {
        VfScatterChart.Children.Clear();
        double w = VfScatterChart.ActualWidth, h = VfScatterChart.ActualHeight;
        if (w <= 0 || h <= 0 || _vfSamples.Count < 3) return;
        double margin = 45, top = 15, bot = 25, cw = w - margin - 8, ch = h - top - bot;
        double minV = _vfSamples.Min(s => s.voltage), maxV = _vfSamples.Max(s => s.voltage);
        double minF = _vfSamples.Min(s => s.freq), maxF = _vfSamples.Max(s => s.freq);
        double vR = maxV - minV, fR = maxF - minF;
        if (vR < 0.01) vR = 0.01; if (fR < 50) fR = 50;
        minV -= vR * 0.1; maxV += vR * 0.1; minF -= fR * 0.1; maxF += fR * 0.1;
        vR = maxV - minV; fR = maxF - minF;
        for (int i = 0; i <= 4; i++)
        {
            double y = top + ch * i / 4;
            VfScatterChart.Children.Add(new Line { X1 = margin, Y1 = y, X2 = margin + cw, Y2 = y, Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)), StrokeThickness = 0.5 });
            VfScatterChart.Children.Add(new TextBlock { Text = $"{maxF - fR * i / 4:F0}", FontSize = 9, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(2, y - 7, 0, 0) });
        }
        foreach (var (v, f) in _vfSamples)
            VfScatterChart.Children.Add(new Ellipse { Width = 3, Height = 3, Fill = new SolidColorBrush(Color.FromRgb(0x89, 0xB4, 0xFA)), Margin = new Thickness(margin + cw * (v - minV) / vR - 1.5, top + ch * (1 - (f - minF) / fR) - 1.5, 0, 0) });
        VfScatterChart.Children.Add(new TextBlock { Text = "V", FontSize = 10, Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(margin + cw / 2 - 6, top + ch + 4, 0, 0) });
        VfScatterChart.Children.Add(new TextBlock { Text = "MHz", FontSize = 10, Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(2, top + ch / 2 - 6, 0, 0) });
    }

    private void DrawStressChart()
    {
        StressChart.Children.Clear();
        double w = StressChart.ActualWidth, h = StressChart.ActualHeight;
        if (w <= 0 || h <= 0) return;
        var tp = _stressTempHistory.ToList(); var fp = _stressFreqHistory.ToList(); var pp = _stressPowerHistory.ToList();
        if (tp.Count < 2 && fp.Count < 2 && pp.Count < 2) return;
        double margin = 35, top = 10, bot = 22, cw = w - margin - 8, ch = h - top - bot;
        double maxT = tp.Count > 0 ? Math.Max(60, tp.Max(x => x.Value) + 10) : 100;
        maxT = Math.Ceiling(maxT / 10) * 10;
        for (int i = 0; i <= 4; i++)
        {
            double y = top + ch * i / 4;
            StressChart.Children.Add(new Line { X1 = margin, Y1 = y, X2 = margin + cw, Y2 = y, Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)), StrokeThickness = 0.5 });
            StressChart.Children.Add(new TextBlock { Text = $"{maxT - maxT * i / 4:F0}°", FontSize = 9, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(2, y - 7, 0, 0) });
        }
        void DrawLine(List<RealTimePoint> pts, Color clr)
        {
            if (pts.Count < 2) return;
            var poly = new Polyline { Stroke = new SolidColorBrush(clr), StrokeThickness = 1.5 };
            for (int i = 0; i < pts.Count; i++)
                poly.Points.Add(new Point(margin + cw * i / 300, top + ch * (1 - Math.Min(pts[i].Value, maxT) / maxT)));
            StressChart.Children.Add(poly);
        }
        DrawLine(tp, Color.FromRgb(0xF3, 0x8B, 0xA8));
        DrawLine(fp, Color.FromRgb(0x89, 0xB4, 0xFA));
        DrawLine(pp, Color.FromRgb(0xFA, 0xB3, 0x87));
        StressChart.Children.Add(new TextBlock { Text = "温度", FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8)), Margin = new Thickness(margin, 0, 0, 0) });
        StressChart.Children.Add(new TextBlock { Text = "频率", FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(0x89, 0xB4, 0xFA)), Margin = new Thickness(margin + 32, 0, 0, 0) });
        StressChart.Children.Add(new TextBlock { Text = "功耗", FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(0xFA, 0xB3, 0x87)), Margin = new Thickness(margin + 64, 0, 0, 0) });
    }

    // ── Helpers ──

    private static void SetTempLabel(TextBlock tb, double? temp)
    {
        if (temp == null) { tb.Text = "--°C"; return; }
        tb.Text = $"{temp:F0}°C";
        tb.Foreground = new SolidColorBrush(temp > 85 ? Color.FromRgb(0xF3, 0x8B, 0xA8) : temp > 75 ? Color.FromRgb(0xF9, 0xE2, 0xAF) : Color.FromRgb(0xA6, 0xE3, 0xA1));
    }

    private static string FormatMHz(double? val) => val != null ? $"{val.Value:F0} MHz" : "-- MHz";
    private static string FormatPct(double? val) => val != null ? $"{val.Value:F1}%" : "--%";
}
