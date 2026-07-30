using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using InfoRevealer.Models;
using InfoRevealer.Services;
using Timer = System.Timers.Timer;

namespace InfoRevealer.Views;

public partial class CpuView : UserControl
{
    private HardwareMonitorService? _hw;
    private Timer? _chartTimer;
    private DispatcherTimer? _stressUiTimer;
    private CancellationTokenSource? _stressCts;

    // History queues (60 seconds = ~300 points at 200ms)
    private readonly Dictionary<string, Queue<RealTimePoint>> _freqPerCore = new();
    private readonly Queue<RealTimePoint> _vidHistory = new();
    private readonly Queue<RealTimePoint> _vcoreHistory = new();
    private readonly Queue<RealTimePoint> _tempMaxHistory = new();
    private readonly Queue<RealTimePoint> _tempMinHistory = new();
    private readonly Queue<RealTimePoint> _tempAvgHistory = new();

    // V-F scatter data
    private readonly List<VfPoint> _vfSamples = new();

    // Throttle event tracking
    private ThrottleEvent? _activeThrottle;
    private readonly ObservableCollection<ThrottleEvent> _throttleHistory = new();

    // Stress test
    private readonly Queue<RealTimePoint> _stressTempHistory = new();
    private double _stressPeakTemp;
    private double _stressCurrentFreq;
    private bool _stressHadThrottle;
    private string _stressThrottleReason = "";
    private DateTime _stressStartTime;
    private int _stressElapsedSec;

    // Core temp for delta
    private readonly Dictionary<string, double> _coreTemps = new();

    // Cached static info
    private int _coreCount;
    private int _threadCount;

    public CpuView() => InitializeComponent();

    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
        hw.SensorsUpdated += OnSensorsUpdated;
        LoadStaticInfo();

