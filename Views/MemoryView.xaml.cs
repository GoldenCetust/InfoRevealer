using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Timers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using InfoRevealer.Models;
using InfoRevealer.Services;
using Timer = System.Timers.Timer;

namespace InfoRevealer.Views;

public partial class MemoryView : UserControl
{
    // ----- Services & Infrastructure -----
    private HardwareMonitorService? _hw;
    private Timer? _chartTimer;
    private readonly Queue<RealTimePoint> _usedHistory = new();
    private readonly List<MemModuleInfo> _modules = new();

    private double _memTotalGb;
    private double _configuredSpeedMhz;
    private double _maxSpeedMhz;
    private string _ddrType = "";
    private string _partNumber = "";
    private int _channelCount;

    // ----- Timings Cache -----
    private uint _tCL, _tRCD, _tRP, _tRAS;
    private uint _tRFC, _tWR, _tWTR, _tRRD, _tRTP;
    private uint _tFAW, _tCWL, _tRDRD, _tWRWR, _tRDWR, _tWRRD;
    private uint _commandRate;

    // ----- Sensors Cache -----
    private double _curClockMhz, _curVoltage;
    private double _pmicTemp = double.NaN, _spdHubTemp = double.NaN;

    // ----- Diagnostic running flag -----
    private bool _benchmarkRunning;

    public MemoryView() => InitializeComponent();

    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
        hw.SensorsUpdated += OnSensorsUpdated;
        RefreshAll();

