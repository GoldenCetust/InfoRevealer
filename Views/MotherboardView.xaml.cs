using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text.Json;
using System.Threading;
using System.Timers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using InfoRevealer.Models;
using InfoRevealer.Services;
using Timer = System.Timers.Timer;

namespace InfoRevealer.Views;

internal struct RealTimePoint
{
    public DateTime Time;
    public double Value;
}

public partial class MotherboardView : UserControl
{
    // ===== Services & Infrastructure =====
    private HardwareMonitorService? _hw;
    private Timer? _chartTimer;
    private readonly Queue<RealTimePoint> _vrmTempHistory = new();
    private List<SensorReading> _allReadings = new();

    // ===== Basic Info Cache =====
    private string _mbManufacturer = "", _mbProduct = "", _mbVersion = "", _mbSerial = "";
    private string _biosVendor = "", _biosVersion = "", _biosDate = "", _smbiosVersion = "";
    private string _uuid = "", _chipsetGuess = "";

    public MotherboardView() => InitializeComponent();

    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
        hw.SensorsUpdated += OnSensorsUpdated;
        RefreshAll();

        _chartTimer = new Timer(1000);
        _chartTimer.Elapsed += (_, _) => Dispatcher.Invoke(DrawVrmTempChart);
        _chartTimer.Start();
    }

    // ====================================================================
    // 1. BASIC INFO (Win32_BaseBoard + Win32_BIOS + Win32_ComputerSystemProduct)
    // ====================================================================
    private void LoadBasicInfo()
    {
        BasicInfoCards.Children.Clear();

        try
        {
            Task.Run(() =>
            {
                string manufacturer = "", product = "", version = "", serial = "";
                string biosVendor = "", biosVersion = "", biosDate = "", smbiosVersion = "";
                string uuid = "";

                // Win32_BaseBoard
                using (var bb = new ManagementObjectSearcher("SELECT Manufacturer,Product,Version,SerialNumber FROM Win32_BaseBoard"))
                {
                    foreach (ManagementObject o in bb.Get().Cast<ManagementObject>())
                    {
                        manufacturer = o["Manufacturer"]?.ToString()?.Trim() ?? "";
                        product = o["Product"]?.ToString()?.Trim() ?? "";
                        version = o["Version"]?.ToString()?.Trim() ?? "";
                        serial = o["SerialNumber"]?.ToString()?.Trim() ?? "";
                        break;
                    }
                }

                // Win32_BIOS
                using (var bios = new ManagementObjectSearcher("SELECT Manufacturer,SMBIOSBIOSVersion,Version,ReleaseDate,SMBIOSMajorVersion,SMBIOSMinorVersion FROM Win32_BIOS"))
                {
                    foreach (ManagementObject o in bios.Get().Cast<ManagementObject>())
                    {
                        biosVendor = o["Manufacturer"]?.ToString()?.Trim() ?? "";
                        biosVersion = o["SMBIOSBIOSVersion"]?.ToString()?.Trim() ??
                                      o["Version"]?.ToString()?.Trim() ?? "";
                        biosDate = o["ReleaseDate"]?.ToString()?.Trim() ?? "";
                        string smMaj = o["SMBIOSMajorVersion"]?.ToString() ?? "0";
                        string smMin = o["SMBIOSMinorVersion"]?.ToString() ?? "0";
                        smbiosVersion = $"{smMaj}.{smMin}";
                        break;
                    }
                }

                // UUID
                using (var cs = new ManagementObjectSearcher("SELECT UUID FROM Win32_ComputerSystemProduct"))
                {
                    foreach (ManagementObject o in cs.Get().Cast<ManagementObject>())
                    {
                        uuid = o["UUID"]?.ToString()?.Trim() ?? "";
                        break;
                    }
                }

                // Chipset inference
                string chipset = InferChipset(manufacturer, product);

                // Store in cache
                _mbManufacturer = manufacturer;
                _mbProduct = product;
                _mbVersion = version;
                _mbSerial = serial;
                _biosVendor = biosVendor;
                _biosVersion = biosVersion;
                _biosDate = biosDate;
                _smbiosVersion = smbiosVersion;
                _uuid = uuid;
                _chipsetGuess = chipset;

                return (manufacturer, product, version, serial, biosVendor, biosVersion, biosDate, smbiosVersion, uuid, chipset);
            }).ContinueWith(t =>
            {
                var (mfr, prod, ver, ser, bv, bver, bd, sv, uid, csGuess) = t.Result;
                Dispatcher.Invoke(() =>
                {
                    AddInfoCard(BasicInfoCards, "主板品牌", !string.IsNullOrEmpty(mfr) ? mfr : "无法识别");
                    AddInfoCard(BasicInfoCards, "主板型号", !string.IsNullOrEmpty(prod) ? prod : "无法识别");
                    AddInfoCard(BasicInfoCards, "PCB 版本", !string.IsNullOrEmpty(ver) ? ver : "未公开");
                    AddInfoCard(BasicInfoCards, "芯片组推断", !string.IsNullOrEmpty(csGuess) ? csGuess : "无法推断（请查阅主板规格）");
                    AddInfoCard(BasicInfoCards, "主板序列号", !string.IsNullOrEmpty(ser) ? ser : "未公开");
                    AddInfoCard(BasicInfoCards, "UUID", !string.IsNullOrEmpty(uid) ? uid : "未公开");
                    AddInfoCard(BasicInfoCards, "BIOS 品牌", !string.IsNullOrEmpty(bv) ? bv : "无法识别");
                    AddInfoCard(BasicInfoCards, "BIOS 版本", !string.IsNullOrEmpty(bver) ? bver : "无法识别");
                    AddInfoCard(BasicInfoCards, "BIOS 发布日期", FormatBiosDate(bd));
                    AddInfoCard(BasicInfoCards, "SMBIOS 版本", !string.IsNullOrEmpty(sv) ? sv : "无法识别");
                });
            });
        }
        catch (Exception ex)
        {
            BasicInfoCards.Children.Add(new TextBlock
            {
                Text = $"WMI 读取失败: {ex.Message}",
                Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8)),
                FontSize = 12
            });
        }
    }

    private static string InferChipset(string manufacturer, string product)
    {
        // Try to find chipset codes in product or model strings
        string[] keywords = { "Z790","Z690","Z590","Z490","Z390","Z370",
                              "B760","B660","B560","B460","B360",
                              "H770","H670","H610","H570","H510","H410","H310",
                              "X670","X670E","X570","X470","X370",
                              "B650","B650E","B550","B450","B350",
                              "A620","A520","A320",
                              "W790","W680","C246","C236","C232",
                              "TRX50","TRX40","X399","X299",
                              "Z890","Z870","B860","H810",
                              "X870","X870E" };
        string combined = $"{manufacturer} {product}".ToUpperInvariant();
        foreach (var kw in keywords)
        {
            if (combined.Contains(kw))
                return kw;
        }
        return "";
    }

    private static string FormatBiosDate(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "无法识别";
        // WMI returns dates like "20240101120000.000000+480" or "2024-01-01"
        if (raw.Length >= 8 && DateTime.TryParseExact(raw.Substring(0, 8), "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out DateTime dt))
            return dt.ToString("yyyy-MM-dd");
        if (DateTime.TryParse(raw, out DateTime dt2))
            return dt2.ToString("yyyy-MM-dd");
        return raw;
    }

    // ====================================================================
    // 2. VRM ANALYSIS (LHM Sensors + WMI fallback)
    // ====================================================================
    private void LoadVrmInfo(List<SensorReading> readings)
    {
        VrmInfoCards.Children.Clear();
        var mbReadings = readings.Where(r =>
            r.HardwareType.Contains("Motherboard", StringComparison.OrdinalIgnoreCase) ||
            r.HardwareType.Contains("SuperIO", StringComparison.OrdinalIgnoreCase) ||
            r.HardwareType.Contains("LPC", StringComparison.OrdinalIgnoreCase) ||
            r.HardwareType.Contains("Nuvoton", StringComparison.OrdinalIgnoreCase) ||
            r.HardwareType.Contains("ITE", StringComparison.OrdinalIgnoreCase)).ToList();
        if (mbReadings.Count == 0) mbReadings = readings;

        // CPU Voltage
        var vcore = mbReadings.FirstOrDefault(r => r.SensorType.Contains("Voltage", StringComparison.OrdinalIgnoreCase) &&
            (r.Name.Contains("Vcore", StringComparison.OrdinalIgnoreCase) || r.Name.Contains("CPU Core", StringComparison.OrdinalIgnoreCase)));
        AddInfoCard(VrmInfoCards, "CPU 核心电压", vcore?.Value != null ? $"{vcore.Value:F3} V" : "传感器不可用");

        var vin = mbReadings.FirstOrDefault(r => r.SensorType.Contains("Voltage", StringComparison.OrdinalIgnoreCase) &&
            (r.Name.Contains("+12V", StringComparison.OrdinalIgnoreCase) || r.Name.Contains("12V", StringComparison.OrdinalIgnoreCase)));
        AddInfoCard(VrmInfoCards, "CPU 供电输入", vin?.Value != null ? $"{vin.Value:F2} V" : "传感器不可用");

        // PWM temp
        var pwmTemp = mbReadings.FirstOrDefault(r => r.SensorType.Contains("Temperature", StringComparison.OrdinalIgnoreCase) &&
            (r.Name.Contains("VRM", StringComparison.OrdinalIgnoreCase) ||
             r.Name.Contains("MOS", StringComparison.OrdinalIgnoreCase) ||
             r.Name.Contains("PWM", StringComparison.OrdinalIgnoreCase)));
        AddInfoCard(VrmInfoCards, "MOSFET 温度", pwmTemp?.Value != null ? $"{pwmTemp.Value:F1} °C" : "传感器不可用");

        // VRM spec fields (cannot read from software)
        AddInfoCard(VrmInfoCards, "供电相数", "需人工识别或查阅主板规格");
        AddInfoCard(VrmInfoCards, "MOSFET 型号", "需人工识别或查阅主板规格");
        AddInfoCard(VrmInfoCards, "PWM 主控芯片", "需人工识别或查阅主板规格");
        AddInfoCard(VrmInfoCards, "供电转换效率", "需查阅厂商规格书");

        // Alert
        if (pwmTemp?.Value > 105)
            TxtVrmAlert.Text = "警告: MOSFET 温度过高 (>105°C)，建议检查散热";
        else if (pwmTemp?.Value > 90)
            TxtVrmAlert.Text = "注意: MOSFET 温度偏高 (>90°C)";
        else
            TxtVrmAlert.Text = "VRM 温度正常";
    }

    private void DrawVrmTempChart()
    {
        VrmTempChart.Children.Clear();
        var points = _vrmTempHistory.ToArray();
        if (points.Length < 2) return;

        double w = VrmTempChart.ActualWidth;
        double h = VrmTempChart.ActualHeight;
        if (w <= 0 || h <= 0) { w = 600; h = 180; }

        double margin = 20;
        double chartW = w - margin * 2;
        double chartH = h - margin * 2;

        var allVals = points.Select(p => p.Value).ToList();
        double minV = allVals.Min();
        double maxV = allVals.Max();
        double range = maxV - minV;
        if (range < 5) { minV -= 2.5; maxV += 2.5; range = maxV - minV; }

        var polyline = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1)),
            StrokeThickness = 1.5
        };

        for (int i = 0; i < points.Length; i++)
        {
            double x = margin + (double)i / (points.Length - 1) * chartW;
            double y = margin + chartH - ((points[i].Value - minV) / range * chartH);
            polyline.Points.Add(new Point(x, y));
        }
        VrmTempChart.Children.Add(polyline);
    }

    // ====================================================================
    // 3. SENSOR MONITORING (LHM)
    // ====================================================================
    private void LoadSensors(List<SensorReading> readings)
    {
        var mbReadings = readings.Where(r =>
            r.HardwareType.Contains("Motherboard", StringComparison.OrdinalIgnoreCase) ||
            r.HardwareType.Contains("SuperIO", StringComparison.OrdinalIgnoreCase) ||
            r.HardwareType.Contains("LPC", StringComparison.OrdinalIgnoreCase) ||
            r.HardwareType.Contains("Nuvoton", StringComparison.OrdinalIgnoreCase) ||
            r.HardwareType.Contains("ITE", StringComparison.OrdinalIgnoreCase)).ToList();
        if (mbReadings.Count == 0) mbReadings = readings;

        // SuperIO chip
        var superIO = mbReadings.FirstOrDefault(r => r.Name.Contains("SuperIO", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("SIO", StringComparison.OrdinalIgnoreCase));
        TxtSuperIo.Text = superIO != null
            ? $"Super I/O 芯片: {superIO.HardwareName} ({superIO.HardwareType})"
            : "Super I/O 芯片: 传感器不可用";

        // Voltage sensors
        var voltages = mbReadings.Where(r => r.SensorType.Contains("Voltage", StringComparison.OrdinalIgnoreCase)).ToList();
        VoltageSensorItems.ItemsSource = voltages.Count > 0
            ? voltages.Select(v => $"{v.Name,-24} {v.Value:F3} {v.Unit}".TrimEnd())
            : new[] { "无电压传感器" };

        // Temperature sensors
        var temps = mbReadings.Where(r => r.SensorType.Contains("Temperature", StringComparison.OrdinalIgnoreCase)).ToList();
        TempSensorItems.ItemsSource = temps.Count > 0
            ? temps.Select(t => $"{t.Name,-24} {t.Value:F1} {t.Unit}".TrimEnd())
            : new[] { "无温度传感器" };

        // Fan sensors + alerts
        var fans = mbReadings.Where(r => r.SensorType.Contains("Fan", StringComparison.OrdinalIgnoreCase) ||
            r.SensorType.Contains("Control", StringComparison.OrdinalIgnoreCase)).ToList();
        var fanLines = new List<string>();
        foreach (var f in fans)
        {
            double rpm = f.Value ?? 0;
            string rpmStr = rpm > 0 ? $"{rpm:F0} RPM" : "-- RPM";
            string alert = "";
            if (rpm > 0 && rpm < 300) alert = " [警告: 转速过低]";
            else if (rpm > 3000) alert = " [警告: 转速过高]";
            fanLines.Add($"{f.Name,-24} {rpmStr,-8} {f.Unit}{alert}");
        }
        FanSensorItems.ItemsSource = fanLines.Count > 0 ? fanLines : new[] { "无风扇传感器" };
    }

    // ====================================================================
    // 4. PCIe LINK ANALYSIS (Win32_SystemSlot + Win32_PnPEntity)
    // ====================================================================
    private void LoadPcieInfo()
    {
        var lines = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT SlotDesignation,CurrentUsage,ConnectorType,MaxDataWidth,CurrentDataWidth,BusNumber,DeviceNumber FROM Win32_SystemSlot");
            foreach (ManagementObject o in searcher.Get().Cast<ManagementObject>())
            {
                string name = o["SlotDesignation"]?.ToString()?.Trim() ?? "?";
                string usage = o["CurrentUsage"]?.ToString()?.Trim() ?? "InUse";
                string ctype = o["ConnectorType"]?.ToString()?.Trim() ?? "?";
                string maxW = o["MaxDataWidth"]?.ToString() ?? "?";
                string curW = o["CurrentDataWidth"]?.ToString() ?? "?";

                string status = usage == "3" || usage == "InUse" ? "已占用" : "空闲";
                lines.Add($"插槽: {name} | 类型: {ctype} | 状态: {status} | 最大位宽: x{maxW} | 当前位宽: x{curW}");
            }

            if (lines.Count == 0)
            {
                // Fallback: PnPEntity
                using var pnp = new ManagementObjectSearcher("SELECT Description,Status FROM Win32_PnPEntity WHERE PNPClass='System' AND Description LIKE '%PCI%'");
                foreach (ManagementObject o in pnp.Get().Cast<ManagementObject>())
                {
                    string desc = o["Description"]?.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(desc) && desc.Length < 80)
                        lines.Add($"PCIe 设备: {desc}");
                }
            }
        }
        catch (Exception ex)
        {
            lines.Add($"PCIe 读取异常: {ex.Message}");
        }

        PcieSlotItems.ItemsSource = lines.Count > 0 ? lines : new[] { "无 PCIe 信息" };
        TxtPcieErrors.Text = "PCIe Replay 计数器 / 链路错误计数: 无驱动访问（需 NVMe 驱动或管理员权限）";
    }

    // ====================================================================
    // 5. MEMORY SLOT ANALYSIS (Win32_PhysicalMemory)
    // ====================================================================
    private void LoadMemSlotInfo()
    {
        MemSlotCards.Children.Clear();
        var lines = new List<string>();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceLocator,Capacity,Speed,ConfiguredClockSpeed,Manufacturer,PartNumber,FormFactor " +
                "FROM Win32_PhysicalMemory");
            int used = 0, total = 0;
            foreach (ManagementObject o in searcher.Get().Cast<ManagementObject>())
            {
                total++;
                string loc = o["DeviceLocator"]?.ToString()?.Trim() ?? "?";
                ulong cap = Convert.ToUInt64(o["Capacity"] ?? 0UL);
                uint speed = Convert.ToUInt32(o["ConfiguredClockSpeed"] ?? 0);
                string mfr = o["Manufacturer"]?.ToString()?.Trim() ?? "?";
                string pn = o["PartNumber"]?.ToString()?.Trim() ?? "?";
                ushort ff = Convert.ToUInt16(o["FormFactor"] ?? 0);

                bool occupied = cap > 0 && !string.IsNullOrEmpty(pn) && pn != "N/A";
                if (occupied) used++;

                string status = occupied
                    ? $"{cap / 1073741824.0:F0}GB {mfr} {pn} @ {speed}MHz"
                    : "空闲";
                lines.Add($"[{loc}] {status}");
            }

            // Channel mode
            string channel = total > 0 ? DetectChannelMode(lines) : "单通道";

            AddInfoCard(MemSlotCards, "插槽总数", $"{total}");
            AddInfoCard(MemSlotCards, "已占用", $"{used}");
            AddInfoCard(MemSlotCards, "空闲", $"{total - used}");
            AddInfoCard(MemSlotCards, "通道模式推断", channel);
            AddInfoCard(MemSlotCards, "信号质量评估", "N/A（需专用测试工具）");
            AddInfoCard(MemSlotCards, "混插兼容性", used > 1 ? CheckMismatch(lines) : "单一内存，无需检测");
        }
        catch (Exception ex)
        {
            lines.Add($"内存插槽读取失败: {ex.Message}");
        }

        MemSlotItems.ItemsSource = lines;
    }

    private static string DetectChannelMode(List<string> slotLines)
    {
        int count = slotLines.Count(s => !s.Contains("空闲"));
        if (count >= 8) return "可能为八通道";
        if (count >= 4) return "可能为四通道";
        if (count >= 2) return "可能为双通道";
        return "单通道";
    }

    private static string CheckMismatch(List<string> slotLines)
    {
        var occupied = slotLines.Where(s => !s.Contains("空闲")).ToList();
        if (occupied.Count <= 1) return "单一内存，无需检测";
        // Simple heuristic: check if all speeds are the same
        var speeds = new HashSet<string>();
        foreach (var line in occupied)
        {
            int atIdx = line.LastIndexOf('@');
            if (atIdx > 0) speeds.Add(line.Substring(atIdx + 1).Trim().Split(' ')[0]);
        }
        return speeds.Count > 1 ? "警告: 检测到不同频率内存混插" : "未检测到明显混插问题";
    }

    // ====================================================================
    // 6. STORAGE INTERFACE ANALYSIS (Win32_IDEController / Win32_DiskDrive)
    // ====================================================================
    private void LoadStorageInterfaces()
    {
        var devLines = new List<string>();
        int sataCount = 0, sataUsed = 0;
        int m2Count = 0, m2Used = 0;

        try
        {
            // SATA controllers
            using (var sataSearch = new ManagementObjectSearcher("SELECT Name,DeviceID FROM Win32_IDEController"))
            {
                foreach (ManagementObject o in sataSearch.Get().Cast<ManagementObject>())
                {
                    sataCount++;
                    devLines.Add($"SATA 控制器: {o["Name"]}");
                }
            }

            // Disk drives
            using (var diskSearch = new ManagementObjectSearcher("SELECT Model,InterfaceType,MediaType,Size FROM Win32_DiskDrive"))
            {
                foreach (ManagementObject o in diskSearch.Get().Cast<ManagementObject>())
                {
                    string model = o["Model"]?.ToString()?.Trim() ?? "?";
                    string iface = o["InterfaceType"]?.ToString()?.Trim() ?? "?";
                    ulong size = Convert.ToUInt64(o["Size"] ?? 0UL);
                    double gb = size / 1073741824.0;

                    if (iface.Contains("IDE") || iface.Contains("SATA"))
                    {
                        sataUsed++;
                        devLines.Add($"SATA 设备: {model} ({gb:F0} GB)");
                    }
                    else if (iface.Contains("NVMe") || model.Contains("NVMe") || iface.Contains("SCSI"))
                    {
                        m2Used++;
                        m2Count = Math.Max(m2Count, m2Used);
                        devLines.Add($"M.2/NVMe 设备: {model} ({gb:F0} GB)");
                    }
                }
            }

            if (sataCount == 0) sataCount = sataUsed;
            if (m2Count == 0) m2Count = m2Used;
        }
        catch (Exception ex)
        {
            devLines.Add($"存储接口读取异常: {ex.Message}");
        }

        TxtSataInfo.Text = $"SATA 接口: 总计 {sataCount} 个, 已占用 {sataUsed} 个";
        TxtM2Info.Text = $"M.2 插槽: 总计 ≥{m2Count} 个, 已占用 {m2Used} 个 | 运行模式/通道数/代速: 无驱动访问 | 共享带宽: 需查阅主板规格";
        StorageDeviceItems.ItemsSource = devLines.Count > 0 ? devLines : new[] { "无存储设备信息" };
    }

    // ====================================================================
    // 7. ONBOARD DEVICES (Win32_NetworkAdapter + Win32_SoundDevice)
    // ====================================================================
    private void LoadOnboardDevices()
    {
        var lines = new List<string>();
        try
        {
            // Network adapters (wired onboard)
            using (var netSearch = new ManagementObjectSearcher(
                "SELECT Name,AdapterType,MACAddress,Manufacturer FROM Win32_NetworkAdapter WHERE PhysicalAdapter=True AND AdapterType LIKE '%Ethernet%'"))
            {
                foreach (ManagementObject o in netSearch.Get().Cast<ManagementObject>())
                {
                    string name = o["Name"]?.ToString()?.Trim() ?? "?";
                    string mac = o["MACAddress"]?.ToString()?.Trim() ?? "N/A";
                    lines.Add($"板载网卡: {name} | MAC: {mac}");
                }
            }

            // Sound devices
            using (var sndSearch = new ManagementObjectSearcher("SELECT Name,Manufacturer,Status FROM Win32_SoundDevice"))
            {
                foreach (ManagementObject o in sndSearch.Get().Cast<ManagementObject>())
                {
                    string name = o["Name"]?.ToString()?.Trim() ?? "?";
                    if (name.Length > 60) name = name.Substring(0, 57) + "...";
                    lines.Add($"板载声卡: {name}");
                }
            }

            // Wi-Fi
            using (var wifiSearch = new ManagementObjectSearcher(
                "SELECT Name,MACAddress FROM Win32_NetworkAdapter WHERE PhysicalAdapter=True AND AdapterType LIKE '%802.11%'"))
            {
                foreach (ManagementObject o in wifiSearch.Get().Cast<ManagementObject>())
                {
                    string name = o["Name"]?.ToString()?.Trim() ?? "?";
                    lines.Add($"板载 Wi-Fi: {name}");
                }
            }

            // Bluetooth
            using (var btSearch = new ManagementObjectSearcher(
                "SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%Bluetooth%' AND PNPClass='Bluetooth'"))
            {
                foreach (ManagementObject o in btSearch.Get().Cast<ManagementObject>())
                {
                    lines.Add($"板载蓝牙: {o["Name"]}");
                }
            }

            if (lines.Count == 0)
                lines.Add("未检测到板载设备");
        }
        catch (Exception ex)
        {
            lines.Add($"板载设备读取异常: {ex.Message}");
        }

        OnboardDeviceItems.ItemsSource = lines;
    }

    // ====================================================================
    // 8. EXPANSION & INTERFACES (Win32_USBController / Win32_USBHub)
    // ====================================================================
    private void LoadExpansionInfo()
    {
        var usbLines = new List<string>();
        var usbVersionCounts = new Dictionary<string, int>();
        try
        {
            using (var usbSearch = new ManagementObjectSearcher("SELECT Name,PNPDeviceID FROM Win32_USBController"))
            {
                foreach (ManagementObject o in usbSearch.Get().Cast<ManagementObject>())
                {
                    string pid = o["PNPDeviceID"]?.ToString() ?? "";
                    string ver = "2.0";
                    if (pid.Contains("USB3") || pid.Contains("USB\\ROOT_HUB30")) ver = "3.0";
                    else if (pid.Contains("USB4")) ver = "4.0";

                    if (!usbVersionCounts.ContainsKey(ver)) usbVersionCounts[ver] = 0;
                    usbVersionCounts[ver]++;
                }
            }

            // Connected USB devices
            using (var hubSearch = new ManagementObjectSearcher("SELECT Description FROM Win32_USBHub WHERE Status='OK'"))
            {
                foreach (ManagementObject o in hubSearch.Get().Cast<ManagementObject>())
                {
                    string desc = o["Description"]?.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(desc) && desc.Length < 60)
                        usbLines.Add($"  {desc}");
                }
            }

            // Front panel
            using (var portSearch = new ManagementObjectSearcher("SELECT ConnectorType,InternalReferenceDesignator FROM Win32_PortConnector"))
            {
                var frontPanelPorts = new List<string>();
                foreach (ManagementObject o in portSearch.Get().Cast<ManagementObject>())
                {
                    string ir = o["InternalReferenceDesignator"]?.ToString()?.Trim() ?? "";
                    if (ir.Contains("Front", StringComparison.OrdinalIgnoreCase) || ir.Contains("FP_", StringComparison.OrdinalIgnoreCase))
                        frontPanelPorts.Add(ir);
                }
                TxtFrontPanel.Text = frontPanelPorts.Count > 0
                    ? $"前置面板接口: {string.Join(", ", frontPanelPorts)}"
                    : "前置面板接口: 无 WMI 信息";
            }
        }
        catch
        {
            usbVersionCounts["2.0"] = usbVersionCounts.GetValueOrDefault("2.0", 0);
        }

        var stats = new List<string>();
        foreach (var kv in usbVersionCounts) stats.Add($"USB {kv.Key}: {kv.Value} 个控制器");
        TxtUsbStats.Text = stats.Count > 0 ? $"USB 接口统计: {string.Join(" | ", stats)}" : "USB 接口: 无 WMI 信息";

        usbLines.Insert(0, "已连接 USB 设备:");
        UsbDeviceItems.ItemsSource = usbLines.Count > 1 ? usbLines : new[] { "无已连接 USB 设备信息" };

        // CMOS battery
        TxtCmosBattery.Text = "CMOS 电池电压: 需通过 Super I/O 传感器读取（通常 3.0-3.3V），当前传感器不可用";
    }

    // ====================================================================
    // 9. BIOS DEEP ANALYSIS (WMI Win32_BIOS + Win32_TPM + CIM)
    // ====================================================================
    private void LoadBiosDeepInfo()
    {
        BiosDeepCards.Children.Clear();
        var settingsLines = new List<string>();

        try
        {
            // UEFI detection
            using (var bios = new ManagementObjectSearcher("SELECT BIOSVersion,SMBIOSBIOSVersion,EmbeddedControllerMajorVersion,EmbeddedControllerMinorVersion FROM Win32_BIOS"))
            {
                foreach (ManagementObject o in bios.Get().Cast<ManagementObject>())
                {
                    string ecVer = o["EmbeddedControllerMajorVersion"]?.ToString() ?? "";
                    AddInfoCard(BiosDeepCards, "UEFI 版本", !string.IsNullOrEmpty(ecVer) ? ecVer : "不可用");
                    break;
                }
            }

            // TPM
            try
            {
                using var tpmSearch = new ManagementObjectSearcher("root\\CIMV2\\Security\\MicrosoftTpm",
                    "SELECT IsActivated_InitialValue,IsEnabled_InitialValue,SpecVersion FROM Win32_Tpm");
                foreach (ManagementObject o in tpmSearch.Get().Cast<ManagementObject>())
                {
                    string activated = o["IsActivated_InitialValue"]?.ToString() == "True" ? "已激活" : "未激活";
                    string enabled = o["IsEnabled_InitialValue"]?.ToString() == "True" ? "已启用" : "未启用";
                    string spec = o["SpecVersion"]?.ToString() ?? "?";
                    AddInfoCard(BiosDeepCards, "TPM 状态", $"{enabled} / {activated}");
                    AddInfoCard(BiosDeepCards, "TPM 版本", spec);
                    break;
                }
            }
            catch
            {
                AddInfoCard(BiosDeepCards, "TPM 状态", "不可用或无 TPM 芯片");
            }

            // Secure Boot
            try
            {
                using var sbSearch = new ManagementObjectSearcher("root\\Microsoft\\Windows\\SecureBoot",
                    "SELECT UEFISecureBootEnabled FROM Win32_DeviceGuard");
                foreach (ManagementObject o in sbSearch.Get().Cast<ManagementObject>())
                {
                    AddInfoCard(BiosDeepCards, "Secure Boot", o["UEFISecureBootEnabled"]?.ToString() == "True" ? "已启用" : "已禁用");
                    break;
                }
            }
            catch
            {
                AddInfoCard(BiosDeepCards, "Secure Boot", "不支持读取");
            }

            // Resizable BAR
            settingsLines.Add("Resizable BAR: 不支持读取（需进入BIOS查看）");
            settingsLines.Add("Above 4G Decoding: 不支持读取（需进入BIOS查看）");
            settingsLines.Add("VT-x/AMD-V: 需进入BIOS查看（操作系统层面默认启用）");
            settingsLines.Add("XMP/EXPO 状态: 需进入BIOS查看");
            settingsLines.Add("功耗墙/温度墙: 需进入BIOS查看");
            settingsLines.Add("风扇调速策略: 需进入BIOS查看");
            settingsLines.Add("启动顺序: 需进入BIOS查看");

            // BIOS version check (manual)
            AddInfoCard(BiosDeepCards, "BIOS 是否最新", "需与官网对比（请访问主板厂商支持页面）");
            AddInfoCard(BiosDeepCards, "BIOS 更新风险", "更新前请备份当前 BIOS，确保电源稳定，不要在更新过程中断电");
        }
        catch (Exception ex)
        {
            settingsLines.Add($"BIOS 深度分析异常: {ex.Message}");
        }

        BiosSettingsItems.ItemsSource = settingsLines;
    }

    // ====================================================================
    // 10. HARDWARE CHANGE DETECTION
    // ====================================================================
    private void BtnCheckChanges_Click(object sender, RoutedEventArgs e)
    {
        BtnCheckChanges.IsEnabled = false;
        TxtChangeLog.Text = "正在检测...";

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string dir = System.IO.Path.Combine(appData, "InfoRevealer");
                Directory.CreateDirectory(dir);
                string snapshotPath = System.IO.Path.Combine(dir, "hardware_snapshot.json");

                // Collect current snapshot
                var current = CollectHardwareSnapshot();

                string result;
                if (File.Exists(snapshotPath))
                {
                    var previous = JsonSerializer.Deserialize<HardwareSnapshot>(File.ReadAllText(snapshotPath));
                    result = DiffSnapshots(previous!, current);
                }
                else
                {
                    result = "首次运行，已保存当前硬件快照作为基准。";
                }

                File.WriteAllText(snapshotPath, JsonSerializer.Serialize(current));

                Dispatcher.Invoke(() =>
                {
                    TxtChangeLog.Text = result;
                    BtnCheckChanges.IsEnabled = true;
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    TxtChangeLog.Text = $"变更检测失败: {ex.Message}";
                    BtnCheckChanges.IsEnabled = true;
                });
            }
        });
    }

    private HardwareSnapshot CollectHardwareSnapshot()
    {
        var snap = new HardwareSnapshot { Timestamp = DateTime.Now };
        snap.Items.Add(new SnapshotItem { Category = "Motherboard", Key = "Product", Value = _mbProduct });
        snap.Items.Add(new SnapshotItem { Category = "Motherboard", Key = "Serial", Value = _mbSerial });
        snap.Items.Add(new SnapshotItem { Category = "BIOS", Key = "Version", Value = _biosVersion });
        snap.Items.Add(new SnapshotItem { Category = "System", Key = "UUID", Value = _uuid });
        return snap;
    }

    private static string DiffSnapshots(HardwareSnapshot prev, HardwareSnapshot curr)
    {
        var changes = new List<string>();
        var prevMap = prev.Items.ToDictionary(i => $"{i.Category}.{i.Key}", i => i.Value);
        var currMap = curr.Items.ToDictionary(i => $"{i.Category}.{i.Key}", i => i.Value);

        foreach (var kv in prevMap)
        {
            if (currMap.TryGetValue(kv.Key, out var cv))
            {
                if (kv.Value != cv)
                    changes.Add($"变更: {kv.Key}: {kv.Value} → {cv}");
            }
            else
            {
                changes.Add($"移除: {kv.Key} ({kv.Value})");
            }
        }
        foreach (var kv in currMap)
        {
            if (!prevMap.ContainsKey(kv.Key))
                changes.Add($"新增: {kv.Key} = {kv.Value}");
        }

        return changes.Count > 0
            ? $"检测到 {changes.Count} 项变化:\n" + string.Join("\n", changes)
            : "未检测到硬件变更。";
    }

    // ====================================================================
    // 11. FAULT DIAGNOSTICS
    // ====================================================================
    private void SetDiagnostic(string title) => TxtDiagnosis.Text = title + "\n";

    private void AppendDiagnostic(string text) => TxtDiagnosis.Text += text + "\n\n";

    private void BtnDiagNoBoot_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("无法开机诊断:");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("检测步骤:");
        sb.AppendLine("1. 确认电源线已插入，电源开关处于「I」位置");
        sb.AppendLine("2. 确认主板 24-pin 和 CPU 8-pin 供电线已插紧");
        sb.AppendLine("3. 检查主板 Debug LED: 亮起位置指示故障组件");
        sb.AppendLine("4. 短接主板 Power SW 排针（用螺丝刀触碰），排除机箱开关故障");
        sb.AppendLine("5. 移除所有非必要硬件（仅保留 CPU + 1 条内存），最小化测试");
        sb.AppendLine("6. 更换 CMOS 电池后尝试开机");
        sb.AppendLine("7. 若仍无法开机，可能为 PSU、主板或 CPU 硬件故障");
        AppendDiagnostic(sb.ToString());
    }

    private void BtnDiagUsbDrop_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("USB 断连诊断:");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("检测步骤:");
        sb.AppendLine("1. 在设备管理器中禁用 USB Root Hub 的「允许计算机关闭此设备以节约电源」");
        sb.AppendLine("2. 更新主板芯片组驱动和 USB 控制器驱动");
        sb.AppendLine("3. 更换 USB 端口测试（区分前置/后置、USB 2.0/3.0 口）");
        sb.AppendLine("4. 在电源选项中禁用「USB 选择性暂停设置」");
        sb.AppendLine("5. 检查 USB 设备线缆是否损坏");
        AppendDiagnostic(sb.ToString());
    }

    private void BtnDiagNetDrop_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("网卡断连诊断:");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("检测步骤:");
        sb.AppendLine("1. 禁用网卡电源管理中的「允许计算机关闭此设备」");
        sb.AppendLine("2. 更新网卡驱动到最新版本");
        sb.AppendLine("3. 更换网线测试物理连接");
        sb.AppendLine("4. 在设备管理器中查看网卡属性→高级→禁用「Energy Efficient Ethernet」");
        sb.AppendLine("5. 重置 Winsock: netsh winsock reset");
        AppendDiagnostic(sb.ToString());
    }

    private void BtnDiagBiosEntry_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("BIOS 无法进入诊断:");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("可能原因:");
        sb.AppendLine("1. 快速启动已启用：按住 Shift 点击「重启」→ 疑难解答 → 高级选项 → UEFI 固件设置");
        sb.AppendLine("2. BIOS 按键不对：常见键为 Del / F2 / F10 / Esc，启动时连续按");
        sb.AppendLine("3. USB 键盘在 POST 阶段未识别：换 PS/2 键盘或启用 BIOS USB Legacy Support");
        sb.AppendLine("4. 清除 CMOS 后重试（移除主板电池 30 秒后装回）");
        AppendDiagnostic(sb.ToString());
    }

    private void BtnDiagRgbFail_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("RGB 无法控制诊断:");
        AppendDiagnostic("可能原因:\n1. RGB 控制软件冲突（卸载其他 RGB 软件，仅保留主板厂商工具）\n2. ARGB 接口电压不匹配（5V ARGB vs 12V RGB）\n3. 驱动未安装或版本过旧\n4. BIOS 中 RGB/LED 设置被禁用\n5. 第三方 RGB 设备的兼容性问题");
    }

    private void BtnDiagM2Fail_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("M.2 无法识别诊断:");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("可能原因:");
        sb.AppendLine("1. M.2 插槽与 SATA 端口共享带宽：查阅主板手册，某个 SATA 口被占用时 M.2 降速");
        sb.AppendLine("2. M.2 类型不匹配：SATA M.2 插入 PCIe 专用插槽（或相反）");
        sb.AppendLine("3. BIOS 中 M.2 模式未正确设置（PCIe Gen 版本）");
        sb.AppendLine("4. M.2 未完全插入插槽（斜插），需要重新安装");
        sb.AppendLine("5. 更新 BIOS 到最新版本以支持新 SSD");
        AppendDiagnostic(sb.ToString());
    }

    private void BtnDiagPcieFail_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnostic("PCIe 无法识别诊断:");
        AppendDiagnostic("可能原因:\n1. PCIe 电源线未连接（部分高端显卡需额外供电）\n2. PCIe 插槽灰尘或接触不良：用橡皮擦擦拭金手指\n3. BIOS 中 PCIe 链路速度设置不当\n4. CPU PCIe 通道不足（部分入门 CPU 通道数有限）\n5. 设备管理器中隐藏设备冲突");
    }

    // ====================================================================
    // 12. PROFESSIONAL TOOLS
    // ====================================================================
    private void SetToolResult(string title) => TxtToolResult.Text = title + "\n";

    private void BtnCmosReset_Click(object sender, RoutedEventArgs e)
    {
        SetToolResult("CMOS 重置向导:");
        AppendDiagnostic(
@"步骤:
1. 关机并断开电源线
2. 打开机箱侧板
3. 找到主板上的 CR2032 纽扣电池
4. 取出电池，等待 30-60 秒
5. 将电池装回（注意正负极方向）
6. 接回电源，开机
7. 进入 BIOS 重新设置日期时间和启动顺序

注意: CMOS 重置会清除所有 BIOS 设置，包括超频设定和启动顺序。");
    }

    private void BtnBiosBackup_Click(object sender, RoutedEventArgs e)
    {
        SetToolResult("BIOS 设置备份/恢复:");
        AppendDiagnostic(
@"备份方法:
- 进入 BIOS → 找到「Save Profile」或「Export Settings」选项
- 保存到 USB 闪存盘

恢复方法:
- 进入 BIOS → 找到「Load Profile」或「Import Settings」
- 从 USB 闪存盘加载备份文件

注意: 不同品牌主板的界面不同，请查阅主板用户手册。");
    }

    private void BtnBiosUpgradeRisk_Click(object sender, RoutedEventArgs e)
    {
        SetToolResult("BIOS 升级风险评估:");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"当前 BIOS 版本: {_biosVersion}");
        sb.AppendLine($"发布日期: {FormatBiosDate(_biosDate)}");
        sb.AppendLine();
        sb.AppendLine("风险因素:");
        sb.AppendLine("- 电源不稳定：升级过程中断电可能导致主板变砖");
        sb.AppendLine("- 文件错误：下载错误的 BIOS 文件（需匹配精确型号和 PCB 版本）");
        sb.AppendLine("- USB 闪存盘格式：部分主板仅支持 FAT32 格式");
        sb.AppendLine();
        sb.AppendLine("建议:");
        sb.AppendLine("1. 使用 UPS 不间断电源");
        sb.AppendLine("2. 从主板官网下载 BIOS，核对 MD5/SHA 校验值");
        sb.AppendLine("3. 优先使用 BIOS 内置的「Instant Flash」/「Q-Flash」/「M-Flash」功能");
        sb.AppendLine("4. 不要在 BIOS 升级过程中触碰或移动电脑");
        AppendDiagnostic(sb.ToString());
    }

    private void BtnCompatCheck_Click(object sender, RoutedEventArgs e)
    {
        SetToolResult("硬件兼容性分析:");
        AppendDiagnostic(
@"当前主板: " + _mbProduct + @" (" + _chipsetGuess + @")

兼容性要点:
- CPU 插槽: 需确认 CPU 插座类型（LGA1700/AM5/LGA1851 等）
- 内存类型: 需确认 DDR4/DDR5（无法通过软件确定）
- PCIe 版本: 请查阅主板规格
- M.2 插槽数量: 请查阅主板规格

建议: 访问主板厂商官网搜索 QVL（合格供应商列表）以验证具体硬件的兼容性。");
    }

    private void BtnBottleneckCheck_Click(object sender, RoutedEventArgs e)
    {
        SetToolResult("带宽瓶颈分析:");
        AppendDiagnostic(
@"PCIe 通道带宽参考:
- PCIe 3.0 x16: ~15.75 GB/s
- PCIe 4.0 x16: ~31.5 GB/s
- PCIe 5.0 x16: ~63 GB/s
- DDR4-3200 双通道: ~51.2 GB/s
- DDR5-6000 双通道: ~96 GB/s

常见瓶颈:
- 入门级 CPU 仅 16-20 条 PCIe 通道 → 多设备争抢带宽
- DMI 4.0 x8 (~16 GB/s) 限制芯片组与 CPU 通信
- M.2 与 SATA 共享带宽

建议: 查阅主板手册中的「带宽共享表」确认当前配置无冲突。");
    }

    private void BtnPsuAssessment_Click(object sender, RoutedEventArgs e)
    {
        SetToolResult("电源供电充足量化评估:");
        AppendDiagnostic(
@"评估方法:
1. 统计所有硬件的最大功耗需求
2. PSU 额定功率应至少为总功耗的 120%

举例: 
- CPU: 125W (默认 TDP)
- GPU: 320W
- 内存: 4×5W = 20W
- 硬盘: 2×10W = 20W (SSD 更低)
- 主板: 50W
- 外设: 30W
总计: ~565W → 推荐 PSU ≥ 700W

注: 实际功耗取决于具体硬件型号，以上为估算值。");
    }

    private void BtnPowerCalc_Click(object sender, RoutedEventArgs e)
    {
        SetToolResult("整机功耗计算器:");
        AppendDiagnostic(
@"==============================
整机功耗估算 (默认值)
==============================
CPU TDP:       125W  (可调整)
GPU TDP:       320W  (可调整)
内存 (×4):     20W   (5W/条)
硬盘 (×2):     20W   (10W/个)
主板:          50W
外设/风扇:     30W
------------------------------
总计:          565W
PSU 建议 (120%): ≥ 678W

实际功耗受负载、电源效率、环境温度影响，建议留 20% 余量。");
    }

    private void BtnPcieBandwidthVis_Click(object sender, RoutedEventArgs e)
    {
        SetToolResult("PCIe 带宽占用可视化:");
        AppendDiagnostic(
@"==============================================
PCIe 带宽参考 (x16 插槽)
==============================================
Gen1:   ████████░░░░░░░░░░  2.5 GB/s  (实际 ~2.0)
Gen2:   ████████████████░░  5.0 GB/s  (实际 ~4.0)
Gen3:   ████████████████████████████████░░  15.75 GB/s
Gen4:   ████████████████████████████████████████████████████████████████░  31.5 GB/s
Gen5:   ████████████████████████████████████████████████████████████████████████████████████████████████████████████████████████████████  63 GB/s

当前主板 PCIe 链路代速需通过 GPU-Z 或 HWiNFO64 等专用工具验证。");
    }

    // ====================================================================
    // REAL-TIME SENSORS
    // ====================================================================
    private void OnSensorsUpdated(List<SensorReading> readings)
    {
        _allReadings = readings;
        Dispatcher.Invoke(() =>
        {
            TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");

            LoadVrmInfo(readings);
            LoadSensors(readings);

            // VRM temperature history
            var mbReadings = readings.Where(r =>
                r.HardwareType.Contains("Motherboard", StringComparison.OrdinalIgnoreCase) ||
                r.HardwareType.Contains("SuperIO", StringComparison.OrdinalIgnoreCase) ||
                r.HardwareType.Contains("LPC", StringComparison.OrdinalIgnoreCase) ||
                r.HardwareType.Contains("Nuvoton", StringComparison.OrdinalIgnoreCase) ||
                r.HardwareType.Contains("ITE", StringComparison.OrdinalIgnoreCase)).ToList();
            if (mbReadings.Count == 0) mbReadings = readings;

            var pwmTemp = mbReadings.FirstOrDefault(r => r.SensorType.Contains("Temperature", StringComparison.OrdinalIgnoreCase) &&
                (r.Name.Contains("VRM", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("MOS", StringComparison.OrdinalIgnoreCase) ||
                 r.Name.Contains("PWM", StringComparison.OrdinalIgnoreCase)));
            if (pwmTemp?.Value != null)
            {
                _vrmTempHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = pwmTemp.Value.Value });
                while (_vrmTempHistory.Count > 300) _vrmTempHistory.Dequeue();
            }
        });
    }

    // ====================================================================
    // HELPERS
    // ====================================================================
    private void RefreshAll()
    {
        LoadBasicInfo();
        LoadPcieInfo();
        LoadMemSlotInfo();
        LoadStorageInterfaces();
        LoadOnboardDevices();
        LoadExpansionInfo();
        LoadBiosDeepInfo();
        if (_hw != null) OnSensorsUpdated(_hw.GetAllReadings());
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => RefreshAll();

    private void AddInfoCard(Panel parent, string label, string value)
    {
        var stack = new StackPanel { Width = 220, Margin = new Thickness(0, 0, 8, 6) };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
            FontSize = 11
        });
        bool isWarn = value.Contains("警告") || value.Contains("不可用") || value.Contains("失败");
        stack.Children.Add(new TextBlock
        {
            Text = value,
            Foreground = isWarn
                ? new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF))
                : new SolidColorBrush(Color.FromRgb(0xCD, 0xD6, 0xF4)),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        parent.Children.Add(stack);
    }
}