        // Delayed retry: if LHM hasn't detected CPU hardware by first sensor tick,
        // force a re-read after 2.5s to catch late initialization.
        var retryTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(2500)
        };
        retryTimer.Tick += (_, _) =>
        {
            retryTimer.Stop();
            if (_hw != null)
                OnSensorsUpdated(_hw.GetAllReadings());
        };
        retryTimer.Start();

        _chartTimer = new Timer(200);
        _chartTimer.Elapsed += (_, _) => Dispatcher.Invoke(DrawAllCharts);
        _chartTimer.Start();
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        LoadStaticInfo();
        if (_hw != null)
            OnSensorsUpdated(_hw.GetAllReadings());
    }

    // ========================
    //  Layer 1: Static Info
    // ========================

    private void LoadStaticInfo()
    {
        TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_Processor");
            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                string rawName = obj["Name"]?.ToString()?.Trim() ?? "--";
                TxtCpuName.Text = rawName;
                TxtManufacturer.Text = obj["Manufacturer"]?.ToString() ?? "--";
                _coreCount = Convert.ToInt32(obj["NumberOfCores"] ?? 0);
                _threadCount = Convert.ToInt32(obj["ThreadCount"] ?? 0);
                TxtCores.Text = $"{_coreCount}C / {_threadCount}T";
                TxtSocket.Text = obj["SocketDesignation"]?.ToString() ?? "--";

                uint maxClock = Convert.ToUInt32(obj["MaxClockSpeed"] ?? 0);
                TxtFreq.Text = maxClock > 0 ? $"{maxClock} MHz" : "--";

                ulong l2 = Convert.ToUInt64(obj["L2CacheSize"] ?? 0uL);
                ulong l3 = Convert.ToUInt64(obj["L3CacheSize"] ?? 0uL);
                TxtL2.Text = l2 > 0 ? $"{l2 / 1024} KB × {_coreCount}" : "--";
                TxtL3.Text = l3 > 0 ? $"{l3 / 1024} MB" : "--";
                break;
            }
        }
        catch (Exception ex)
        {
            TxtCpuName.Text = $"Error: {ex.Message}";
        }
        // DB lookup for codename/lithography/TDP/release year
        CpuDbLookup(TxtCpuName.Text);
        // ISA, Microcode, Virtualization, Power Plan
        LoadProfessionalInfo();
    }

    private void CpuDbLookup(string cpuName)
    {
        string nameUpper = cpuName.ToUpper();
        // Intel
        if (nameUpper.Contains("I9-14900") || nameUpper.Contains("14900K") || nameUpper.Contains("14900KF"))
        {
            TxtCodename.Text = "Raptor Lake Refresh"; TxtLithography.Text = "Intel 7 (10nm)";
            TxtTdp.Text = "125W (253W PL2)"; TxtReleaseYear.Text = "2023";
        }
        else if (nameUpper.Contains("I9-13900") || nameUpper.Contains("13900K") || nameUpper.Contains("13900KF"))
        {
            TxtCodename.Text = "Raptor Lake"; TxtLithography.Text = "Intel 7 (10nm)";
            TxtTdp.Text = "125W (253W PL2)"; TxtReleaseYear.Text = "2022";
        }
        else if (nameUpper.Contains("I7-14700") || nameUpper.Contains("14700K") || nameUpper.Contains("14700KF"))
        {
            TxtCodename.Text = "Raptor Lake Refresh"; TxtLithography.Text = "Intel 7 (10nm)";
            TxtTdp.Text = "125W (253W PL2)"; TxtReleaseYear.Text = "2023";
        }
        else if (nameUpper.Contains("I7-13700") || nameUpper.Contains("13700K") || nameUpper.Contains("13700KF"))
        {
            TxtCodename.Text = "Raptor Lake"; TxtLithography.Text = "Intel 7 (10nm)";
            TxtTdp.Text = "125W (253W PL2)"; TxtReleaseYear.Text = "2022";
        }
        else if (nameUpper.Contains("I5-14600") || nameUpper.Contains("14600K") || nameUpper.Contains("14600KF"))
        {
            TxtCodename.Text = "Raptor Lake Refresh"; TxtLithography.Text = "Intel 7 (10nm)";
            TxtTdp.Text = "125W (181W PL2)"; TxtReleaseYear.Text = "2023";
        }
        else if (nameUpper.Contains("I5-13600") || nameUpper.Contains("13600K") || nameUpper.Contains("13600KF"))
        {
            TxtCodename.Text = "Raptor Lake"; TxtLithography.Text = "Intel 7 (10nm)";
            TxtTdp.Text = "125W (181W PL2)"; TxtReleaseYear.Text = "2022";
        }
        else if (nameUpper.Contains("I9-12900") || nameUpper.Contains("12900K"))
        {
            TxtCodename.Text = "Alder Lake"; TxtLithography.Text = "Intel 7 (10nm)";
            TxtTdp.Text = "125W (241W PL2)"; TxtReleaseYear.Text = "2021";
        }
        else if (nameUpper.Contains("I7-12700") || nameUpper.Contains("12700K"))
        {
            TxtCodename.Text = "Alder Lake"; TxtLithography.Text = "Intel 7 (10nm)";
            TxtTdp.Text = "125W (190W PL2)"; TxtReleaseYear.Text = "2021";
        }
        else if (nameUpper.Contains("ULTRA") && nameUpper.Contains("285K"))
        {
            TxtCodename.Text = "Arrow Lake"; TxtLithography.Text = "TSMC N3B";
            TxtTdp.Text = "125W (250W PL2)"; TxtReleaseYear.Text = "2024";
        }
        else if (nameUpper.Contains("ULTRA") && (nameUpper.Contains("265K") || nameUpper.Contains("245K")))
        {
            TxtCodename.Text = "Arrow Lake"; TxtLithography.Text = "TSMC N3B";
            TxtTdp.Text = "125W"; TxtReleaseYear.Text = "2024";
        }
        // AMD
        else if (nameUpper.Contains("RYZEN 9 9950"))
        {
            TxtCodename.Text = "Granite Ridge (Zen 5)"; TxtLithography.Text = "TSMC 4nm";
            TxtTdp.Text = "170W"; TxtReleaseYear.Text = "2024";
        }
        else if (nameUpper.Contains("RYZEN 9 7950"))
        {
            TxtCodename.Text = "Raphael (Zen 4)"; TxtLithography.Text = "TSMC 5nm";
            TxtTdp.Text = "170W"; TxtReleaseYear.Text = "2022";
        }
        else if (nameUpper.Contains("RYZEN 7 7800"))
        {
            TxtCodename.Text = "Raphael (Zen 4)"; TxtLithography.Text = "TSMC 5nm";
            TxtTdp.Text = "120W"; TxtReleaseYear.Text = "2023";
        }
        else if (nameUpper.Contains("RYZEN 7 7700"))
        {
            TxtCodename.Text = "Raphael (Zen 4)"; TxtLithography.Text = "TSMC 5nm";
            TxtTdp.Text = "65W"; TxtReleaseYear.Text = "2023";
        }
        else if (nameUpper.Contains("RYZEN 5 7600"))
        {
            TxtCodename.Text = "Raphael (Zen 4)"; TxtLithography.Text = "TSMC 5nm";
            TxtTdp.Text = "65W"; TxtReleaseYear.Text = "2023";
        }
        else if (nameUpper.Contains("RYZEN 9 5950"))
        {
            TxtCodename.Text = "Vermeer (Zen 3)"; TxtLithography.Text = "TSMC 7nm";
            TxtTdp.Text = "105W"; TxtReleaseYear.Text = "2020";
        }
        else if (nameUpper.Contains("RYZEN 7 5800") || nameUpper.Contains("RYZEN 7 5700"))
        {
            TxtCodename.Text = "Vermeer (Zen 3)"; TxtLithography.Text = "TSMC 7nm";
            TxtTdp.Text = "105W / 65W"; TxtReleaseYear.Text = "2020";
        }
        else if (nameUpper.Contains("RYZEN 5 5600"))
        {
            TxtCodename.Text = "Vermeer (Zen 3)"; TxtLithography.Text = "TSMC 7nm";
            TxtTdp.Text = "65W"; TxtReleaseYear.Text = "2022";
        }
        else
        {
            TxtCodename.Text = "--";
            TxtLithography.Text = "--";
            TxtTdp.Text = "--";
            TxtReleaseYear.Text = "--";
        }
    }

    private void LoadProfessionalInfo()
    {
        // ISA detection via Environment + known flags
        var isa = new List<string>();
        // Use CPUID-like detection via WMI capabilities
        try
        {
            // Check via registry or known patterns for modern ISAs
            if (Environment.Is64BitOperatingSystem) isa.Add("x86-64");
            isa.Add("MMX"); isa.Add("SSE"); isa.Add("SSE2");

            // Detect SSE3/SSSE3/SSE4 via WMI or assume available on modern CPUs
            using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_Processor");
            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                string name = obj["Name"]?.ToString() ?? "";
                string caption = obj["Caption"]?.ToString() ?? "";
                string combined = (name + " " + caption).ToUpper();

                if (combined.Contains("SSE4.2")) isa.Add("SSE4.2");
                else if (combined.Contains("SSE4.1")) isa.Add("SSE4.1");

                if (combined.Contains("SSSE3")) isa.Add("SSSE3");
                else isa.Add("SSSE3 (assumed)");

                if (combined.Contains("AVX512") || IsAvx512Supported()) isa.Add("AVX-512");
                if (combined.Contains("AVX2")) isa.Add("AVX2");
                else isa.Add("AVX2 (assumed)");
                if (combined.Contains("AVX")) isa.Add("AVX");
                else isa.Add("AVX (assumed)");

                if (combined.Contains("FMA3") || combined.Contains("FMA")) isa.Add("FMA3");
                if (combined.Contains("AES")) isa.Add("AES-NI");
                if (combined.Contains("SHA")) isa.Add("SHA");

                isa.Add("BMI1"); isa.Add("BMI2");

                TxtMicrocode.Text = obj["ExtClock"]?.ToString() ?? "--";
                break;
            }

            TxtIsa.Text = string.Join(" / ", isa);
            TxtIsaFull.Text = string.Join(", ", isa);
        }
        catch
        {
            TxtIsa.Text = "x86-64, MMX, SSE, SSE2, SSE3, SSSE3, SSE4.1, SSE4.2, AVX, AVX2";
            TxtIsaFull.Text = TxtIsa.Text;
            TxtMicrocode.Text = "--";
        }

        // Virtualization detection via registry
        try
        {
            var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity");
            bool hvci = key?.GetValue("Enabled") is int v && v == 1;
            key?.Close();

            // Check Hyper-V status
            bool hyperV = false;
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT * FROM Win32_ComputerSystem WHERE HypervisorPresent=True");
                hyperV = searcher.Get().Count > 0;
            }
            catch { }

            if (hvci) TxtVirtualization.Text = "Hyper-V (HVCI Enabled)";
            else if (hyperV) TxtVirtualization.Text = "Hyper-V (Active)";
            else TxtVirtualization.Text = "VT-x / AMD-V Available";
        }
        catch
        {
            TxtVirtualization.Text = "VT-x / AMD-V Available";
        }

        // Features
        var features = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_Processor");
            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                if (obj["VirtualizationFirmwareEnabled"] is bool vfe && vfe) features.Add("VT-x/AMD-V");
                if (obj["SecondLevelAddressTranslationExtensions"] is bool slat && slat) features.Add("SLAT");
                features.Add($"L1: {(obj["L1CacheSize"] ?? "?")}");
                features.Add($"L2: {(obj["L2CacheSize"] ?? "?")}");
                features.Add($"L3: {(obj["L3CacheSize"] ?? "?")}");
                break;
            }
        }
        catch { }
        TxtFeatures.Text = features.Count > 0 ? string.Join(" | ", features) : "--";

        // Power plan
        LoadPowerPlan();
    }

    private void LoadPowerPlan()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powercfg",
                Arguments = "/getactivescheme",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            string output = proc?.StandardOutput.ReadToEnd() ?? "";
            proc?.WaitForExit();

            // Parse: "Power Scheme GUID: XXXXX  (Balanced)"
            int idx = output.IndexOf('(');
            if (idx >= 0)
            {
                int end = output.IndexOf(')', idx);
                if (end > idx)
                    TxtPowerPlan.Text = output.Substring(idx + 1, end - idx - 1).Trim();
                else
                    TxtPowerPlan.Text = output.Trim();
            }
            else TxtPowerPlan.Text = output.Trim();
        }
        catch
        {
            TxtPowerPlan.Text = "--";
        }
    }

    private static bool IsAvx512Supported()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT * FROM Win32_Processor WHERE Name LIKE '%AVX512%' OR Name LIKE '%AVX-512%'");
            return searcher.Get().Count > 0;
        }
        catch { return false; }
    }

    // ========================
    //  Layer 2-3: Real-Time + Diagnostics
    // ========================

    private void OnSensorsUpdated(List<SensorReading> readings)
    {
        Dispatcher.Invoke(() =>
        {
            TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");
            var cpuReadings = readings.Where(r => r.HardwareType.Contains("Cpu")).ToList();

            // Package temp
            var pkgTemp = cpuReadings.FirstOrDefault(r =>
                r.Name.Contains("Package") && r.SensorType == "Temperature");
            if (pkgTemp?.Value != null)
            {
                TxtPkgTemp.Text = $"{pkgTemp.Value:F0} C";
                if (pkgTemp.Value > 85)
                    TxtPkgTemp.BeginStoryboard((Storyboard)FindResource("DangerPulse"));
            }
            else TxtPkgTemp.Text = "-- C";

            // Package Power
            var pkgPower = cpuReadings.FirstOrDefault(r =>
                r.SensorType == "Power" && (r.Name.Contains("Package") || r.Name.Contains("CPU Package")));
            TxtPkgPower.Text = pkgPower?.Value != null ? $"{pkgPower.Value:F1} W" : "-- W";

            // Vcore — broad matching for LibreHardwareMonitor naming variations
            var vcore = cpuReadings.FirstOrDefault(r =>
                r.SensorType == "Voltage" && IsVcoreSensor(r.Name));
            TxtVcore.Text = vcore?.Value != null ? $"{vcore.Value:F3} V" : "-- V";

            // IA Current
            var iaCurrent = cpuReadings.FirstOrDefault(r =>
                r.Name.Contains("IA") && r.SensorType == "Current");
            TxtIaCurrent.Text = iaCurrent?.Value != null ? $"{iaCurrent.Value:F1} A" : "-- A";

            // CPU Fan
            var fan = readings.FirstOrDefault(r =>
                r.SensorType == "Fan" && (r.Name.Contains("CPU") || r.Name.Contains("Processor")));
            TxtCpuFan.Text = fan?.Value != null ? $"{fan.Value:F0} RPM" : "-- RPM";

            // Total Load
            var totalLoad = cpuReadings.FirstOrDefault(r =>
                r.SensorType == "Load" && (r.Name.Contains("Total") || r.Name.Contains("CPU Total")));
            TxtTotalLoad.Text = totalLoad?.Value != null ? $"{totalLoad.Value:F1}%" : "--%";

            // Per-core
            var coreClockReadings = cpuReadings.Where(r => r.SensorType == "Clock" && IsCoreSensor(r.Name)).ToList();
            var coreTempReadings = cpuReadings.Where(r => r.SensorType == "Temperature" && IsCoreSensor(r.Name)).ToList();
            BuildCoreGrid(coreClockReadings, coreTempReadings);

            // Track per-core frequencies for chart
            foreach (var cr in coreClockReadings)
            {
                string coreId = ExtractCoreName(cr.Name);
                if (coreId == null || cr.Value == null) continue;
                if (!_freqPerCore.ContainsKey(coreId)) _freqPerCore[coreId] = new Queue<RealTimePoint>();
                _freqPerCore[coreId].Enqueue(new RealTimePoint { Time = DateTime.Now, Value = cr.Value.Value });
                while (_freqPerCore[coreId].Count > 300) _freqPerCore[coreId].Dequeue();
            }

            // Track core temps for delta
            _coreTemps.Clear();
            foreach (var tr in coreTempReadings)
            {
                string coreId = ExtractCoreName(tr.Name);
                if (coreId != null && tr.Value != null) _coreTemps[coreId] = tr.Value.Value;
            }

            // Voltage history — VID with broad matching
            var vid = cpuReadings.FirstOrDefault(r => r.SensorType == "Voltage" && IsVidSensor(r.Name));
            if (vid?.Value != null)
            {
                _vidHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = vid.Value.Value });
                while (_vidHistory.Count > 300) _vidHistory.Dequeue();
            }
            if (vcore?.Value != null)
            {
                _vcoreHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = vcore.Value.Value });
                while (_vcoreHistory.Count > 300) _vcoreHistory.Dequeue();
            }

            // V-F samples
            if (vcore?.Value != null && coreClockReadings.Count > 0)
            {
                double avgFreq = coreClockReadings.Where(c => c.Value.HasValue).Average(c => c.Value!.Value);
                _vfSamples.Add(new VfPoint { Voltage = vcore.Value.Value, Frequency = avgFreq });
                if (_vfSamples.Count > 200) _vfSamples.RemoveAt(0);
            }

            // Temp history (min/max/avg)
            if (coreTempReadings.Count > 0)
            {
                var temps = coreTempReadings.Where(t => t.Value.HasValue).Select(t => t.Value!.Value).ToList();
                if (temps.Count > 0)
                {
                    _tempMaxHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = temps.Max() });
                    _tempMinHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = temps.Min() });
                    _tempAvgHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = temps.Average() });
                    while (_tempMaxHistory.Count > 300) { _tempMaxHistory.Dequeue(); _tempMinHistory.Dequeue(); _tempAvgHistory.Dequeue(); }
                }
            }

            // Core temp delta
            if (_coreTemps.Count >= 2)
            {
                double delta = _coreTemps.Values.Max() - _coreTemps.Values.Min();
                string color = delta > 15 ? "(RED)" : delta > 10 ? "(WARN)" : "";
                TxtCoreDelta.Text = $"{delta:F1} C {color}";
                if (delta > 15)
                    TxtCoreDelta.Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8));
                else if (delta > 10)
                    TxtCoreDelta.Foreground = new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF));
                else
                    TxtCoreDelta.Foreground = new SolidColorBrush(Color.FromRgb(0x89, 0xB4, 0xFA));
            }

            // Throttle detection
            DetectThrottle(cpuReadings);

            // Silicon quality
            LoadSiliconQuality(cpuReadings);

            // Stress test data
            if (_stressCts != null && !_stressCts.IsCancellationRequested)
            {
                if (pkgTemp?.Value != null)
                {
                    _stressPeakTemp = Math.Max(_stressPeakTemp, pkgTemp.Value.Value);
                    _stressTempHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = pkgTemp.Value.Value });
                    while (_stressTempHistory.Count > 800) _stressTempHistory.Dequeue();
                }
                if (coreClockReadings.Count > 0)
                    _stressCurrentFreq = coreClockReadings.Where(c => c.Value.HasValue).Average(c => c.Value!.Value);
            }
        });
    }

    private static bool IsCoreSensor(string name)
    {
        return name.Contains("Core") && !name.Contains("Package") && !name.Contains("Total")
               && !name.Contains("Distance") && !name.Contains("Max");
    }

    private static bool IsVcoreSensor(string name)
    {
        // Match Vcore across LibreHardwareMonitor naming variants:
        // "Vcore", "VCore", "CPU Core", "CPU VCore", "CPU Core Voltage", "Core", "CPU Core VID"
        // But NOT VID sensors
        string n = name.ToUpperInvariant();
        if (n.Contains("VID") && !n.Contains("VCORE")) return false;
        return n.Contains("VCORE") || n == "CPU CORE" || n == "CORE"
            || n.Contains("CPU CORE VOLTAGE");
    }

    private static bool IsVidSensor(string name)
    {
        // Match VID: "VID", "CPU VID", "CPU Core VID", "VID #0", etc.
        string n = name.ToUpperInvariant();
        return n.Contains("VID") && !n.Contains("VCORE");
    }

    private static string? ExtractCoreName(string name)
    {
        // "CPU Core #1", "Core #3", "Core 5 T0"
        string cleaned = name.Replace("CPU Core #", "").Replace("Core #", "").Replace("Core ", "");
        int spaceIdx = cleaned.IndexOf(' ');
        if (spaceIdx > 0) cleaned = cleaned.Substring(0, spaceIdx);
        if (int.TryParse(cleaned.Trim('#'), out _)) return cleaned.Trim('#');
        return null;
    }

    private void BuildCoreGrid(List<SensorReading> clocks, List<SensorReading> temps)
    {
        var cores = new Dictionary<string, (double? clock, double? temp)>();
        foreach (var r in clocks)
        {
            var id = ExtractCoreName(r.Name);
            if (id == null) continue;
            if (!cores.ContainsKey(id)) cores[id] = (null, null);
            cores[id] = (r.Value, cores[id].temp);
        }
        foreach (var r in temps)
        {
            var id = ExtractCoreName(r.Name);
            if (id == null) continue;
            if (!cores.ContainsKey(id)) cores[id] = (null, null);
            cores[id] = (cores[id].clock, r.Value);
        }

        CoreGridPanel.Children.Clear();
        foreach (var kv in cores.OrderBy(k => int.TryParse(k.Key, out int n) ? n : 999))
        {
            var card = new Border
            {
                Style = (Style)FindResource("CardBorder"),
                Width = 100,
                Margin = new Thickness(0, 0, 6, 6),
                Padding = new Thickness(8)
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = $"Core #{kv.Key}",
                Foreground = new SolidColorBrush(Color.FromRgb(0x89, 0xB4, 0xFA)),
                FontSize = 11, FontWeight = FontWeights.Bold
            });
            sp.Children.Add(new TextBlock
            {
                Text = kv.Value.clock.HasValue ? $"{kv.Value.clock:F0} MHz" : "-- MHz",
                Foreground = new SolidColorBrush(Color.FromRgb(0xCD, 0xD6, 0xF4)),
                FontSize = 13, FontWeight = FontWeights.SemiBold
            });
            var tempColor = kv.Value.temp > 85 ? Color.FromRgb(0xF3, 0x8B, 0xA8) :
                kv.Value.temp > 75 ? Color.FromRgb(0xF9, 0xE2, 0xAF) : Color.FromRgb(0xA6, 0xE3, 0xA1);
            sp.Children.Add(new TextBlock
            {
                Text = kv.Value.temp.HasValue ? $"{kv.Value.temp:F0} C" : "-- C",
                Foreground = new SolidColorBrush(tempColor),
                FontSize = 12
            });
            card.Child = sp;
            CoreGridPanel.Children.Add(card);
        }
    }

    // ========================
    //  Throttle Detection
    // ========================

    private void DetectThrottle(List<SensorReading> cpuReadings)
    {
        var throttles = cpuReadings.Where(r =>
            r.Name.Contains("Throttle") || r.Name.Contains("Throttling") ||
            r.Name.Contains("PROCHOT") || r.Name.Contains("Limit Reasons")).ToList();

        bool isThrottling = throttles.Any(t => t.Value != null && t.Value > 0.5);
        if (isThrottling)
        {
            var reasons = throttles.Where(t => t.Value != null && t.Value > 0.5)
                .Select(t => $"{t.Name}={t.Value:F0}").ToList();
            TxtThrottleStatus.Text = $"THROTTLING: {string.Join(", ", reasons)}";
            TxtThrottleStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8));

            // Start or extend throttle event
            if (_activeThrottle == null)
            {
                _activeThrottle = new ThrottleEvent
                {
                    StartTime = DateTime.Now,
                    Reason = string.Join(", ", reasons)
                };
            }
            else
            {
                _activeThrottle.Reason = string.Join(", ", reasons);
                _activeThrottle.Duration = (DateTime.Now - _activeThrottle.StartTime).ToString(@"mm\:ss");
            }
        }
        else
        {
            if (_activeThrottle != null)
            {
                // Throttle ended - record event
                _activeThrottle.Duration = (DateTime.Now - _activeThrottle.StartTime).ToString(@"mm\:ss");
                _activeThrottle.Time = $"{_activeThrottle.StartTime:HH:mm:ss} - {DateTime.Now:HH:mm:ss}";
                _throttleHistory.Insert(0, _activeThrottle);
                while (_throttleHistory.Count > 50) _throttleHistory.RemoveAt(_throttleHistory.Count - 1);
                _activeThrottle = null;
            }
            TxtThrottleStatus.Text = "OK - No throttling detected";
            TxtThrottleStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1));
        }
        ThrottleHistoryList.ItemsSource = _throttleHistory;
    }

    // ========================
    //  Layer 4: Silicon Quality
    // ========================

    private void LoadSiliconQuality(List<SensorReading> cpuReadings)
    {
        // SP detection (ASUS ROG boards mainly)
        var sp = cpuReadings.FirstOrDefault(r =>
            (r.Name.Contains("SP") || r.Name.Contains("Silicon")) && r.SensorType == "Level");
        bool hasSp = sp?.Value != null;
        TxtSpScore.Text = hasSp ? $"{sp!.Value:F0}" : "N/A (V-F分析)";

        // ES/QS detection with clear labels
        string cpuName = TxtCpuName.Text.ToUpper();
        bool isEs = cpuName.Contains("ENGINEERING SAMPLE") || cpuName.Contains("(ES)")
            || (cpuName.EndsWith(" ES") && !cpuName.Contains("PROCESS"));
        bool isQs = cpuName.Contains("QUALIFICATION SAMPLE") || cpuName.Contains("(QS)");

        if (isEs)
        {
            TxtSampleType.Text = "⚠ 工程样品 (ES)";
            TxtSampleType.Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8));
        }
        else if (isQs)
        {
            TxtSampleType.Text = "⚠ 资格样品 (QS)";
            TxtSampleType.Foreground = new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF));
        }
        else
        {
            TxtSampleType.Text = "正常零售版";
            TxtSampleType.Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1));
        }

        // V-F dynamic analysis (always run, regardless of SP)
        if (_vfSamples.Count >= 5)
        {
            double n = _vfSamples.Count;
            double sumV = _vfSamples.Sum(p => p.Voltage);
            double sumF = _vfSamples.Sum(p => p.Frequency);
            double sumVF = _vfSamples.Sum(p => p.Voltage * p.Frequency);
            double sumV2 = _vfSamples.Sum(p => p.Voltage * p.Voltage);

            // freq = slope * voltage + intercept
            double slope = (n * sumVF - sumV * sumF) / (n * sumV2 - sumV * sumV);
            double intercept = (sumF - slope * sumV) / n;

            if (slope > 0)
            {
                // mV per GHz: how much extra voltage per GHz frequency
                double mVperGHz = 1000.0 / slope;

                double latestV = _vfSamples.Last().Voltage;
                double latestF = _vfSamples.Last().Frequency;
                TxtVfStatus.Text = $"当前 {latestF:F0} MHz @ {latestV:F3} V  |  拟合: F = {slope:F0}·V + {intercept:F0}";

                string grade;
                double thresholdExcellent, thresholdGood;
                if (TxtCpuName.Text.ToUpper().Contains("RYZEN"))
                { thresholdExcellent = 60; thresholdGood = 90; }
                else
                { thresholdExcellent = 80; thresholdGood = 120; }

                if (mVperGHz < thresholdExcellent)
                    grade = "体质偏优";
                else if (mVperGHz < thresholdGood)
                    grade = "体质正常";
                else
                    grade = "体质偏弱";

                var gradeColor = mVperGHz < thresholdExcellent
                    ? new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1))
                    : mVperGHz < thresholdGood
                        ? new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF))
                        : new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8));

                TxtVfSlope.Text = $"V-F 斜率: {mVperGHz:F1} mV/GHz → {grade}";
                TxtVfSlope.Foreground = gradeColor;
            }
            else
            {
                TxtVfStatus.Text = "V-F 数据异常 (斜率非正)，请等待更多采样";
                TxtVfSlope.Text = "V-F 斜率: 待计算";
            }
        }
        else
        {
            TxtVfStatus.Text = $"V-F 数据采集中... ({_vfSamples.Count}/5 点)";
            TxtVfSlope.Text = "V-F 斜率: 待计算";
        }
    }

    // ========================
    //  Layer 6: Stress Test
    // ========================

    private void BtnStressStart_Click(object sender, RoutedEventArgs e)
    {
        _stressCts?.Cancel();
        _stressCts = new CancellationTokenSource();
        _stressPeakTemp = 0;
        _stressCurrentFreq = 0;
        _stressHadThrottle = false;
        _stressThrottleReason = "";
        _stressTempHistory.Clear();
        _stressStartTime = DateTime.Now;
        _stressElapsedSec = 0;

        TxtStressScore.Text = "测试进行中...";
        TxtStressScore.Foreground = new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF));
        TxtStressPeakTemp.Text = "-- C";
        TxtStressFreq.Text = "-- MHz";

        BtnStressStart.IsEnabled = false;
        BtnStressStop.IsEnabled = true;

        // Stress UI timer
        _stressUiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _stressUiTimer.Tick += (_, _) =>
        {
            _stressElapsedSec = (int)(DateTime.Now - _stressStartTime).TotalSeconds;
            TxtStressTimer.Text = $"{_stressElapsedSec / 60:D2}:{_stressElapsedSec % 60:D2}";
            TxtStressPeakTemp.Text = $"{_stressPeakTemp:F0} C";
            TxtStressFreq.Text = $"{_stressCurrentFreq:F0} MHz";

            if (_stressElapsedSec >= 300) // 5 minutes
            {
                StopStressTest();
            }
        };
        _stressUiTimer.Start();

        // Launch stress threads
        int threadCount = Environment.ProcessorCount;
        var token = _stressCts.Token;
        for (int i = 0; i < threadCount; i++)
        {
            Task.Run(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    // Heavy math loop
                    double x = 0;
                    for (int j = 0; j < 500000; j++)
                        x += Math.Sqrt(j * 0.0001 + 1) * Math.Cos(j * 0.001);
                    if (token.IsCancellationRequested) break;
                }
            }, token);
        }

        // Background throttle monitoring
        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(500, token);
                if (TxtThrottleStatus.Text.StartsWith("THROTTLING"))
                {
                    _stressHadThrottle = true;
                    _stressThrottleReason = TxtThrottleStatus.Text;
                }
            }
        }, token);
    }

    private void BtnStressStop_Click(object sender, RoutedEventArgs e)
    {
        StopStressTest();
    }

    private void StopStressTest()
    {
        _stressCts?.Cancel();
        _stressUiTimer?.Stop();
        _stressUiTimer = null;

        BtnStressStart.IsEnabled = true;
        BtnStressStop.IsEnabled = false;
        TxtStressTimer.Text = $"{_stressElapsedSec / 60:D2}:{_stressElapsedSec % 60:D2} (已停止)";

        // Score
        string score;
        if (_stressHadThrottle)
            score = $"散热不足 - 检测到降频: {_stressThrottleReason}";
        else if (_stressPeakTemp > 95)
            score = $"散热不足 - 温度峰值 {_stressPeakTemp:F0}C > 95C";
        else if (_stressPeakTemp >= 85)
            score = $"良好 - 温度峰值 {_stressPeakTemp:F0}C (85-95C)";
        else
            score = $"优秀 - 温度峰值 {_stressPeakTemp:F0}C < 85C";

        TxtStressScore.Text = score;
        TxtStressScore.Foreground = _stressHadThrottle || _stressPeakTemp > 95
            ? new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8))
            : _stressPeakTemp >= 85
                ? new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF))
                : new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1));
    }


    // ========================
    //  Chart Drawing
    // ========================

    private void DrawAllCharts()
    {
        DrawFreqChart();
        DrawVoltageChart();
        DrawTempChart();
        DrawVfScatter();
        if (_stressCts != null && !_stressCts.IsCancellationRequested)
            DrawStressChart();
    }

    private void DrawFreqChart()
    {
        FreqChart.Children.Clear();
        double w = FreqChart.ActualWidth, h = FreqChart.ActualHeight;
        if (w <= 0 || h <= 0 || _freqPerCore.Count == 0) return;

        double margin = 35, topM = 10, botM = 25, cw = w - margin - 8, ch = h - topM - botM;

        double maxVal = _freqPerCore.Values.SelectMany(q => q).Max(p => p.Value);
        maxVal = Math.Ceiling(maxVal / 500) * 500;
        if (maxVal < 1000) maxVal = 1000;

        DrawGridAndAxis(FreqChart, margin, topM, cw, ch, maxVal, "MHz");

        var colors = new[] {
            Color.FromRgb(0x89,0xB4,0xFA), Color.FromRgb(0xA6,0xE3,0xA1),
            Color.FromRgb(0xF9,0xE2,0xAF), Color.FromRgb(0xF3,0x8B,0xA8),
            Color.FromRgb(0xCB,0xA6,0xF7), Color.FromRgb(0x94,0xE2,0xD5),
            Color.FromRgb(0xF2,0xCD,0xCD), Color.FromRgb(0xBA,0xB4,0xF7)
        };
        int ci = 0;
        foreach (var kv in _freqPerCore.OrderBy(k => int.TryParse(k.Key, out int n) ? n : 999))
        {
            var poly = new Polyline
            {
                Stroke = new SolidColorBrush(colors[ci % colors.Length]),
                StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round
            };
            var points = kv.Value.ToList();
            for (int i = 0; i < points.Count; i++)
            {
                double x = margin + cw * i / 300;
                double y = topM + ch * (1 - points[i].Value / maxVal);
                poly.Points.Add(new Point(x, y));
            }
            FreqChart.Children.Add(poly);
            ci++;
        }
    }

    private void DrawVoltageChart()
    {
        VoltageChart.Children.Clear();
        double w = VoltageChart.ActualWidth, h = VoltageChart.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double margin = 35, topM = 10, botM = 25, cw = w - margin - 8, ch = h - topM - botM;

        double maxV = 1.6;
        if (_vidHistory.Count > 0) maxV = Math.Ceiling(_vidHistory.Max(p => p.Value) * 100) / 100 + 0.1;
        if (_vcoreHistory.Count > 0) maxV = Math.Max(maxV, Math.Ceiling(_vcoreHistory.Max(p => p.Value) * 100) / 100 + 0.1);
        if (maxV < 1.2) maxV = 1.5;

        DrawGridAndAxis(VoltageChart, margin, topM, cw, ch, maxV, "V");

        // VID (orange)
        DrawSingleCurve(VoltageChart, _vidHistory.ToList(), margin, topM, cw, ch, maxV,
            Color.FromRgb(0xF9, 0xE2, 0xAF));
        // Vcore (blue)
        DrawSingleCurve(VoltageChart, _vcoreHistory.ToList(), margin, topM, cw, ch, maxV,
            Color.FromRgb(0x89, 0xB4, 0xFA));

        // Legend
        DrawLegendItem(VoltageChart, w - 65, 4, "VID", Color.FromRgb(0xF9, 0xE2, 0xAF));
        DrawLegendItem(VoltageChart, w - 125, 4, "Vcore", Color.FromRgb(0x89, 0xB4, 0xFA));
    }

    private void DrawTempChart()
    {
        TempChart.Children.Clear();
        double w = TempChart.ActualWidth, h = TempChart.ActualHeight;
        if (w <= 0 || h <= 0 || _tempMaxHistory.Count == 0) return;

        double margin = 35, topM = 10, botM = 25, cw = w - margin - 8, ch = h - topM - botM;

        double maxVal = Math.Max(100, Math.Ceiling(_tempMaxHistory.Max(p => p.Value) / 10) * 10);
        DrawGridAndAxis(TempChart, margin, topM, cw, ch, maxVal, "C");

        DrawSingleCurve(TempChart, _tempMaxHistory.ToList(), margin, topM, cw, ch, maxVal,
            Color.FromRgb(0xF3, 0x8B, 0xA8)); // Max - red
        DrawSingleCurve(TempChart, _tempAvgHistory.ToList(), margin, topM, cw, ch, maxVal,
            Color.FromRgb(0x89, 0xB4, 0xFA)); // Avg - blue
        DrawSingleCurve(TempChart, _tempMinHistory.ToList(), margin, topM, cw, ch, maxVal,
            Color.FromRgb(0xA6, 0xE3, 0xA1)); // Min - green
    }

    private void DrawVfScatter()
    {
        VfScatterChart.Children.Clear();
        double w = VfScatterChart.ActualWidth, h = VfScatterChart.ActualHeight;
        if (w <= 0 || h <= 0 || _vfSamples.Count == 0) return;

        double margin = 40, topM = 10, botM = 25, cw = w - margin - 8, ch = h - topM - botM;

        double minV = _vfSamples.Min(p => p.Voltage);
        double maxV = _vfSamples.Max(p => p.Voltage);
        double minF = _vfSamples.Min(p => p.Frequency);
        double maxF = _vfSamples.Max(p => p.Frequency);
        double vRange = maxV - minV;
        double fRange = maxF - minF;
        if (vRange < 0.001) vRange = 0.1;
        if (fRange < 100) fRange = 1000;

        DrawGridAndAxis(VfScatterChart, margin, topM, cw, ch, maxF, "MHz");

        // X-axis label
        VfScatterChart.Children.Add(new TextBlock
        {
            Text = $"Voltage: {minV:F3} - {maxV:F3} V",
            Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
            FontSize = 9, FontFamily = new FontFamily("Consolas"),
            Margin = new Thickness(margin, h - botM + 3, 0, 0)
        });

        foreach (var pt in _vfSamples)
        {
            double x = margin + cw * (pt.Voltage - minV) / vRange;
            double y = topM + ch * (1 - (pt.Frequency - minF) / fRange);
            var dot = new Ellipse
            {
                Width = 3, Height = 3,
                Fill = new SolidColorBrush(Color.FromRgb(0x89, 0xB4, 0xFA)),
                Opacity = 0.6
            };
            Canvas.SetLeft(dot, x - 1.5);
            Canvas.SetTop(dot, y - 1.5);
            VfScatterChart.Children.Add(dot);
        }
    }

    private void DrawStressChart()
    {
        StressChart.Children.Clear();
        double w = StressChart.ActualWidth, h = StressChart.ActualHeight;
        if (w <= 0 || h <= 0 || _stressTempHistory.Count < 2) return;

        double margin = 35, topM = 10, botM = 25, cw = w - margin - 8, ch = h - topM - botM;
        double maxVal = Math.Max(100, Math.Ceiling(_stressTempHistory.Max(p => p.Value) / 10) * 10);

        DrawGridAndAxis(StressChart, margin, topM, cw, ch, maxVal, "C");
        DrawSingleCurve(StressChart, _stressTempHistory.ToList(), margin, topM, cw, ch, maxVal,
            Color.FromRgb(0xF3, 0x8B, 0xA8), 2);
    }

    private static void DrawGridAndAxis(Canvas canvas, double margin, double topM,
        double cw, double ch, double maxVal, string unit)
    {
        int gridLines = 5;
        for (int i = 0; i <= gridLines; i++)
        {
            double y = topM + ch * i / gridLines;
            canvas.Children.Add(new Line
            {
                X1 = margin, Y1 = y, X2 = margin + cw, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)), StrokeThickness = 0.5
            });
            double labelVal = maxVal - (maxVal * i / gridLines);
            canvas.Children.Add(new TextBlock
            {
                Text = $"{labelVal:F0}",
                Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
                FontSize = 9, FontFamily = new FontFamily("Consolas"),
                Margin = new Thickness(2, y - 7, 0, 0)
            });
        }
    }

    private static void DrawSingleCurve(Canvas canvas, List<RealTimePoint> points,
        double margin, double topM, double cw, double ch, double maxVal,
        Color color, double thickness = 1.2)
    {
        if (points.Count < 2) return;
        var poly = new Polyline
        {
            Stroke = new SolidColorBrush(color),
            StrokeThickness = thickness,
            StrokeLineJoin = PenLineJoin.Round
        };
        for (int i = 0; i < points.Count; i++)
        {
            double x = margin + cw * i / 300;
            double y = topM + ch * (1 - points[i].Value / maxVal);
            poly.Points.Add(new Point(x, y));
        }
        canvas.Children.Add(poly);
    }

    private static void DrawLegendItem(Canvas canvas, double x, double y,
        string label, Color color)
    {
        var line = new Line
        {
            X1 = 0, Y1 = 7, X2 = 14, Y2 = 7,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = 2
        };
        Canvas.SetLeft(line, x);
        Canvas.SetTop(line, y);
        canvas.Children.Add(line);

        var txt = new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(Color.FromRgb(0xCD, 0xD6, 0xF4)),
            FontSize = 9, FontFamily = new FontFamily("Consolas")
        };
        Canvas.SetLeft(txt, x + 18);
        Canvas.SetTop(txt, y + 1);
        canvas.Children.Add(txt);
    }
}

// Helper types
public class ThrottleEvent
{
    public string Time { get; set; } = "";
    public string Duration { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime StartTime { get; set; }
}

public class VfPoint
{
    public double Voltage { get; set; }
    public double Frequency { get; set; }
}