        _chartTimer = new Timer(1000);
        _chartTimer.Elapsed += (_, _) => Dispatcher.Invoke(DrawChart);
        _chartTimer.Start();
    }

    // ====================================================================
    // L1: BASIC INFO  (WMI Win32_PhysicalMemory + Win32_OperatingSystem)
    // ====================================================================
    private void LoadBasicInfo()
    {
        BasicInfoCards.Children.Clear();
        _modules.Clear();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Capacity,ConfiguredClockSpeed,Speed,SMBIOSMemoryType,Manufacturer," +
                "DeviceLocator,ConfiguredVoltage,DataWidth,TotalWidth,FormFactor," +
                "PartNumber,SerialNumber,CASLatency,MaxVoltage,MinVoltage " +
                "FROM Win32_PhysicalMemory");

            int slotIdx = 0;
            double totalCapGb = 0;
            uint configuredSpeed = 0, maxSpeed = 0;
            var manufacturers = new HashSet<string>();
            var ddrTypes = new HashSet<string>();
            var locators = new List<string>();

            foreach (ManagementObject mem in searcher.Get().Cast<ManagementObject>())
            {
                slotIdx++;
                ulong capBytes = Convert.ToUInt64(mem["Capacity"] ?? 0UL);
                double capGb = capBytes / (1024.0 * 1024.0 * 1024.0);
                totalCapGb += capGb;

                uint cs = Convert.ToUInt32(mem["ConfiguredClockSpeed"] ?? 0);
                uint spd = Convert.ToUInt32(mem["Speed"] ?? 0);
                if (cs > configuredSpeed) configuredSpeed = cs;
                uint curMax = Math.Max(cs, spd);
                if (curMax > maxSpeed) maxSpeed = curMax;

                uint smbiosType = Convert.ToUInt32(mem["SMBIOSMemoryType"] ?? 0);
                string ddr = SmbiosToDdr(smbiosType);
                if (!string.IsNullOrEmpty(ddr)) ddrTypes.Add(ddr);

                string mfr = mem["Manufacturer"]?.ToString()?.Trim() ?? "Unknown";
                if (!string.IsNullOrEmpty(mfr) && mfr != "Unknown")
                    manufacturers.Add(mfr);

                string loc = mem["DeviceLocator"]?.ToString()?.Trim() ?? "";
                if (!string.IsNullOrEmpty(loc)) locators.Add(loc);

                string pn = mem["PartNumber"]?.ToString()?.Trim() ?? "N/A";
                string sn = mem["SerialNumber"]?.ToString()?.Trim() ?? "N/A";
                uint voltageMv = Convert.ToUInt32(mem["ConfiguredVoltage"] ?? 0);
                uint dataW = Convert.ToUInt32(mem["DataWidth"] ?? 64);
                uint totalW = Convert.ToUInt32(mem["TotalWidth"] ?? 64);
                ushort ff = Convert.ToUInt16(mem["FormFactor"] ?? 0);

                _modules.Add(new MemModuleInfo
                {
                    Slot = slotIdx,
                    CapacityGb = capGb,
                    Manufacturer = mfr,
                    PartNumber = pn,
                    SerialNumber = sn,
                    Speed = cs > 0 ? cs : spd,
                    MaxSpeed = spd > cs ? spd : cs,
                    DeviceLocator = loc,
                    VoltageMv = voltageMv,
                    DataWidth = dataW,
                    TotalWidth = totalW,
                    FormFactor = ff,
                    SmbiosType = smbiosType,
                    DdrType = ddr
                });
            }

            // Channel detection
            _channelCount = DetectChannelMode(locators);

            _memTotalGb = totalCapGb;
            _configuredSpeedMhz = configuredSpeed;
            _maxSpeedMhz = maxSpeed;
            _ddrType = ddrTypes.Count > 0 ? string.Join(" / ", ddrTypes) : "DDR?";
            if (_modules.Count > 0) _partNumber = _modules[0].PartNumber;

            // Fallback: total from OS
            if (totalCapGb < 0.1)
            {
                using var osSearch = new ManagementObjectSearcher(
                    "SELECT TotalVisibleMemorySize FROM Win32_OperatingSystem");
                foreach (ManagementObject os in osSearch.Get().Cast<ManagementObject>())
                {
                    ulong totalBytes = Convert.ToUInt64(os["TotalVisibleMemorySize"] ?? 0UL) * 1024;
                    totalCapGb = totalBytes / (1024.0 * 1024.0 * 1024.0);
                    _memTotalGb = totalCapGb;
                    break;
                }
            }

            // Render cards
            AddInfoCard(BasicInfoCards, "总容量", $"{totalCapGb:F1} GB");
            AddInfoCard(BasicInfoCards, "插槽数", $"{slotIdx} 条");
            AddInfoCard(BasicInfoCards, "类型", _ddrType);
            AddInfoCard(BasicInfoCards, "当前频率", configuredSpeed > 0 ? $"{configuredSpeed} MHz" : "?");
            AddInfoCard(BasicInfoCards, "通道模式", _channelCount > 1 ? $"{_channelCount} 通道" : "单通道");
            AddInfoCard(BasicInfoCards, "电压", _modules.Count > 0 && _modules[0].VoltageMv > 0
                ? $"{_modules[0].VoltageMv / 1000.0:F3} V" : "?");
            AddInfoCard(BasicInfoCards, "制造商", manufacturers.Count > 0
                ? string.Join(", ", manufacturers) : "?");
            AddInfoCard(BasicInfoCards, "插槽位置", string.Join(", ", locators));
        }
        catch (Exception wmiEx)
        {
            // Attempt PowerShell CIM fallback
            bool psFallbackOk = LoadBasicInfoViaPowerShell(wmiEx.Message);
            if (!psFallbackOk)
            {
                BasicInfoCards.Children.Add(new TextBlock
                {
                    Text = $"WMI 读取失败: {wmiEx.Message}\n(已尝试 PowerShell 回退，同样失败)",
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8)),
                    FontSize = 12
                });
            }
        }
    }

    private bool LoadBasicInfoViaPowerShell(string wmiError)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Get-CimInstance Win32_PhysicalMemory | Select-Object Capacity,ConfiguredClockSpeed,Speed,SMBIOSMemoryType,Manufacturer,DeviceLocator,ConfiguredVoltage,DataWidth,TotalWidth,FormFactor,PartNumber,SerialNumber | ConvertTo-Json\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p!.WaitForExit(8000);
            string json = p.StandardOutput.ReadToEnd().Trim();
            if (string.IsNullOrEmpty(json) || json == "[]")
            {
                // Try OS fallback for at least total capacity
                var osPsi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -Command \"[math]::Round((Get-CimInstance Win32_OperatingSystem).TotalVisibleMemorySize/1MB,1)\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var osp = Process.Start(osPsi);
                osp!.WaitForExit(5000);
                string totalGb = osp.StandardOutput.ReadToEnd().Trim();
                if (double.TryParse(totalGb, out double gb) && gb > 0)
                {
                    _memTotalGb = gb;
                    AddInfoCard(BasicInfoCards, "总容量", $"{gb:F1} GB");
                    return true;
                }
                return false;
            }

            // Parse JSON array using JsonDocument
            using var doc = JsonDocument.Parse(json);
            var modules = doc.RootElement.EnumerateArray().ToList();
            if (modules.Count == 0) return false;

            double totalCapGb = 0;
            uint configuredSpeed = 0, maxSpeed = 0;
            var manufacturers = new HashSet<string>();
            var ddrTypes = new HashSet<string>();
            var locators = new List<string>();
            int slotIdx = 0;

            foreach (var m in modules)
            {
                slotIdx++;
                ulong capBytes = 0;
                if (m.TryGetProperty("Capacity", out var capProp) && capProp.ValueKind != JsonValueKind.Null)
                    ulong.TryParse(capProp.ToString(), out capBytes);
                double capGb = capBytes / (1024.0 * 1024.0 * 1024.0);
                totalCapGb += capGb;

                uint cs = 0, spd = 0;
                if (m.TryGetProperty("ConfiguredClockSpeed", out var csProp) && csProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(csProp.ToString(), out cs);
                if (m.TryGetProperty("Speed", out var spdProp) && spdProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(spdProp.ToString(), out spd);
                if (cs > configuredSpeed) configuredSpeed = cs;
                uint curMax = Math.Max(cs, spd);
                if (curMax > maxSpeed) maxSpeed = curMax;

                uint smbiosType = 0;
                if (m.TryGetProperty("SMBIOSMemoryType", out var stProp) && stProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(stProp.ToString(), out smbiosType);
                string ddr = SmbiosToDdr(smbiosType);
                if (!string.IsNullOrEmpty(ddr)) ddrTypes.Add(ddr);

                string mfr = m.TryGetProperty("Manufacturer", out var mfrProp) && mfrProp.ValueKind != JsonValueKind.Null
                    ? mfrProp.GetString()?.Trim() ?? "" : "";
                if (!string.IsNullOrEmpty(mfr)) manufacturers.Add(mfr);

                string loc = "";
                if (m.TryGetProperty("DeviceLocator", out var dlProp) && dlProp.ValueKind != JsonValueKind.Null)
                    loc = dlProp.GetString()?.Trim() ?? "";
                if (!string.IsNullOrEmpty(loc)) locators.Add(loc);

                string pn = "";
                if (m.TryGetProperty("PartNumber", out var pnProp) && pnProp.ValueKind != JsonValueKind.Null)
                    pn = pnProp.GetString()?.Trim() ?? "N/A";
                string sn = "";
                if (m.TryGetProperty("SerialNumber", out var snProp) && snProp.ValueKind != JsonValueKind.Null)
                    sn = snProp.GetString()?.Trim() ?? "N/A";
                uint volt = 0;
                if (m.TryGetProperty("ConfiguredVoltage", out var vProp) && vProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(vProp.ToString(), out volt);
                uint dw = 64, tw = 64;
                if (m.TryGetProperty("DataWidth", out var dwProp) && dwProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(dwProp.ToString(), out dw);
                if (m.TryGetProperty("TotalWidth", out var twProp) && twProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(twProp.ToString(), out tw);
                ushort ff = 0;
                if (m.TryGetProperty("FormFactor", out var ffProp) && ffProp.ValueKind != JsonValueKind.Null)
                    ushort.TryParse(ffProp.ToString(), out ff);

                _modules.Add(new MemModuleInfo
                {
                    Slot = slotIdx, CapacityGb = capGb, Manufacturer = mfr,
                    PartNumber = pn, SerialNumber = sn,
                    Speed = cs > 0 ? cs : spd, MaxSpeed = spd > cs ? spd : cs,
                    DeviceLocator = loc, VoltageMv = volt, DataWidth = dw, TotalWidth = tw,
                    FormFactor = ff, SmbiosType = smbiosType, DdrType = ddr
                });
            }

            _channelCount = DetectChannelMode(locators);
            _memTotalGb = totalCapGb;
            _configuredSpeedMhz = configuredSpeed;
            _maxSpeedMhz = maxSpeed;
            _ddrType = ddrTypes.Count > 0 ? string.Join(" / ", ddrTypes) : "DDR?";
            if (_modules.Count > 0) _partNumber = _modules[0].PartNumber;

            // Fallback total from OS
            if (totalCapGb < 0.1)
            {
                var osPsi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -Command \"[math]::Round((Get-CimInstance Win32_OperatingSystem).TotalVisibleMemorySize/1MB,1)\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
                };
                using var osp = Process.Start(osPsi);
                osp!.WaitForExit(5000);
                if (double.TryParse(osp.StandardOutput.ReadToEnd().Trim(), out double osGb) && osGb > 0)
                {
                    totalCapGb = osGb;
                    _memTotalGb = osGb;
                }
            }

            AddInfoCard(BasicInfoCards, "总容量", $"{totalCapGb:F1} GB");
            AddInfoCard(BasicInfoCards, "插槽数", $"{slotIdx} 条");
            AddInfoCard(BasicInfoCards, "类型", _ddrType);
            AddInfoCard(BasicInfoCards, "当前频率", configuredSpeed > 0 ? $"{configuredSpeed} MHz" : "?");
            AddInfoCard(BasicInfoCards, "通道模式", _channelCount > 1 ? $"{_channelCount} 通道" : "单通道");
            AddInfoCard(BasicInfoCards, "电压", _modules.Count > 0 && _modules[0].VoltageMv > 0
                ? $"{_modules[0].VoltageMv / 1000.0:F3} V" : "?");
            AddInfoCard(BasicInfoCards, "制造商", manufacturers.Count > 0
                ? string.Join(", ", manufacturers) : "?");
            AddInfoCard(BasicInfoCards, "插槽位置", string.Join(", ", locators));
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ====================================================================
    // L2: SPD INFO  (WMI + extra PowerShell)
    // ====================================================================
    private void LoadSpdInfo()
    {
        var items = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT * FROM Win32_PhysicalMemory");

            foreach (ManagementObject mem in searcher.Get().Cast<ManagementObject>())
            {
                string mfr = mem["Manufacturer"]?.ToString()?.Trim() ?? "?";
                string pn = mem["PartNumber"]?.ToString()?.Trim() ?? "N/A";
                string sn = mem["SerialNumber"]?.ToString()?.Trim() ?? "N/A";
                ulong cap = Convert.ToUInt64(mem["Capacity"] ?? 0UL);
                uint speed = Convert.ToUInt32(mem["ConfiguredClockSpeed"] ?? 0);
                uint maxSpeed = Convert.ToUInt32(mem["Speed"] ?? 0);
                uint smbiosType = Convert.ToUInt32(mem["SMBIOSMemoryType"] ?? 0);
                ushort ff = Convert.ToUInt16(mem["FormFactor"] ?? 0);
                uint voltageMv = Convert.ToUInt32(mem["ConfiguredVoltage"] ?? 0);
                uint dataW = Convert.ToUInt32(mem["DataWidth"] ?? 64);
                uint totalW = Convert.ToUInt32(mem["TotalWidth"] ?? 64);
                string loc = mem["DeviceLocator"]?.ToString()?.Trim() ?? "?";

                items.Add($"══════ {loc} ══════");
                items.Add($"  制造商 (Manufacturer):    {mfr}");
                items.Add($"  零件号 (PartNumber):      {pn}");
                items.Add($"  序列号 (SerialNumber):    {sn}");
                items.Add($"  容量 (Capacity):          {cap / 1073741824.0:F1} GB");
                items.Add($"  SPD 版本 (SMBIOS):       {SmbiosToDdr(smbiosType)} (Type={smbiosType})");

                string ffStr = ff switch { 8 => "DIMM", 12 => "SODIMM", _ => $"Unknown ({ff})" };
                items.Add($"  模块类型 (FormFactor):    {ffStr}");

                // Rank detection
                string rank = (totalW > dataW && dataW == 64) ? "双 Rank (ECC)" :
                              (totalW > dataW) ? "多 Rank (含 ECC 位)" :
                              "单 Rank";
                items.Add($"  颗粒组织 (Rank):          {rank} (DataWidth={dataW}, TotalWidth={totalW})");
                items.Add($"  颗粒位宽:                {dataW} bit");

                if (voltageMv > 0)
                    items.Add($"  标称电压:                 {voltageMv / 1000.0:F3} V");

                // JEDEC table
                items.Add($"  JEDEC 频率配置:");
                if (speed > 0)
                    items.Add($"    当前运行频率:           {speed} MHz");
                if (maxSpeed > speed)
                    items.Add($"    SPD 最高配置:           {maxSpeed} MHz (XMP/DOCP 支持)");
                if (speed > 0)
                {
                    double bw = speed * 8.0 * (_channelCount > 0 ? _channelCount : 1) / 1000.0;
                    items.Add($"    当前带宽:               {bw:F1} GB/s (理论)");
                }

                // Timings from WMI
                uint cas = Convert.ToUInt32(mem["CASLatency"] ?? 0);
                if (cas > 0)
                {
                    _tCL = cas;
                    items.Add($"  主时序:                   CL={cas}");
                }
                items.Add("");
            }
        }
        catch (Exception wmiEx)
        {
            items.Clear();
            LoadSpdInfoViaPowerShell(wmiEx.Message, items);
            if (items.Count > 0)
            {
                SpdList.ItemsSource = items;
                return;
            }
            items.Add($"SPD 读取异常: {wmiEx.Message}");
        }

        if (items.Count == 0)
            items.Add("暂无 SPD 数据");

        SpdList.ItemsSource = items;
    }

    private void LoadSpdInfoViaPowerShell(string wmiError, List<string> items)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Get-CimInstance Win32_PhysicalMemory | Select-Object Manufacturer,PartNumber,SerialNumber,Capacity,ConfiguredClockSpeed,Speed,SMBIOSMemoryType,FormFactor,ConfiguredVoltage,DataWidth,TotalWidth,DeviceLocator | ConvertTo-Json\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p!.WaitForExit(8000);
            string json = p.StandardOutput.ReadToEnd().Trim();
            if (string.IsNullOrEmpty(json) || json == "[]") return;

            using var doc = JsonDocument.Parse(json);
            var modules = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : new List<JsonElement> { doc.RootElement };
            if (modules.Count == 0) return;

            foreach (var m in modules)
            {
                string mfr = m.TryGetProperty("Manufacturer", out var mfrProp) && mfrProp.ValueKind != JsonValueKind.Null
                    ? mfrProp.GetString()?.Trim() ?? "" : "";
                string pn = m.TryGetProperty("PartNumber", out var pnProp) && pnProp.ValueKind != JsonValueKind.Null
                    ? pnProp.GetString()?.Trim() ?? "" : "";
                string sn = m.TryGetProperty("SerialNumber", out var snProp) && snProp.ValueKind != JsonValueKind.Null
                    ? snProp.GetString()?.Trim() ?? "" : "";
                string loc = m.TryGetProperty("DeviceLocator", out var locProp) && locProp.ValueKind != JsonValueKind.Null
                    ? locProp.GetString()?.Trim() ?? "" : "";

                ulong cap = 0;
                if (m.TryGetProperty("Capacity", out var capProp) && capProp.ValueKind != JsonValueKind.Null)
                    ulong.TryParse(capProp.ToString(), out cap);

                uint speed = 0, maxSpeed = 0;
                if (m.TryGetProperty("ConfiguredClockSpeed", out var csProp) && csProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(csProp.ToString(), out speed);
                if (m.TryGetProperty("Speed", out var spdProp) && spdProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(spdProp.ToString(), out maxSpeed);

                uint smbiosType = 0;
                if (m.TryGetProperty("SMBIOSMemoryType", out var stProp) && stProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(stProp.ToString(), out smbiosType);

                ushort ff = 0;
                if (m.TryGetProperty("FormFactor", out var ffProp) && ffProp.ValueKind != JsonValueKind.Null)
                    ushort.TryParse(ffProp.ToString(), out ff);

                uint voltageMv = 0;
                if (m.TryGetProperty("ConfiguredVoltage", out var vProp) && vProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(vProp.ToString(), out voltageMv);

                uint dataW = 64, totalW = 64;
                if (m.TryGetProperty("DataWidth", out var dwProp) && dwProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(dwProp.ToString(), out dataW);
                if (m.TryGetProperty("TotalWidth", out var twProp) && twProp.ValueKind != JsonValueKind.Null)
                    uint.TryParse(twProp.ToString(), out totalW);

                string mfrDisplay = string.IsNullOrEmpty(mfr) ? "?" : mfr;
                string pnDisplay = string.IsNullOrEmpty(pn) ? "N/A" : pn;
                string snDisplay = string.IsNullOrEmpty(sn) ? "N/A" : sn;
                string locDisplay = string.IsNullOrEmpty(loc) ? "?" : loc;

                items.Add($"══════ {locDisplay} ══════");
                items.Add($"  制造商 (Manufacturer):    {mfrDisplay}");
                items.Add($"  零件号 (PartNumber):      {pnDisplay}");
                items.Add($"  序列号 (SerialNumber):    {snDisplay}");
                items.Add($"  容量 (Capacity):          {cap / 1073741824.0:F1} GB");
                items.Add($"  SPD 版本 (SMBIOS):       {SmbiosToDdr(smbiosType)} (Type={smbiosType})");

                string ffStr = ff switch { 8 => "DIMM", 12 => "SODIMM", _ => $"Unknown ({ff})" };
                items.Add($"  模块类型 (FormFactor):    {ffStr}");

                string rank = (totalW > dataW && dataW == 64) ? "双 Rank (ECC)" :
                              (totalW > dataW) ? "多 Rank (含 ECC 位)" :
                              "单 Rank";
                items.Add($"  颗粒组织 (Rank):          {rank} (DataWidth={dataW}, TotalWidth={totalW})");
                items.Add($"  颗粒位宽:                {dataW} bit");

                if (voltageMv > 0)
                    items.Add($"  标称电压:                 {voltageMv / 1000.0:F3} V");

                items.Add($"  JEDEC 频率配置:");
                if (speed > 0)
                    items.Add($"    当前运行频率:           {speed} MHz");
                if (maxSpeed > speed)
                    items.Add($"    SPD 最高配置:           {maxSpeed} MHz (XMP/DOCP 支持)");
                if (speed > 0)
                {
                    double bw = speed * 8.0 * (_channelCount > 0 ? _channelCount : 1) / 1000.0;
                    items.Add($"    当前带宽:               {bw:F1} GB/s (理论)");
                }
                items.Add("");
            }
        }
        catch
        {
            // Both WMI and CIM failed — items remains empty
        }
    }

    // ====================================================================
    // L3: REAL-TIME SENSORS  (LibreHardwareMonitor + PerformanceCounters)
    // ====================================================================
    private void OnSensorsUpdated(List<SensorReading> readings)
    {
        Dispatcher.Invoke(() =>
        {
            TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");

            // Broaden: match Memory/RAM/DIMM/SDRAM hardware types
            var mem = readings.Where(r =>
                r.HardwareType.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
                r.HardwareType.Contains("RAM", StringComparison.OrdinalIgnoreCase) ||
                r.HardwareType.Contains("DIMM", StringComparison.OrdinalIgnoreCase) ||
                r.HardwareType.Contains("SDRAM", StringComparison.OrdinalIgnoreCase)).ToList();

            // If no memory-specific hardware found, fall back to searching ALL readings
            // (some chipsets expose memory sensors under the CPU/Motherboard hardware type)
            if (mem.Count == 0) mem = readings;

            // Clock — try multiple names
            var clock = mem.FirstOrDefault(r =>
                r.SensorType.Contains("Clock", StringComparison.OrdinalIgnoreCase) &&
                (r.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("DRAM", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("RAM", StringComparison.OrdinalIgnoreCase)));
            if (clock == null)
                clock = mem.FirstOrDefault(r =>
                    r.Name.Contains("Mem", StringComparison.OrdinalIgnoreCase) &&
                    (r.Name.Contains("Clock", StringComparison.OrdinalIgnoreCase) ||
                     r.Name.Contains("Freq", StringComparison.OrdinalIgnoreCase)));
            if (clock?.Value != null) _curClockMhz = clock.Value.Value;
            // Fallback: use configured speed from basic info when sensor is unavailable
            // (LibreHardwareMonitor lacks kernel SMBus driver; most consumer boards don't expose DRAM clock sensors)
            if (_curClockMhz <= 0 && _configuredSpeedMhz > 0)
            {
                _curClockMhz = _configuredSpeedMhz;
                TxtCurFreq.Text = $"{_curClockMhz:F0} MHz (标称)";
            }
            else
            {
                TxtCurFreq.Text = _curClockMhz > 0 ? $"{_curClockMhz:F0} MHz" : "-- MHz";
            }

            // Voltage
            var volt = mem.FirstOrDefault(r =>
                r.SensorType.Contains("Voltage", StringComparison.OrdinalIgnoreCase) &&
                (r.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("DRAM", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("DIMM", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("RAM", StringComparison.OrdinalIgnoreCase)));
            if (volt == null)
                volt = mem.FirstOrDefault(r =>
                    r.SensorType.Contains("Voltage", StringComparison.OrdinalIgnoreCase) &&
                    r.Name.Contains("VDD", StringComparison.OrdinalIgnoreCase));
            if (volt?.Value != null) _curVoltage = volt.Value.Value;
            // Fallback: use configured voltage from SPD / WMI when sensor is unavailable
            if (_curVoltage <= 0 && _modules.Count > 0 && _modules[0].VoltageMv > 0)
            {
                _curVoltage = _modules[0].VoltageMv / 1000.0;
                TxtCurVoltage.Text = $"{_curVoltage:F3} V (标称)";
            }
            else
            {
                TxtCurVoltage.Text = _curVoltage > 0 ? $"{_curVoltage:F3} V" : "-- V";
            }

            // Usage — search all readings for memory usage
            var usedSensor = readings.FirstOrDefault(r =>
                r.SensorType == "Data" &&
                (r.Name.Contains("Used", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("Memory Used", StringComparison.OrdinalIgnoreCase)));
            var availSensor = readings.FirstOrDefault(r =>
                r.SensorType == "Data" &&
                (r.Name.Contains("Available", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("Free", StringComparison.OrdinalIgnoreCase)));

            double usedGb = 0;
            if (usedSensor?.Value != null)
            {
                usedGb = usedSensor.Value.Value;
                TxtMemUsage.Text = $"{usedGb:F1} / {_memTotalGb:F1} GB";
                _usedHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = usedGb });
                while (_usedHistory.Count > 300) _usedHistory.Dequeue();
            }
            else if (availSensor?.Value != null && _memTotalGb > 0)
            {
                usedGb = _memTotalGb - availSensor.Value.Value;
                TxtMemUsage.Text = $"{usedGb:F1} / {_memTotalGb:F1} GB";
                _usedHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = usedGb });
                while (_usedHistory.Count > 300) _usedHistory.Dequeue();
            }
            else
            {
                TxtMemUsage.Text = $"-- / {_memTotalGb:F1} GB";
            }

            // Performance counters
            try
            {
                var committedCtr = new PerformanceCounter("Memory", "Committed Bytes");
                double committedGb = committedCtr.NextValue() / (1024.0 * 1024.0 * 1024.0);
                TxtCommitted.Text = $"{committedGb:F1} GB";
            }
            catch { TxtCommitted.Text = "-- GB"; }

            try
            {
                var pagedCtr = new PerformanceCounter("Memory", "Pool Paged Bytes");
                TxtPagedPool.Text = $"{pagedCtr.NextValue() / (1024.0 * 1024.0):F0} MB";
            }
            catch { TxtPagedPool.Text = "-- MB"; }

            try
            {
                var nonPagedCtr = new PerformanceCounter("Memory", "Pool Nonpaged Bytes");
                TxtNonPagedPool.Text = $"{nonPagedCtr.NextValue() / (1024.0 * 1024.0):F0} MB";
            }
            catch { TxtNonPagedPool.Text = "-- MB"; }

            // PMIC / SPD Hub temperatures
            // DDR5: try DIMM-embedded PMIC/SPD Hub sensors first (needs kernel SMBus driver,
            //        which LibreHardwareMonitor lacks, so almost always fails)
            // DDR4/DDR3: PMIC/SPD Hub don't exist on-die; fall back to motherboard sensors
            //        (many boards expose DIMM/Memory/DRAM temperature under the motherboard hardware type)
            bool isDdr5 = _ddrType?.StartsWith("DDR5", StringComparison.OrdinalIgnoreCase) == true;

            var pmicSensor = readings.FirstOrDefault(r =>
                r.SensorType.Contains("Temperature", StringComparison.OrdinalIgnoreCase) &&
                r.Name.Contains("PMIC", StringComparison.OrdinalIgnoreCase));
            var spdSensor = readings.FirstOrDefault(r =>
                r.SensorType.Contains("Temperature", StringComparison.OrdinalIgnoreCase) &&
                (r.Name.Contains("SPD Hub", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("SPD", StringComparison.OrdinalIgnoreCase)));

            // For DDR4/DDR3: search motherboard sensors for DIMM / memory temperature
            SensorReading mbDimmSensor = null;
            if (!isDdr5)
            {
                var mbReadings = readings.Where(r =>
                    r.HardwareType.Contains("Motherboard", StringComparison.OrdinalIgnoreCase) ||
                    r.HardwareType.Contains("SuperIO", StringComparison.OrdinalIgnoreCase) ||
                    r.HardwareType.Contains("LPC", StringComparison.OrdinalIgnoreCase) ||
                    r.HardwareType.Contains("Nuvoton", StringComparison.OrdinalIgnoreCase) ||
                    r.HardwareType.Contains("ITE", StringComparison.OrdinalIgnoreCase)).ToList();
                if (mbReadings.Count == 0) mbReadings = readings; // fallback to all

                mbDimmSensor = mbReadings.FirstOrDefault(r =>
                    r.SensorType.Contains("Temperature", StringComparison.OrdinalIgnoreCase) &&
                    (r.Name.Contains("DIMM", StringComparison.OrdinalIgnoreCase) ||
                     r.Name.Contains("DRAM", StringComparison.OrdinalIgnoreCase) ||
                     r.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase)));
            }

            if (pmicSensor?.Value != null) _pmicTemp = pmicSensor.Value.Value;
            if (spdSensor?.Value != null) _spdHubTemp = spdSensor.Value.Value;

            // PMIC: DDR5 on-die sensor, DDR4 use motherboard DIMM temperature
            if (!double.IsNaN(_pmicTemp))
                TxtPmicTemp.Text = $"{_pmicTemp:F1} °C";
            else if (!isDdr5 && mbDimmSensor?.Value != null)
                TxtPmicTemp.Text = $"{mbDimmSensor.Value.Value:F1} °C (主板)";
            else
                TxtPmicTemp.Text = isDdr5 ? "无驱动访问" : "传感器不可用";

            // SPD Hub: DDR5 on-die sensor, DDR4 share same motherboard sensor
            if (!double.IsNaN(_spdHubTemp))
                TxtSpdHubTemp.Text = $"{_spdHubTemp:F1} °C";
            else if (!isDdr5 && mbDimmSensor?.Value != null)
                TxtSpdHubTemp.Text = $"{mbDimmSensor.Value.Value:F1} °C (主板)";
            else
                TxtSpdHubTemp.Text = isDdr5 ? "无驱动访问" : "传感器不可用";

            // Timings from sensors — broaden to all readings
            var timings = readings.Where(r => r.SensorType == "Control" || r.SensorType == "Factor" ||
                r.Name.Contains("CAS", StringComparison.OrdinalIgnoreCase) ||
                r.Name.Contains("CL", StringComparison.OrdinalIgnoreCase) ||
                r.Name.Contains("tR", StringComparison.OrdinalIgnoreCase) ||
                r.Name.Contains("CR", StringComparison.OrdinalIgnoreCase) ||
                r.Name.Contains("CMD", StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var t in timings)
            {
                if (t.Value == null) continue;
                string n = t.Name.ToUpperInvariant();
                uint v = (uint)Math.Round(t.Value.Value);
                if (n.Contains("CAS") || n.Contains("TCL")) _tCL = v;
                else if (n.Contains("TRCD")) _tRCD = v;
                else if (n.Contains("TRP") && !n.Contains("TRP_")) _tRP = v;
                else if (n.Contains("TRAS")) _tRAS = v;
                else if (n.Contains("TRFC")) _tRFC = v;
                else if (n.Contains("TWR") && !n.Contains("TWRRD") && !n.Contains("TWRWR")) _tWR = v;
                else if (n.Contains("TWTR")) _tWTR = v;
                else if (n.Contains("TRRD")) _tRRD = v;
                else if (n.Contains("TRTP")) _tRTP = v;
                else if (n.Contains("TFAW")) _tFAW = v;
                else if (n.Contains("TCWL")) _tCWL = v;
                else if (n.Contains("TRDRD")) _tRDRD = v;
                else if (n.Contains("TWRWR")) _tWRWR = v;
                else if (n.Contains("TRDWR")) _tRDWR = v;
                else if (n.Contains("TWRRD")) _tWRRD = v;
                else if (n.Contains("CR") || n.Contains("CMD")) _commandRate = v;
            }

            RefreshTimingCards();
        });
    }

    private void RefreshTimingCards()
    {
        TimingCards.Children.Clear();

        // Attempt JEDEC inference when no sensor data available
        bool isInferred = false;
        if (_tCL == 0 && _tRCD == 0 && _tRP == 0 && _tRAS == 0 && _commandRate == 0)
        {
            InferJEDECTimings();
            if (_tCL > 0) isInferred = true;
        }

        var cardStyle = (Style)Application.Current.TryFindResource("CardBorder");
        int cardCount = 0;

        void AddTiming(string name, uint val, uint defaultVal, string comment)
        {
            string color = (val > 0 && defaultVal > 0)
                ? (val <= defaultVal ? "#A6E3A1" : "#F9E2AF")
                : "#CDD6F4";
            string displayVal = val > 0 ? val.ToString() : "?";
            string displayDefault = defaultVal > 0 ? defaultVal.ToString() : "?";

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = $"{name}: {displayVal} (标称 {displayDefault})",
                Foreground = new SolidColorBrush(ColorFromHex(color)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            });
            stack.Children.Add(new TextBlock
            {
                Text = comment,
                Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 280
            });

            var border = new Border
            {
                Width = 300,
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 6, 6),
                Child = stack
            };
            if (cardStyle != null)
                border.Style = cardStyle;
            else
            {
                border.Background = new SolidColorBrush(Color.FromRgb(0x31, 0x32, 0x44));
                border.CornerRadius = new CornerRadius(6);
            }
            TimingCards.Children.Add(border);
            cardCount++;
        }

        AddTiming("tCL (CAS Latency)", _tCL, _tCL, "CAS 延迟，列地址选通延迟。数字越小性能越好，每减少 1 约提升 3-5% 延迟敏感性能。");
        AddTiming("tRCD (RAS to CAS)", _tRCD, _tRCD, "行到列延迟。行激活后到可读写列的时间，影响内存访问第一步。");
        AddTiming("tRP (Row Precharge)", _tRP, _tRP, "行预充电时间。关闭当前行到开启新行的时间间隔。");
        AddTiming("tRAS (Row Active)", _tRAS, _tRAS, "行激活时间。一行保持激活状态的最短时间，通常 tRAS >= tCL + tRCD + 2。");
        AddTiming("tRFC (Refresh Cycle)", _tRFC, _tRFC, "刷新周期时间。每 64ms 内所有行必须刷新一次，tRFC 越小刷新效率越高。");
        AddTiming("tWR (Write Recovery)", _tWR, _tWR, "写恢复时间。写入完成后到可预充电的等待时间。");
        AddTiming("tWTR (Write to Read)", _tWTR, _tWTR, "写到读延迟。写入完成后到可读出的最小间隔。");
        AddTiming("tRRD (Row to Row)", _tRRD, _tRRD, "行到行激活延迟。连续激活两行之间的间隔，影响多 Bank 并发。");
        AddTiming("tRTP (Read to Precharge)", _tRTP, _tRTP, "读到预充电延迟。读取完成后到可关闭行的间隔。");
        AddTiming("tFAW (Four Activate Win)", _tFAW, _tFAW, "四激活窗口。限制短时间内最大行激活次数，影响高并发场景。");
        AddTiming("CR (Command Rate)", _commandRate, _commandRate,
            _commandRate == 1 ? "1T: 命令速率 1 周期，性能最佳。大多数现代内存默认 2T，1T 需稳定性测试。" :
            _commandRate == 2 ? "2T: 命令速率 2 周期，稳定性好。DDR5 常见默认值。" : "命令速率，1T 性能更佳但稳定性要求高。");

        // If all timings are still 0 even after inference, show empty state
        if (_tCL == 0 && _tRCD == 0 && _tRP == 0 && _tRAS == 0 && _commandRate == 0)
        {
            TimingCards.Children.Clear();
            TimingCards.Children.Add(new TextBlock
            {
                Text = "未获取到实时时序数据，且无法从 JEDEC 标称值推断（DDR 类型或频率未知）。\n请使用 CPU-Z / HWInfo64 等工具查看完整 SPD 时序。",
                Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
        }
        else if (isInferred)
        {
            // Prepend a note that timings are JEDEC nominal, not live sensor
            TimingCards.Children.Insert(0, new TextBlock
            {
                Text = "注：时序数据来自 JEDEC 标称值推断，非硬件传感器实时读取。",
                Foreground = new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF)),
                FontSize = 11,
                Margin = new Thickness(0, 0, 0, 8),
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    // ====================================================================
    // L5: PERFORMANCE BENCHMARK  (unsafe pointer-based)
    // ====================================================================
    private void BtnRunBenchmark_Click(object sender, RoutedEventArgs e)
    {
        if (_benchmarkRunning) return;
        _benchmarkRunning = true;
        BtnRunBenchmark.IsEnabled = false;
        TxtBenchStatus.Text = "测试运行中...";

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var result = RunMemoryBenchmark();

                Dispatcher.Invoke(() =>
                {
                    TxtReadSpeed.Text = $"{result.ReadGBs:F1} GB/s";
                    TxtWriteSpeed.Text = $"{result.WriteGBs:F1} GB/s";
                    TxtCopySpeed.Text = $"{result.CopyGBs:F1} GB/s";
                    TxtLatency.Text = $"{result.LatencyNs:F1} ns";

                    double theoretical = _configuredSpeedMhz * 8.0 * (_channelCount > 1 ? _channelCount : 1) * 2.0 / 1000.0;
                    TxtTheoreticalBW.Text = $"~{theoretical:F1} GB/s (实测 {result.ReadGBs / theoretical * 100.0:F0}%)";

                    TxtBenchStatus.Text = $"测试完成 | 数组大小: {result.ArraySizeMB} MB | 迭代: {result.Iterations} | 耗时: {result.DurationMs} ms";
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    TxtBenchStatus.Text = $"测试失败: {ex.Message}";
                    TxtReadSpeed.Text = TxtWriteSpeed.Text = TxtCopySpeed.Text = TxtLatency.Text = "--";
                    TxtTheoreticalBW.Text = "--";
                });
            }
            finally
            {
                Dispatcher.Invoke(() =>
                {
                    _benchmarkRunning = false;
                    BtnRunBenchmark.IsEnabled = true;
                });
            }
        });
    }

    private unsafe BenchmarkResult RunMemoryBenchmark()
    {
        int sizeMB = Math.Min(512, (int)(_memTotalGb * 128)); // Cap at 512MB
        if (sizeMB < 64) sizeMB = 64;
        long size = (long)sizeMB * 1024 * 1024;
        int iterations = 5;

        var sw = Stopwatch.StartNew();
        double readSum = 0, writeSum = 0, copySum = 0;

        for (int iter = 0; iter < iterations; iter++)
        {
            byte* buf = (byte*)NativeMemory.Alloc((nuint)size);
            try
            {
                // Read test
                sw.Restart();
                long sum = 0;
                for (long i = 0; i < size; i += 64)
                    sum += buf[i];
                sw.Stop();
                readSum += size / (sw.Elapsed.TotalSeconds * 1e9);

                // Write test
                sw.Restart();
                for (long i = 0; i < size; i += 64)
                    buf[i] = 0xAA;
                sw.Stop();
                writeSum += size / (sw.Elapsed.TotalSeconds * 1e9);

                // Copy test (simulate: read half, write to other half)
                long half = size / 2;
                byte* src = buf;
                byte* dst = buf + half;
                sw.Restart();
                for (long i = 0; i < half; i += 64)
                    dst[i] = src[i];
                sw.Stop();
                copySum += half / (sw.Elapsed.TotalSeconds * 1e9);

                // Prevent dead code elimination
                if (sum < 0) Console.WriteLine(sum);
            }
            finally
            {
                NativeMemory.Free(buf);
            }
        }

        // Latency test (pointer chasing)
        double latencyNs = MeasureLatency();

        sw.Stop();
        return new BenchmarkResult
        {
            ReadGBs = readSum / iterations,
            WriteGBs = writeSum / iterations,
            CopyGBs = copySum / iterations,
            LatencyNs = latencyNs,
            ArraySizeMB = sizeMB,
            Iterations = iterations,
            DurationMs = (long)sw.Elapsed.TotalMilliseconds
        };
    }

    private unsafe double MeasureLatency()
    {
        // Pointer chasing: allocate array, randomize pointer chain, chase
        int count = 16 * 1024 * 1024; // 16M entries
        long stride = 64;
        long size = count * stride;

        byte* buf = (byte*)NativeMemory.Alloc((nuint)size);
        try
        {
            // Build pointer chain (each 64B block points to next in random order)
            var indices = new int[count];
            for (int i = 0; i < count; i++) indices[i] = i;
            var rng = new Random(42);
            for (int i = count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (indices[i], indices[j]) = (indices[j], indices[i]);
            }

            // Store next index at start of each block
            for (int i = 0; i < count - 1; i++)
                *(long*)(buf + indices[i] * stride) = indices[i + 1] * stride;
            *(long*)(buf + indices[count - 1] * stride) = 0;

            // Chase
            long ptr = 0;
            int chaseCount = Math.Min(count, 5000000);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < chaseCount; i++)
                ptr = *(long*)(buf + ptr);
            sw.Stop();

            return sw.Elapsed.TotalNanoseconds / chaseCount;
        }
        finally
        {
            NativeMemory.Free(buf);
        }
    }

    // ====================================================================
    // L6: STABILITY & ERROR DETECTION  (EventLog + Minidump)
    // ====================================================================
    private void BtnScanErrors_Click(object sender, RoutedEventArgs e)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var whea = ScanWheaErrors();
            var sysLog = ScanSystemLogErrors();
            var dump = ScanMinidumps();
            var appCrash = ScanAppCrashes();

            Dispatcher.Invoke(() =>
            {
                TxtWheaErrors.Text = whea;
                TxtSysLogErrors.Text = sysLog;
                TxtBlueScreenInfo.Text = dump;
                TxtAppCrashes.Text = appCrash;
            });
        });
    }

    private string ScanWheaErrors()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Microsoft-Windows-WHEA-Logger'} -MaxEvents 50 -ErrorAction SilentlyContinue | Select-Object -First 20 TimeCreated, Id, Message | Format-Table -AutoSize | Out-String -Width 200\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p!.WaitForExit(8000);
            string output = p.StandardOutput.ReadToEnd();
            return string.IsNullOrWhiteSpace(output) ? "无 WHEA 内存错误记录" : output;
        }
        catch { return "无法读取 WHEA 日志 (需管理员权限)"; }
    }

    private string ScanSystemLogErrors()
    {
        try
        {
            using var log = new System.Diagnostics.EventLog("System");
            var entries = log.Entries.Cast<EventLogEntry>()
                .Where(e => e.EntryType == EventLogEntryType.Error &&
                    (e.Source.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
                     e.Source.Contains("Disk", StringComparison.OrdinalIgnoreCase) ||
                     e.Source.Contains("NTFS", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(e => e.TimeGenerated)
                .Take(10).ToList();

            if (entries.Count == 0) return "无内存相关系统错误";

            return string.Join("\n", entries.Select(e =>
                $"[{e.TimeGenerated:yyyy-MM-dd HH:mm}] {e.Source}: {e.Message.Substring(0, Math.Min(120, e.Message.Length))}"));
        }
        catch { return "暂无数据"; }
    }

    private string ScanMinidumps()
    {
        try
        {
            string dumpPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump");
            if (!System.IO.Directory.Exists(dumpPath)) return "C:\\Windows\\Minidump 目录不存在，暂无蓝屏记录";

            var files = System.IO.Directory.GetFiles(dumpPath, "*.dmp")
                .Select(f => new System.IO.FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime)
                .Take(10).ToList();

            if (files.Count == 0) return "无蓝屏 Dump 文件";

            return string.Join("\n", files.Select(f =>
                $"[{f.LastWriteTime:yyyy-MM-dd HH:mm}] {f.Name} ({f.Length / 1024 / 1024} MB)"));
        }
        catch (Exception ex) { return $"读取失败: {ex.Message}"; }
    }

    private string ScanAppCrashes()
    {
        try
        {
            using var log = new System.Diagnostics.EventLog("Application");
            var entries = log.Entries.Cast<EventLogEntry>()
                .Where(e => e.EntryType == EventLogEntryType.Error &&
                    (e.Source == "Application Error" || e.Source == ".NET Runtime"))
                .OrderByDescending(e => e.TimeGenerated)
                .Take(8).ToList();

            if (entries.Count == 0) return "无应用崩溃记录";

            return string.Join("\n", entries.Select(e =>
                $"[{e.TimeGenerated:yyyy-MM-dd HH:mm}] {e.Source}: {e.Message.Substring(0, Math.Min(100, e.Message.Length))}"));
        }
        catch { return "暂无数据"; }
    }

    // ====================================================================
    // L7: OC POTENTIAL EVALUATION
    // ====================================================================
    private void LoadOcPotential()
    {
        bool xmpAvailable = _maxSpeedMhz > _configuredSpeedMhz && _configuredSpeedMhz > 0;
        bool xmpEnabled = _configuredSpeedMhz >= _maxSpeedMhz;

        string xmpStatus;
        if (!xmpAvailable && _configuredSpeedMhz > 0)
            xmpStatus = $"XMP 已启用 ({_configuredSpeedMhz} MHz)";
        else if (xmpAvailable && !xmpEnabled)
            xmpStatus = $"XMP 未启用 — SPD 最高 {_maxSpeedMhz} MHz, 当前仅 {_configuredSpeedMhz} MHz\n建议在 BIOS 中开启 XMP/DOCP 以获得完整性能";
        else if (_configuredSpeedMhz > 0)
            xmpStatus = $"XMP 已启用 ({_configuredSpeedMhz} MHz = SPD 最高)";
        else
            xmpStatus = "无法检测";

        TxtXmpStatus.Text = xmpStatus;

        // Die type detection
        var dieInfo = DetectDieType(_partNumber);
        TxtDieType.Text = dieInfo.Description;

        // OC score
        string scoreInfo;
        if (dieInfo.Score >= 90)
            scoreInfo = $"高分 ({dieInfo.Score}/100)\n{dieInfo.DieName} 是顶级超频颗粒，可大幅提升频率并收紧时序。";
        else if (dieInfo.Score >= 80)
            scoreInfo = $"良好 ({dieInfo.Score}/100)\n{dieInfo.DieName} 有不俗的超频潜力，建议在 XMP 基础上小幅调整。";
        else if (dieInfo.Score >= 60)
            scoreInfo = $"一般 ({dieInfo.Score}/100)\n{dieInfo.DieName} 超频空间有限，推荐仅开启 XMP 使用。";
        else
            scoreInfo = $"保守 ({dieInfo.Score}/100)\n{dieInfo.DieName}，不建议大幅超频，稳定使用为佳。";

        TxtOcScore.Text = scoreInfo;

        // Recommendation
        string rec;
        if (dieInfo.Score >= 90)
            rec = $"推荐: {_ddrType} {_maxSpeedMhz + 400}-{_maxSpeedMhz + 800} MHz @ CL{_tCL - 2}-{_tCL}" +
                  (dieInfo.Score >= 95 ? "  (可尝试极限超频)" : "");
        else if (dieInfo.Score >= 80)
            rec = $"推荐: XMP {_maxSpeedMhz} MHz 运行，可尝试收紧 tCL/tRCD 各 1-2 个周期";
        else
            rec = $"推荐: 保持 XMP {_configuredSpeedMhz} MHz 稳定运行";
        TxtOcRecommend.Text = rec;
    }

    // ====================================================================
    // L8: DIAGNOSTIC BUTTONS
    // ====================================================================
    private void BtnAnalyzeDump_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("分析蓝屏日志:");
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string result = ScanMinidumps();
            if (result.Contains("不存在"))
                result += "\n\n未发现蓝屏记录，系统稳定性良好。";
            else
                result += "\n\n提示: 使用 WinDbg 打开 .dmp 文件可分析具体崩溃原因。";
            Dispatcher.Invoke(() => AppendDiagnostic(result));
        });
    }

    private void BtnCheckDualChannel_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("检测双通道状态:");
        string result;
        if (_channelCount >= 4)
            result = $"检测到 {_channelCount} 通道模式 — 已启用四通道。\n插槽: {string.Join(", ", _modules.Select(m => m.DeviceLocator))}";
        else if (_channelCount == 2)
            result = $"检测到 2 通道模式 — 双通道已启用。\n插槽: {string.Join(", ", _modules.Select(m => m.DeviceLocator))}";
        else if (_channelCount == 1 && _modules.Count >= 2)
            result = $"仅检测到单通道，但你有 {_modules.Count} 条内存。\n请检查内存是否插在正确的插槽 (通常间隔插，如 A2+B2)。\n插槽: {string.Join(", ", _modules.Select(m => m.DeviceLocator))}";
        else
            result = $"检测到单通道 ({_modules.Count} 条内存)。\n插槽: {string.Join(", ", _modules.Select(m => m.DeviceLocator))}";
        AppendDiagnostic(result);
    }

    private void BtnXmpStability_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("XMP 稳定性检测:");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"XMP 目标频率: {_maxSpeedMhz} MHz");
        sb.AppendLine($"当前运行频率: {_configuredSpeedMhz} MHz");
        sb.AppendLine($"当前电压: {(_curVoltage > 0 ? $"{_curVoltage:F3} V" : "未知")}");
        sb.AppendLine();

        if (_configuredSpeedMhz >= _maxSpeedMhz)
            sb.AppendLine("XMP 已启用，运行在标称频率。");
        else if (_maxSpeedMhz > _configuredSpeedMhz)
            sb.AppendLine("警告: XMP 未启用或降频运行，可能原因: BIOS 未开启 XMP、内存不稳定自动降频。");

        // Voltage check
        double expectedVoltage = _ddrType.Contains("DDR5") ? 1.1 :
                                 _ddrType.Contains("DDR4") ? 1.2 :
                                 _ddrType.Contains("DDR3") ? 1.5 : 0;
        if (expectedVoltage > 0 && _curVoltage > 0)
        {
            if (_curVoltage < expectedVoltage * 0.9)
                sb.AppendLine($"当前电压 ({_curVoltage:F3}V) 低于 {_ddrType} 标准电压 ({expectedVoltage}V)，可能影响稳定性。");
            else if (_curVoltage > expectedVoltage * 1.15)
                sb.AppendLine($"当前电压 ({_curVoltage:F3}V) 高于标准，可能在超频运行。");
            else
                sb.AppendLine($"电压 ({_curVoltage:F3}V) 正常，在 {_ddrType} 标准范围内。");
        }

        AppendDiagnostic(sb.ToString());
    }

    private void BtnSecondHandCheck_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("二手内存验证:");
        var sb = new System.Text.StringBuilder();
        foreach (var m in _modules)
        {
            sb.AppendLine($"--- 插槽 {m.Slot}: {m.DeviceLocator} ---");
            sb.AppendLine($"  制造商: {m.Manufacturer}");
            sb.AppendLine($"  零件号: {m.PartNumber}");
            sb.AppendLine($"  序列号: {m.SerialNumber}");
            sb.AppendLine($"  SPD 标称: {m.MaxSpeed} MHz | 当前: {m.Speed} MHz");
            sb.AppendLine($"  电压: {(m.VoltageMv > 0 ? $"{m.VoltageMv / 1000.0:F3}V" : "?")}");

            string warning = "";
            if (m.Speed < m.MaxSpeed && m.MaxSpeed > 0)
                warning += "频率未达标 ";
            if (m.Manufacturer == "Unknown" || m.PartNumber == "N/A")
                warning += "制造商/零件号缺失 (可能是杂牌或无 SPD 条) ";

            if (!string.IsNullOrEmpty(warning))
                sb.AppendLine($"  ⚠ 风险: {warning}");
            else
                sb.AppendLine("  ✓ 基本信息完整，SPD 频率匹配");
            sb.AppendLine();
        }

        if (_modules.Count > 1)
        {
            var groups = _modules.GroupBy(m => m.PartNumber).ToList();
            if (groups.Count > 1)
                sb.AppendLine("⚠ 检测到混合颗粒: 多条内存零件号不一致，可能存在兼容性问题。");
            else
                sb.AppendLine("✓ 多条内存零件号一致，套装或同批次可能性高。");
        }

        AppendDiagnostic(sb.ToString());
    }

    private void BtnMemErrorScan_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("内存错误扫描:");
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string whea = ScanWheaErrors();
            string sys = ScanSystemLogErrors();

            Dispatcher.Invoke(() =>
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("=== WHEA 错误 ===");
                sb.AppendLine(whea);
                sb.AppendLine();
                sb.AppendLine("=== 系统日志 ===");
                sb.AppendLine(sys);

                if (!whea.Contains("无") || !sys.Contains("无"))
                    sb.AppendLine("\n检测到内存相关错误！建议运行 Windows 内存诊断工具或 MemTest86 进行深度检测。");
                else
                    sb.AppendLine("\n未检测到内存相关错误，系统运行正常。");

                AppendDiagnostic(sb.ToString());
            });
        });
    }

    // ====================================================================
    // L9: PHYSICAL INFO
    // ====================================================================
    private void LoadPhysicalInfo()
    {
        PhysicalInfoCards.Children.Clear();

        foreach (var m in _modules)
        {
            string side = m.TotalWidth > m.DataWidth ? "双面 (Dual Rank)" : "单面 (Single Rank)";
            string dieType = DetectDieType(m.PartNumber).DieName;
            string package = "FBGA (Fine-pitch Ball Grid Array)";
            string tempRange = _ddrType.Contains("DDR5") ? "0-95°C (JEDEC Tcase max)" : "0-85°C (标准)";

            AddInfoCard(PhysicalInfoCards, "模组", $"{m.CapacityGb:F1} GB {m.DdrType}");
            AddInfoCard(PhysicalInfoCards, "颗粒排列", side);
            AddInfoCard(PhysicalInfoCards, "Die 识别", dieType);
            AddInfoCard(PhysicalInfoCards, "封装类型", package);
            AddInfoCard(PhysicalInfoCards, "工作温度范围", tempRange);
            AddInfoCard(PhysicalInfoCards, "模块类型", m.FormFactor == 8 ? "DIMM" : m.FormFactor == 12 ? "SODIMM" : $"Type {m.FormFactor}");
        }

        if (_modules.Count == 0)
            PhysicalInfoCards.Children.Add(new TextBlock
            {
                Text = "暂无物理信息",
                Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
                FontSize = 12
            });
    }

    // ====================================================================
    // HELPERS
    // ====================================================================
    private void RefreshAll()
    {
        LoadBasicInfo();
        LoadSpdInfo();
        LoadOcPotential();
        LoadPhysicalInfo();
        RefreshTimingCards();
        TxtWheaErrors.Text = "点击「扫描」检测";
        TxtSysLogErrors.Text = "点击「扫描」检测";
        TxtBlueScreenInfo.Text = "点击「扫描」检测";
        TxtAppCrashes.Text = "点击「扫描」检测";
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshAll();
        if (_hw != null) OnSensorsUpdated(_hw.GetAllReadings());
    }

    private static string SmbiosToDdr(uint type) => type switch
    {
        20 => "DDR",
        21 => "DDR2",
        22 => "DDR2 FB-DIMM",
        24 => "DDR3",
        26 => "DDR4",
        34 => "DDR5",
        35 => "LPDDR5",
        _ => $"DDR? ({type})"
    };

    private static int DetectChannelMode(List<string> locators)
    {
        if (locators.Count < 2) return locators.Count;
        // Heuristic: count unique channel prefixes (e.g. "DIMM_A1","DIMM_B1" -> 2 channels)
        var prefixes = new HashSet<string>();
        foreach (var loc in locators)
        {
            string upper = loc.ToUpperInvariant();
            // Extract channel identifier: look for ChannelA, ChannelB, or DIMM_A, DIMM_B etc.
            for (int i = 0; i < upper.Length; i++)
            {
                if (i + 7 <= upper.Length && upper.Substring(i, 7) == "CHANNEL")
                {
                    int j = i + 7;
                    while (j < upper.Length && char.IsWhiteSpace(upper[j])) j++;
                    if (j < upper.Length) prefixes.Add(upper[j].ToString());
                    break;
                }
            }
            // Fallback: extract letter before slot number (DIMM_A1 -> A)
            if (prefixes.Count == 0)
            {
                var parts = upper.Split('_', '-');
                if (parts.Length >= 2)
                {
                    string candidate = parts[parts.Length - 2];
                    if (candidate.Length == 1 && char.IsLetter(candidate[0]))
                        prefixes.Add(candidate);
                }
            }
        }
        return prefixes.Count > 0 ? prefixes.Count : locators.Count;
    }

    private static SensorReading? MatchSensor(List<SensorReading> readings, string hwType, string sensorType, string nameHint)
    {
        // Primary: exact match on all
        var match = readings.FirstOrDefault(r =>
            r.HardwareType.Contains(hwType, StringComparison.OrdinalIgnoreCase) &&
            r.SensorType.Contains(sensorType, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(nameHint) || r.Name.Contains(nameHint, StringComparison.OrdinalIgnoreCase)));
        if (match != null) return match;

        // Secondary: match on name only
        match = readings.FirstOrDefault(r =>
            r.SensorType.Contains(sensorType, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(nameHint) || r.Name.Contains(nameHint, StringComparison.OrdinalIgnoreCase)));
        return match;
    }

    private DieTypeResult DetectDieType(string partNumber)
    {
        if (string.IsNullOrEmpty(partNumber) || partNumber == "N/A")
            return HeuristicDieGuess();

        string upper = partNumber.ToUpperInvariant();

        // ── Samsung ──
        if (upper.StartsWith("M378") || upper.StartsWith("M471") || upper.StartsWith("M393") ||
            upper.StartsWith("M321") || upper.StartsWith("M323") || upper.StartsWith("M425") || upper.StartsWith("M423"))
        {
            if (upper.Contains("B-DIE") || upper.EndsWith("BCPB") || upper.EndsWith("BCRC"))
                return new DieTypeResult { DieName = "三星 B-Die (DDR4 标杆)", Score = 95, Description = "三星 B-Die — DDR4 最强超频颗粒。可承受 1.5V+ 电压，CL14 3600 轻松达成。公认的 DDR4 标杆。" };
            if (upper.EndsWith("CCPB") || upper.EndsWith("CCRC") || upper.Contains("C-DIE"))
                return new DieTypeResult { DieName = "三星 C-Die", Score = 70, Description = "三星 C-Die — 中端 DDR4 颗粒。电压敏感，建议不超过 1.35V。频率可上 3600 但时序一般。" };
            if (upper.EndsWith("DCPB"))
                return new DieTypeResult { DieName = "三星 D-Die", Score = 75, Description = "三星 D-Die — DDR4 中端偏上，频率潜力优于 C-Die。" };
            if (upper.EndsWith("EDPB"))
                return new DieTypeResult { DieName = "三星 E-Die", Score = 78, Description = "三星 E-Die — DDR4 后期优化，密度更高。" };
            if (upper.StartsWith("M321") || upper.StartsWith("M323") || upper.StartsWith("M425") || upper.StartsWith("M423"))
                return new DieTypeResult { DieName = "三星 DDR5 颗粒", Score = 78, Description = "三星 DDR5 原厂颗粒。频率可达 6000-6400 MHz，XMP 表现良好。" };
            return new DieTypeResult { DieName = "三星 (未知 Die)", Score = 65, Description = "三星颗粒，但无法精确识别 Die 类型。" };
        }

        // ── SK Hynix ──
        if (upper.StartsWith("HMA") || upper.StartsWith("HMAA") || upper.StartsWith("HMCG"))
        {
            if (upper.Contains("A-DIE") || upper.EndsWith("AGR") || upper.EndsWith("AGB"))
                return new DieTypeResult { DieName = "海力士 A-Die (DDR5 标杆)", Score = 95, Description = "海力士 A-Die — DDR5 最强超频颗粒。频率可上 8000+ MHz，DDR5 时代的新标杆。" };
            if (upper.Contains("M-DIE") || upper.EndsWith("MGR") || upper.EndsWith("MGB"))
                return new DieTypeResult { DieName = "海力士 M-Die (DDR5)", Score = 90, Description = "海力士 M-Die — DDR5 优秀颗粒。频率潜力 7000-7800 MHz，仅次于 A-Die。" };
            if (upper.EndsWith("CJR") || upper.EndsWith("CJB") || upper.Contains("C-DIE"))
                return new DieTypeResult { DieName = "海力士 CJR (DDR4)", Score = 85, Description = "海力士 CJR — DDR4 优质颗粒。频率 3600-4000，性价比不错的超频选择。" };
            if (upper.EndsWith("DJR") || upper.Contains("D-DIE"))
                return new DieTypeResult { DieName = "海力士 DJR (DDR4)", Score = 88, Description = "海力士 DJR — DDR4 高端颗粒。频率可达 4000+，高频表现优于 CJR。" };
            if (upper.EndsWith("AFR") || (upper.Contains("A-DIE") && !upper.Contains("M-DIE")))
                return new DieTypeResult { DieName = "海力士 AFR (DDR4)", Score = 72, Description = "海力士 AFR — DDR4 中端颗粒。XMP 使用表现良好，超频空间有限。" };
            return new DieTypeResult { DieName = "海力士 (未知 Die)", Score = 70, Description = "SK Hynix 颗粒，无法精确识别 Die 类型。" };
        }

        // ── Micron ──
        if (upper.StartsWith("MTA") || upper.StartsWith("MT"))
        {
            if (upper.Contains("E-DIE") || upper.Contains("REV.E") || upper.EndsWith("E9"))
                return new DieTypeResult { DieName = "镁光 Rev.E (DDR4)", Score = 85, Description = "镁光 Rev.E — DDR4 优秀颗粒。频率可达 4000-4400，高频表现好但时序一般。" };
            if (upper.Contains("B-DIE") || upper.Contains("REV.B") || upper.EndsWith("B9"))
                return new DieTypeResult { DieName = "镁光 Rev.B (DDR4)", Score = 80, Description = "镁光 Rev.B — DDR4 主流颗粒。XMP 频率下表现稳定，有限超频空间。" };
            if (upper.Contains("A-DIE") || upper.EndsWith("A9"))
                return new DieTypeResult { DieName = "镁光 A-Die (DDR5)", Score = 82, Description = "镁光 A-Die — DDR5 中端颗粒。频率 5600-6400，适合 XMP 使用。" };
            return new DieTypeResult { DieName = "镁光 (未知 Die)", Score = 60, Description = "Micron 颗粒，无法精确识别 Die 类型。" };
        }

        // ── G.Skill ──
        if (upper.StartsWith("F4-") || upper.StartsWith("F5-") || upper.Contains("G.SKILL"))
        {
            (int freq, int cl) = ParseSpeedCL(upper);
            return BrandDieGuess("芝奇 (G.Skill)", freq, cl);
        }

        // ── Corsair ──
        if (upper.StartsWith("CMK") || upper.StartsWith("CMD") || upper.StartsWith("CMP") || upper.Contains("CORSAIR"))
        {
            (int freq, int cl) = ParseSpeedCL(upper);
            return BrandDieGuess("海盗船 (Corsair)", freq, cl);
        }

        // ── TeamGroup ──
        if (upper.StartsWith("TL") || upper.StartsWith("TX") || upper.Contains("TEAM"))
        {
            (int freq, int cl) = ParseSpeedCL(upper);
            return BrandDieGuess("十铨 (TeamGroup)", freq, cl);
        }

        // ── ADATA / XPG ──
        if (upper.StartsWith("AX") || upper.Contains("ADATA") || upper.Contains("XPG"))
        {
            (int freq, int cl) = ParseSpeedCL(upper);
            return BrandDieGuess("威刚 ADATA / XPG", freq, cl);
        }

        // ── Patriot / Viper ──
        if (upper.StartsWith("PV") || upper.StartsWith("PE") || upper.Contains("VIPER") || upper.Contains("PATRIOT"))
        {
            (int freq, int cl) = ParseSpeedCL(upper);
            return BrandDieGuess("博帝 (Patriot)", freq, cl);
        }

        // ── Kingston (OEM rebadge — can't know die) ──
        if (upper.Contains("KINGSTON") || upper.StartsWith("KVR") || upper.StartsWith("KHX") || upper.StartsWith("KF"))
            return new DieTypeResult { DieName = "金士顿颗粒 (OEM 封装)", Score = 55, Description = "金士顿自封装颗粒，Die 来源不确定。建议 XMP 使用。" };

        // ── Crucial ──
        if (upper.Contains("CRUCIAL") || upper.StartsWith("CT"))
            return new DieTypeResult { DieName = "英睿达颗粒 (镁光子品牌)", Score = 60, Description = "英睿达 (Crucial) — 镁光子品牌，使用镁光原厂颗粒。" };

        // ── Last resort: heuristic ──
        return HeuristicDieGuess();
    }

    /// <summary>
    /// Parse frequency (MHz) and CAS latency from gaming memory PartNumbers like:
    ///   "F4-3600C16" → 3600 / 16
    ///   "CMK32GX5M2B5600C36" → 5600 / 36
    ///   "TLZGD416G3600HC16" → 3600 / 16
    /// </summary>
    private static (int freq, int cl) ParseSpeedCL(string upper)
    {
        int freq = 0, cl = 0;
        var match = System.Text.RegularExpressions.Regex.Match(upper, @"(\d{3,4})C(\d{2})");
        if (match.Success)
        {
            int.TryParse(match.Groups[1].Value, out freq);
            int.TryParse(match.Groups[2].Value, out cl);
        }
        else
        {
            match = System.Text.RegularExpressions.Regex.Match(upper, @"(\d{3,4})HC(\d{2})");
            if (match.Success)
            {
                int.TryParse(match.Groups[1].Value, out freq);
                int.TryParse(match.Groups[2].Value, out cl);
            }
        }
        return (freq, cl);
    }

    /// <summary>
    /// Heuristic die guess for branded memory (G.Skill, Corsair, etc.).
    /// Uses speed bin + CAS to estimate the underlying die type.
    /// </summary>
    private DieTypeResult BrandDieGuess(string brand, int freq, int cl)
    {
        bool isDdr5 = _ddrType.Contains("DDR5");
        double speedCl = cl > 0 ? (double)freq / cl : 0;

        if (isDdr5)
        {
            if (freq >= 7200) return new DieTypeResult { DieName = $"{brand} — 高频 DDR5 颗粒 (疑似海力士 A-Die)", Score = 90, Description = $"高频 DDR5 (≥{freq} MHz) 大概率使用海力士 A-Die，DDR5 时代的超频王者。" };
            if (freq >= 6800) return new DieTypeResult { DieName = $"{brand} — 中高频 DDR5 颗粒 (疑似海力士 M-Die/A-Die)", Score = 85, Description = $"{freq} MHz DDR5 大概率使用海力士 M-Die 或 A-Die，超频潜力不错。" };
            if (freq >= 6000) return new DieTypeResult { DieName = $"{brand} — 中端 DDR5 颗粒 (海力士 M-Die / 镁光 A-Die)", Score = 75, Description = $"{freq} MHz DDR5 可能使用海力士 M-Die 或镁光 A-Die，XMP 使用表现良好。" };
            if (freq >= 5600) return new DieTypeResult { DieName = $"{brand} — 入门 DDR5 颗粒", Score = 65, Description = $"{freq} MHz DDR5 入门级别，XMP 使用即可，超频空间有限。" };
            return new DieTypeResult { DieName = $"{brand} — 未知 DDR5 颗粒", Score = 55, Description = $"无法从频率推测 {brand} DDR5 内存的 Die 类型，建议保守使用。" };
        }

        // DDR4 heuristic
        if (freq >= 4000) return new DieTypeResult { DieName = $"{brand} — 旗舰 DDR4 颗粒 (疑似三星 B-Die / 海力士 DJR)", Score = 92, Description = $"DDR4-{freq} 旗舰级别，大概率使用三星 B-Die 或海力士 DJR。" };
        if (freq >= 3600 && cl <= 16) return new DieTypeResult { DieName = $"{brand} — 高端 DDR4 颗粒 (疑似三星 B-Die)", Score = 90, Description = $"DDR4-{freq} CL{cl} 大概率三星 B-Die，DDR4 最强超频颗粒。" };
        if (freq >= 3600 && cl <= 18) return new DieTypeResult { DieName = $"{brand} — 优质 DDR4 颗粒 (三星 B-Die / 海力士 CJR/DJR)", Score = 85, Description = $"DDR4-{freq} CL{cl} 优质颗粒，超频潜力不错。" };
        if (freq >= 3200 && cl <= 14) return new DieTypeResult { DieName = $"{brand} — 特挑 D4 颗粒 (三星 B-Die)", Score = 93, Description = "DDR4-3200 CL14 — 几乎可以确定是三星 B-Die 特挑。" };
        if (freq >= 3200 && cl <= 16) return new DieTypeResult { DieName = $"{brand} — 主流 DDR4 颗粒", Score = 75, Description = $"DDR4-{freq} CL{cl} 主流颗粒，XMP 使用表现良好，有一定超频空间。" };
        if (freq >= 3000) return new DieTypeResult { DieName = $"{brand} — 标准 DDR4 颗粒", Score = 68, Description = $"DDR4-{freq} 标准颗粒，推荐 XMP 使用。" };
        return new DieTypeResult { DieName = $"{brand} — 基础 DDR4 颗粒", Score = 55, Description = $"基础 DDR4 颗粒，XMP 使用即可，超频空间有限。" };
    }

    /// <summary>
    /// Heuristic die guess when PartNumber is unrecognized.
    /// Uses DDR type + configured speed as fallback.
    /// </summary>
    private DieTypeResult HeuristicDieGuess()
    {
        bool isDdr5 = _ddrType.Contains("DDR5");
        int speedMhz = (int)Math.Round(_configuredSpeedMhz);

        if (speedMhz <= 0)
            return new DieTypeResult { DieName = "未知颗粒", Score = 50, Description = "无法解析 PartNumber 且无法获取频率，默认保守评分 50。" };

        if (isDdr5)
        {
            if (speedMhz >= 7200) return new DieTypeResult { DieName = "高频 DDR5 颗粒 (推测)", Score = 82, Description = $"DDR5-{speedMhz} 推测为海力士 A-Die 级别颗粒。频率越高越可能。" };
            if (speedMhz >= 6400) return new DieTypeResult { DieName = "中高端 DDR5 颗粒 (推测)", Score = 75, Description = $"DDR5-{speedMhz} 推测为中高端颗粒，超频空间可期。" };
            if (speedMhz >= 5600) return new DieTypeResult { DieName = "中端 DDR5 颗粒 (推测)", Score = 68, Description = $"DDR5-{speedMhz} 推测为中端颗粒，XMP 使用表现良好。" };
            if (speedMhz >= 4800) return new DieTypeResult { DieName = "入门 DDR5 颗粒 (推测)", Score = 58, Description = $"DDR5-{speedMhz} JEDEC 标准入门级，超频空间有限。" };
        }
        else
        {
            if (speedMhz >= 3600) return new DieTypeResult { DieName = "高端 DDR4 颗粒 (推测)", Score = 78, Description = $"DDR4-{speedMhz} 推测为优质颗粒，超频潜力不错。" };
            if (speedMhz >= 3200) return new DieTypeResult { DieName = "主流 DDR4 颗粒 (推测)", Score = 70, Description = $"DDR4-{speedMhz} 推测为主流颗粒，XMP 使用表现良好。" };
            if (speedMhz >= 2666) return new DieTypeResult { DieName = "标准 DDR4 颗粒 (推测)", Score = 60, Description = $"DDR4-{speedMhz} 推测为标准颗粒，推荐 XMP 使用。" };
            if (speedMhz >= 2133) return new DieTypeResult { DieName = "基础 DDR4 颗粒 (推测)", Score = 52, Description = $"DDR4-{speedMhz} 基础颗粒，XMP 使用即可。" };
        }

        return new DieTypeResult { DieName = "未知颗粒", Score = 50, Description = "无法从 PartNumber 识别颗粒类型，建议保守使用。" };
    }

    private static void AddInfoCard(Panel container, string label, string value)
    {
        var border = new Border
        {
            Width = 200,
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 6, 6)
        };
        var cardStyle = (Style)Application.Current.TryFindResource("CardBorder");
        if (cardStyle != null)
        {
            border.Style = cardStyle;
        }
        else
        {
            border.Background = new SolidColorBrush(Color.FromRgb(0x31, 0x32, 0x44));
            border.CornerRadius = new CornerRadius(6);
        }

        var stack = new StackPanel();
        var labelStyle = (Style)Application.Current.TryFindResource("InfoLabel");
        var valueStyle = (Style)Application.Current.TryFindResource("InfoValue");
        
        var labelTb = new TextBlock
        {
            Text = label,
            FontSize = 11
        };
        if (labelStyle != null) labelTb.Style = labelStyle;
        
        var valueTb = new TextBlock
        {
            Text = value,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        if (valueStyle != null) valueTb.Style = valueStyle;
        
        stack.Children.Add(labelTb);
        stack.Children.Add(valueTb);

        border.Child = stack;
        container.Children.Add(border);
    }

    private void DrawChart()
    {
        MemChart.Children.Clear();
        double w = MemChart.ActualWidth, h = MemChart.ActualHeight;
        if (w <= 0 || h <= 0 || _usedHistory.Count < 2) return;

        double margin = 30, topMargin = 10, bottomMargin = 25, chartW = w - margin - 8, chartH = h - topMargin - bottomMargin;
        double maxVal = Math.Ceiling(Math.Max(_memTotalGb, 8));

        // Grid lines
        for (int i = 0; i <= 4; i++)
        {
            double y = topMargin + chartH * i / 4;
            MemChart.Children.Add(new Line
            {
                X1 = margin, Y1 = y, X2 = margin + chartW, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)),
                StrokeThickness = 0.5
            });
            double labelVal = maxVal - (maxVal * i / 4);
            MemChart.Children.Add(new TextBlock
            {
                Text = $"{labelVal:F0}",
                FontSize = 9,
                FontFamily = new FontFamily("Consolas"),
                Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
                Margin = new Thickness(2, y - 7, 0, 0)
            });
        }

        // Usage line
        var points = _usedHistory.ToList();
        var poly = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1)),
            StrokeThickness = 1.5
        };
        for (int i = 0; i < points.Count; i++)
        {
            double x = margin + chartW * i / 300;
            double y = topMargin + chartH * (1 - points[i].Value / maxVal);
            poly.Points.Add(new Point(x, y));
        }
        MemChart.Children.Add(poly);

        // Labels
        MemChart.Children.Add(new TextBlock
        {
            Text = "GB",
            FontSize = 8,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
            Margin = new Thickness(4, 2, 0, 0)
        });
        MemChart.Children.Add(new TextBlock
        {
            Text = "60s",
            FontSize = 8,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
            Margin = new Thickness(w - 24, h - 14, 0, 0)
        });
    }

    private void SetDiagnostic(string header)
    {
        TxtDiagnosticResult.Text = $"[{DateTime.Now:HH:mm:ss}] {header}\n";
    }

    private void AppendDiagnostic(string text)
    {
        TxtDiagnosticResult.Text += $"\n{text}\n";
    }

    private static Color ColorFromHex(string hex)
    {
        try
        {
            if (hex.StartsWith("#")) hex = hex.Substring(1);
            byte r = Convert.ToByte(hex.Substring(0, 2), 16);
            byte g = Convert.ToByte(hex.Substring(2, 2), 16);
            byte b = Convert.ToByte(hex.Substring(4, 2), 16);
            return Color.FromRgb(r, g, b);
        }
        catch { return Color.FromRgb(0xCD, 0xD6, 0xF4); }
    }

    // ====================================================================
    // TYPES
    // ====================================================================
    private class MemModuleInfo
    {
        public int Slot;
        public double CapacityGb;
        public string Manufacturer = "";
        public string PartNumber = "";
        public string SerialNumber = "";
        public uint Speed;
        public uint MaxSpeed;
        public string DeviceLocator = "";
        public uint VoltageMv;
        public uint DataWidth;
        public uint TotalWidth;
        public ushort FormFactor;
        public uint SmbiosType;
        public string DdrType = "";
    }

    private struct DieTypeResult
    {
        public string DieName;
        public int Score;
        public string Description;
    }

    private struct BenchmarkResult
    {
        public double ReadGBs;
        public double WriteGBs;
        public double CopyGBs;
        public double LatencyNs;
        public int ArraySizeMB;
        public int Iterations;
        public long DurationMs;
    }

    private struct TimingProfile
    {
        public uint tCL, tRCD, tRP, tRAS, tRFC, tWR, tWTR, tRRD, tRTP, tFAW, tCWL, CommandRate;
    }

    // JEDEC standard & common XMP timing profiles: key = (DDRx, rounded speed MHz)
    private static readonly Dictionary<(string ddr, int speed), TimingProfile> _jedecTable = new()
    {
        // ── DDR4 JEDEC standard ──
        [("DDR4", 2133)] = new() { tCL=15, tRCD=15, tRP=15, tRAS=36, tRFC=260, tWR=15, tWTR=4, tRRD=6, tRTP=8, tFAW=27, tCWL=11, CommandRate=2 },
        [("DDR4", 2400)] = new() { tCL=17, tRCD=17, tRP=17, tRAS=39, tRFC=290, tWR=16, tWTR=5, tRRD=7, tRTP=9, tFAW=30, tCWL=12, CommandRate=2 },
        [("DDR4", 2666)] = new() { tCL=19, tRCD=19, tRP=19, tRAS=43, tRFC=320, tWR=16, tWTR=5, tRRD=8, tRTP=10, tFAW=32, tCWL=13, CommandRate=2 },
        [("DDR4", 2933)] = new() { tCL=21, tRCD=21, tRP=21, tRAS=47, tRFC=350, tWR=17, tWTR=6, tRRD=9, tRTP=11, tFAW=35, tCWL=15, CommandRate=2 },
        [("DDR4", 3200)] = new() { tCL=22, tRCD=22, tRP=22, tRAS=52, tRFC=390, tWR=18, tWTR=6, tRRD=10, tRTP=12, tFAW=38, tCWL=16, CommandRate=2 },
        // DDR4 common XMP (approx)
        [("DDR4", 3000)] = new() { tCL=16, tRCD=18, tRP=18, tRAS=38, tRFC=360, tWR=16, tWTR=5, tRRD=8, tRTP=10, tFAW=32, tCWL=15, CommandRate=2 },
        [("DDR4", 3600)] = new() { tCL=18, tRCD=22, tRP=22, tRAS=42, tRFC=430, tWR=18, tWTR=6, tRRD=10, tRTP=12, tFAW=38, tCWL=18, CommandRate=2 },
        [("DDR4", 4000)] = new() { tCL=19, tRCD=23, tRP=23, tRAS=45, tRFC=470, tWR=19, tWTR=7, tRRD=11, tRTP=12, tFAW=40, tCWL=18, CommandRate=2 },
        // ── DDR5 JEDEC standard ──
        [("DDR5", 4800)] = new() { tCL=40, tRCD=40, tRP=40, tRAS=77, tRFC=295, tWR=24, tWTR=8, tRRD=8, tRTP=12, tFAW=32, tCWL=38, CommandRate=2 },
        [("DDR5", 5200)] = new() { tCL=42, tRCD=42, tRP=42, tRAS=84, tRFC=320, tWR=25, tWTR=8, tRRD=8, tRTP=12, tFAW=32, tCWL=40, CommandRate=2 },
        [("DDR5", 5600)] = new() { tCL=46, tRCD=45, tRP=45, tRAS=90, tRFC=345, tWR=26, tWTR=8, tRRD=8, tRTP=12, tFAW=32, tCWL=44, CommandRate=2 },
        [("DDR5", 6000)] = new() { tCL=48, tRCD=48, tRP=48, tRAS=96, tRFC=370, tWR=27, tWTR=8, tRRD=8, tRTP=12, tFAW=32, tCWL=46, CommandRate=2 },
    };

    /// <summary>
    /// Infer nominal JEDEC/XMP timings from DDR type + configured speed.
    /// Only called when no hardware sensor timing data is available.
    /// </summary>
    private void InferJEDECTimings()
    {
        if (string.IsNullOrEmpty(_ddrType) || _configuredSpeedMhz <= 0) return;

        string ddrKey = _ddrType.Contains("DDR5") ? "DDR5" : "DDR4";
        int speedMhz = (int)Math.Round(_configuredSpeedMhz);

        int[] commonSpeeds = ddrKey == "DDR5"
            ? new[] { 4800, 5200, 5600, 6000, 6400, 6800, 7200 }
            : new[] { 2133, 2400, 2666, 2800, 2933, 3000, 3200, 3600, 4000 };

        int best = commonSpeeds.OrderBy(s => Math.Abs(s - speedMhz)).First();

        if (!_jedecTable.TryGetValue((ddrKey, best), out var p)) return;

        _tCL = p.tCL;
        _tRCD = p.tRCD;
        _tRP = p.tRP;
        _tRAS = p.tRAS;
        _tRFC = p.tRFC;
        _tWR = p.tWR;
        _tWTR = p.tWTR;
        _tRRD = p.tRRD;
        _tRTP = p.tRTP;
        _tFAW = p.tFAW;
        _tCWL = p.tCWL;
        _commandRate = p.CommandRate;
    }

    private void ShowTempHelp(object sender, RoutedEventArgs e)
    {
        string tag = (sender as FrameworkElement)?.Tag as string ?? "";
        string text;
        if (tag == "PMIC")
        {
            text = "DDR5：内存条集成 PMIC 电源管理芯片，温度可从 DIMM 自身传感器直接读取。但因 LibreHardwareMonitor 缺少内核 SMBus 驱动，通常无法访问此数据。\n\n"
                 + "DDR4/DDR3：无内置 PMIC，电压由主板 VRM 调节。InfoRevealer 自动转而查询主板 SuperIO 芯片上的 DIMM/DRAM 温度传感器。若主板未暴露此传感器，则显示「传感器不可用」。";
        }
        else
        {
            text = "DDR5：内存条集成 SPD Hub 芯片，内含温度传感器。与 PMIC 类似，需内核 SMBus 驱动才能读取，LHM 默认不具备。\n\n"
                 + "DDR4/DDR3：无 SPD Hub 芯片。InfoRevealer 自动转用主板上的 DIMM 温度传感器作为替代。若主板未暴露，则显示「传感器不可用」。";
        }

        var popup = new Popup
        {
            PlacementTarget = sender as UIElement,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Right,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
        };

        var border = new Border
        {
            Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFrom("#1e1e1e"),
            BorderBrush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFrom("#444"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
            MaxWidth = 300,
        };

        var tb = new TextBlock
        {
            Text = text,
            Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFrom("#cdd6f4"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        };
        border.Child = tb;
        popup.Child = border;
        popup.IsOpen = true;

        // Close on click anywhere
        MouseButtonEventHandler close = null;
        close = (_, _) =>
        {
            popup.IsOpen = false;
            Mouse.RemovePreviewMouseDownHandler(this, close);
            popup.Child = null;
        };
        Mouse.AddPreviewMouseDownHandler(this, close);
    }
}
