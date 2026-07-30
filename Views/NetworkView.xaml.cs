
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Timers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using InfoRevealer.Models;
using InfoRevealer.Services;
using Microsoft.Win32;
using Timer = System.Timers.Timer;

namespace InfoRevealer.Views;

public partial class NetworkView : UserControl
{
    // ====== Services ======
    private HardwareMonitorService? _hw;
    private Timer? _updateTimer;
    private System.Windows.Threading.DispatcherTimer? _dispatcherTimer;

    // ====== Adapter State ======
    private readonly List<NetAdapterInfo> _adapters = new();
    private int _selectedAdapterIndex = -1;
    private NetAdapterInfo? _sel => _selectedAdapterIndex >= 0 && _selectedAdapterIndex < _adapters.Count
        ? _adapters[_selectedAdapterIndex] : null;

    // ====== Traffic Monitors ======
    private PerformanceCounter? _bytesSentCounter;
    private PerformanceCounter? _bytesRecvCounter;
    private PerformanceCounter? _tcpRetransCounter;
    private readonly Queue<RealTimePoint> _sentHistory = new();
    private readonly Queue<RealTimePoint> _recvHistory = new();
    private long _lastSentBytes, _lastRecvBytes;
    private long _totalDown24h, _totalUp24h;
    private DateTime _trafficStartTime = DateTime.Now;

    // ====== Ping State ======
    private long _lastPingLatency;
    private int _pingLossCount, _pingTotalCount;

    // ====== Quality Cache ======
    private int _cachedDangerPortCount;
    private bool _hasSuspiciousConn;

    // ====== OUI Database ======
    private static readonly Dictionary<string, string> OuiDb = new(StringComparer.OrdinalIgnoreCase);

    static NetworkView()
    {
        var entries = new (string Key, string Value)[]
        {
        ("00:50:56", "VMware"),("00:0C:29", "VMware"),("00:1C:42", "Parallels"),
        ("00:1A:A0", "Nokia"),("00:1B:77", "Intel"),("00:1E:8C", "Intel"),
        ("00:21:6A", "Intel"),("00:25:D3", "AzureWave"),("00:26:C6", "Intel"),
        ("00:03:93", "Apple"),("00:0A:95", "Apple"),("00:14:51", "Apple"),
        ("00:1B:63", "Apple"),("00:1D:4F", "Apple"),("00:1E:C2", "Apple"),
        ("00:1F:5B", "Apple"),("00:1F:F3", "Apple"),("00:23:32", "Apple"),
        ("00:23:6C", "Apple"),("00:25:BC", "Apple"),("00:26:08", "Apple"),
        ("00:26:B0", "Apple"),("00:30:65", "Apple"),("00:88:65", "Apple"),
        ("04:0C:CE", "Apple"),("04:1E:64", "Apple"),("04:26:65", "Apple"),
        ("04:54:53", "Apple"),("04:DB:56", "Apple"),("08:00:07", "Apple"),
        ("08:6D:41", "Apple"),("0C:30:21", "Apple"),("0C:4D:E9", "Apple"),
        ("0C:77:1A", "Apple"),("10:40:F3", "Apple"),("10:93:E9", "Apple"),
        ("14:10:9F", "Apple"),("14:20:5E", "Apple"),("18:65:90", "Apple"),
        ("24:1E:EB", "Apple"),("28:37:37", "Apple"),("30:F7:C5", "Apple"),
        ("34:36:3B", "Apple"),("38:C9:86", "Apple"),("3C:D0:F8", "Apple"),
        ("40:30:04", "Apple"),("40:98:AD", "Apple"),("48:43:7C", "Apple"),
        ("4C:32:75", "Apple"),("50:32:37", "Apple"),("54:26:96", "Apple"),
        ("58:1F:AA", "Apple"),("5C:95:AE", "Apple"),("60:03:08", "Apple"),
        ("68:09:27", "Apple"),("6C:19:C0", "Apple"),("70:14:A6", "Apple"),
        ("70:56:81", "Apple"),("78:31:C1", "Apple"),("78:6C:1C", "Apple"),
        ("78:CA:39", "Apple"),("7C:04:D0", "Apple"),("80:49:71", "Apple"),
        ("8C:29:37", "Apple"),("90:72:40", "Apple"),("90:B2:1F", "Apple"),
        ("98:01:A7", "Apple"),("98:D6:BB", "Apple"),("A8:20:66", "Apple"),
        ("AC:CF:5C", "Apple"),("B0:70:2D", "Apple"),("B4:18:D1", "Apple"),
        ("B8:09:8A", "Apple"),("BC:3B:AF", "Apple"),("BC:67:78", "Apple"),
        ("BC:92:6B", "Apple"),("C0:84:7A", "Apple"),("C4:2C:03", "Apple"),
        ("DC:2B:61", "Apple"),("DC:37:14", "Apple"),("E0:5F:45", "Apple"),
        ("E4:CE:8F", "Apple"),("E8:04:0B", "Apple"),("F0:18:98", "Apple"),
        ("F0:D1:A9", "Apple"),("F4:0F:24", "Apple"),("F4:5C:89", "Apple"),
        ("F8:27:93", "Apple"),("FC:FC:48", "Apple"),("00:15:5D", "Hyper-V"),
        ("00:14:D1", "Trendnet"),("00:17:A4", "Samsung"),("00:18:E7", "Samsung"),
        ("00:1E:DF", "Samsung"),("00:23:39", "Samsung"),("00:25:38", "Samsung"),
        ("04:B4:FE", "Samsung"),("08:EE:8B", "Samsung"),("10:1D:C0", "Samsung"),
        ("14:32:D1", "Samsung"),("18:3B:D2", "Samsung"),("20:2D:07", "Samsung"),
        ("24:DB:AD", "Samsung"),("34:51:C9", "Samsung"),("38:25:19", "Samsung"),
        ("5C:17:CF", "Samsung"),("64:E8:81", "Samsung"),("68:27:37", "Samsung"),
        ("78:BD:BC", "Samsung"),("80:19:34", "Samsung"),("8C:F5:A3", "Samsung"),
        ("A0:07:98", "Samsung"),("B4:07:F9", "Samsung"),("C4:57:6E", "Samsung"),
        ("D0:22:BE", "Samsung"),("E4:32:CB", "Samsung"),("EC:9B:F3", "Samsung"),
        ("F0:72:EA", "Samsung"),("F4:09:D8", "Samsung"),("00:08:02", "HP"),
        ("00:0E:7F", "HP"),("00:11:85", "HP"),("00:14:38", "HP"),("00:15:60", "HP"),
        ("00:17:08", "HP"),("00:1B:78", "HP"),("00:21:5A", "HP"),("00:24:81", "HP"),
        ("00:26:55", "HP"),("00:30:C1", "HP"),("10:1F:74", "HP"),("10:60:4B", "HP"),
        ("14:58:D0", "HP"),("1C:C1:DE", "HP"),("28:92:4A", "HP"),("2C:27:D7", "HP"),
        ("2C:44:FD", "HP"),("30:E1:71", "HP"),("38:63:BB", "HP"),("40:2E:28", "HP"),
        ("48:0F:CF", "HP"),("64:51:06", "HP"),("70:10:6F", "HP"),("74:46:A0", "HP"),
        ("80:C1:6E", "HP"),("9C:B6:54", "HP"),("A0:D3:C1", "HP"),("B4:B5:2F", "HP"),
        ("C4:34:6B", "HP"),("D4:85:64", "HP"),("E4:11:5B", "HP"),("FC:15:B4", "HP"),
        ("00:1D:92", "TP-Link"),("00:1E:C7", "TP-Link"),("00:23:CD", "TP-Link"),
        ("00:25:86", "TP-Link"),("10:FE:ED", "TP-Link"),("14:CC:20", "TP-Link"),
        ("1C:FA:68", "TP-Link"),("30:B4:9E", "TP-Link"),("40:3F:8C", "TP-Link"),
        ("50:C7:BF", "TP-Link"),("54:AF:97", "TP-Link"),("6C:5A:B5", "TP-Link"),
        ("90:94:0D", "TP-Link"),("A0:F3:C1", "TP-Link"),("B0:4E:26", "TP-Link"),
        ("B0:BE:76", "TP-Link"),("C0:25:E9", "TP-Link"),("E8:94:F6", "TP-Link"),
        ("00:18:E3", "Cisco"),("00:1A:A1", "Cisco"),("00:1B:D4", "Cisco"),
        ("00:23:33", "Cisco"),("00:24:6C", "Cisco"),("00:1E:BE", "Cisco"),
        ("00:27:0D", "Cisco"),("00:50:3F", "Cisco"),("00:08:E3", "Cisco"),
        ("00:04:96", "Cisco"),("00:0D:65", "Cisco"),("00:26:0B", "Dell"),
        ("18:03:73", "Dell"),("24:B6:FD", "Dell"),("F0:1F:AF", "Dell"),
        ("28:F1:0E", "Dell"),("B8:AC:6F", "Dell"),("D4:BE:D9", "Dell"),
        ("00:12:3F", "Dell"),("00:1D:09", "Dell"),("00:24:E8", "Dell"),
        ("00:18:8B", "Dell"),("00:0D:56", "Dell"),("00:1E:C9", "Dell"),
        ("00:26:B9", "Dell"),("00:04:75", "3Com"),("00:1C:F0", "Intel"),
        ("00:21:5C", "Intel"),("00:22:FB", "Intel"),("00:26:C7", "Intel"),
        ("00:04:23", "Intel"),("AC:7B:A1", "Intel"),("00:24:D6", "Qualcomm"),
        ("00:27:22", "Qualcomm"),("00:0A:F7", "Broadcom"),("00:10:18", "Broadcom"),
        ("00:1A:74", "Broadcom"),("00:26:5A", "Broadcom"),("00:25:4B", "Nvidia"),
        ("00:1D:60", "Asus"),("00:23:54", "Asus"),("00:26:18", "Asus"),
        ("00:1E:8F", "Asus"),("00:1A:8D", "Asus"),("00:1F:C6", "Asus"),
        ("00:22:15", "Asus"),("00:24:8C", "Asus"),("08:60:6E", "Asus"),
        ("10:BF:48", "Asus"),("1C:87:2C", "Asus"),("30:85:A9", "Asus"),
        ("38:D5:47", "Asus"),("40:16:7E", "Asus"),("48:5B:39", "Asus"),
        ("AC:9E:17", "Asus"),("BC:EE:7B", "Asus"),("E0:3F:49", "Asus"),
        ("0C:9D:92", "Asus"),("04:BF:6D", "ZyXEL"),("00:15:E9", "D-Link"),
        ("00:1C:F0", "D-Link"),("00:1E:58", "D-Link"),("00:24:01", "D-Link"),
        ("00:0D:88", "D-Link"),("00:11:95", "D-Link"),("00:1B:11", "D-Link"),
        ("00:22:B0", "D-Link"),("F0:7D:68", "D-Link"),("C8:D3:A3", "D-Link"),
        ("14:D6:4D", "D-Link"),("00:0E:C6", "Netgear"),("00:14:5E", "Netgear"),
        ("00:1B:2F", "Netgear"),("00:1F:33", "Netgear"),("00:22:3F", "Netgear"),
        ("00:24:B2", "Netgear"),("00:26:F2", "Netgear"),("04:A1:51", "Netgear"),
        ("08:36:C9", "Netgear"),("20:0C:C8", "Netgear"),("28:10:7B", "Netgear"),
        ("2C:30:33", "Netgear"),("30:46:9A", "Netgear"),("44:94:FC", "Netgear"),
        ("6C:B0:CE", "Netgear"),("84:1B:5E", "Netgear"),("A0:21:B7", "Netgear"),
        ("B0:39:56", "Netgear"),("E0:46:9A", "Netgear"),("E0:91:F5", "Netgear"),
        ("00:13:49", "ZTE"),("00:25:68", "ZTE"),("00:1E:73", "ZTE"),
        ("00:04:ED", "Huawei"),("00:18:82", "Huawei"),("00:1E:10", "Huawei"),
        ("00:25:9E", "Huawei"),("00:25:68", "Huawei"),("00:1B:21", "Lenovo"),
        ("00:23:5A", "Lenovo"),("00:21:86", "Lenovo"),("00:26:2D", "Lenovo"),
        ("08:17:35", "Lenovo"),("28:D2:44", "Lenovo"),("30:52:CB", "Lenovo"),
        ("3C:97:0E", "Lenovo"),("50:7B:9D", "Lenovo"),("54:EE:75", "Lenovo"),
        ("5C:51:4F", "Lenovo"),("68:F7:28", "Lenovo"),("70:5A:B6", "Lenovo"),
        ("74:70:FD", "Lenovo"),("9C:B7:0D", "Lenovo"),("B0:83:FE", "Lenovo"),
        ("C8:5B:76", "Lenovo"),("D0:53:49", "Lenovo"),("E8:6A:64", "Lenovo"),
        ("F0:76:1C", "Lenovo"),("00:09:6B", "IBM"),("00:0D:60", "IBM"),
        ("00:11:25", "IBM"),("00:14:5E", "IBM"),("00:21:5C", "IBM"),
        ("00:24:7B", "IBM"),("08:00:02", "3Com"),("00:0C:41", "Linksys"),
        ("00:12:17", "Linksys"),("00:14:BF", "Linksys"),("00:18:39", "Linksys"),
        ("00:1C:10", "Linksys"),("00:1E:E5", "Linksys"),("00:21:29", "Linksys"),
        ("00:25:9C", "Linksys"),("00:26:82", "Linksys"),("68:7F:74", "Linksys"),
        ("C0:56:27", "Linksys"),("00:1C:DF", "Belkin"),("00:22:75", "Belkin"),
        ("94:10:3E", "Belkin"),("EC:1A:59", "Belkin"),("00:50:F1", "Realtek"),
        ("00:E0:4C", "Realtek"),("00:0A:E4", "Realtek"),("00:1A:7D", "Atheros"),
        ("00:13:74", "Atheros"),("00:1C:10", "Atheros"),("00:23:4D", "Ralink"),
        ("00:0E:2E", "Edimax"),("00:1F:1F", "Edimax"),("00:14:78", "Ubiquiti"),
        ("00:15:6D", "Ubiquiti"),("00:27:22", "Ubiquiti"),("04:18:D6", "Ubiquiti"),
        ("DC:9F:DB", "Ubiquiti"),("FC:EC:DA", "Ubiquiti"),("00:0D:B9", "MikroTik"),
        ("00:0C:42", "MikroTik"),("00:1A:62", "Sony"),("00:1B:67", "Sony"),
        ("00:1E:3D", "Sony"),("00:24:BE", "Sony"),("00:26:08", "Sony"),
        ("04:5D:4B", "Sony"),("08:6D:41", "ChuangZhiBo"),
        };
        foreach (var e in entries)
            OuiDb.TryAdd(e.Key, e.Value);
    }

    // ====== China IP Ranges ======
    private static readonly (uint Start, uint End)[] ChinaIpRanges =
    {
        (IpToU32("1.0.1.0"), IpToU32("1.0.3.255")),
        (IpToU32("1.0.8.0"), IpToU32("1.0.15.255")),
        (IpToU32("1.0.32.0"), IpToU32("1.0.63.255")),
        (IpToU32("1.1.0.0"), IpToU32("1.1.63.255")),
        (IpToU32("1.2.0.0"), IpToU32("1.2.127.255")),
        (IpToU32("1.3.0.0"), IpToU32("1.3.255.255")),
        (IpToU32("1.4.0.0"), IpToU32("1.7.255.255")),
        (IpToU32("14.0.0.0"), IpToU32("14.255.255.255")),
        (IpToU32("27.0.0.0"), IpToU32("27.255.255.255")),
        (IpToU32("36.0.0.0"), IpToU32("36.255.255.255")),
        (IpToU32("39.0.0.0"), IpToU32("39.255.255.255")),
        (IpToU32("42.0.0.0"), IpToU32("42.63.255.255")),
        (IpToU32("49.0.0.0"), IpToU32("49.255.255.255")),
        (IpToU32("58.0.0.0"), IpToU32("58.255.255.255")),
        (IpToU32("59.32.0.0"), IpToU32("59.63.255.255")),
        (IpToU32("60.0.0.0"), IpToU32("60.255.255.255")),
        (IpToU32("61.0.0.0"), IpToU32("61.255.255.255")),
        (IpToU32("101.0.0.0"), IpToU32("101.255.255.255")),
        (IpToU32("103.0.0.0"), IpToU32("103.255.255.255")),
        (IpToU32("106.0.0.0"), IpToU32("106.255.255.255")),
        (IpToU32("110.0.0.0"), IpToU32("110.255.255.255")),
        (IpToU32("111.0.0.0"), IpToU32("111.255.255.255")),
        (IpToU32("112.0.0.0"), IpToU32("112.255.255.255")),
        (IpToU32("113.0.0.0"), IpToU32("113.255.255.255")),
        (IpToU32("114.0.0.0"), IpToU32("114.255.255.255")),
        (IpToU32("115.0.0.0"), IpToU32("115.255.255.255")),
        (IpToU32("116.0.0.0"), IpToU32("116.255.255.255")),
        (IpToU32("117.0.0.0"), IpToU32("117.255.255.255")),
        (IpToU32("118.0.0.0"), IpToU32("118.255.255.255")),
        (IpToU32("119.0.0.0"), IpToU32("119.255.255.255")),
        (IpToU32("120.0.0.0"), IpToU32("120.255.255.255")),
        (IpToU32("121.0.0.0"), IpToU32("121.255.255.255")),
        (IpToU32("122.0.0.0"), IpToU32("122.255.255.255")),
        (IpToU32("123.0.0.0"), IpToU32("123.255.255.255")),
        (IpToU32("124.0.0.0"), IpToU32("124.255.255.255")),
        (IpToU32("125.0.0.0"), IpToU32("125.255.255.255")),
        (IpToU32("202.0.0.0"), IpToU32("202.255.255.255")),
        (IpToU32("203.0.0.0"), IpToU32("203.255.255.255")),
        (IpToU32("210.0.0.0"), IpToU32("210.255.255.255")),
        (IpToU32("211.0.0.0"), IpToU32("211.255.255.255")),
        (IpToU32("218.0.0.0"), IpToU32("218.255.255.255")),
        (IpToU32("219.0.0.0"), IpToU32("219.255.255.255")),
        (IpToU32("220.0.0.0"), IpToU32("220.255.255.255")),
        (IpToU32("221.0.0.0"), IpToU32("221.255.255.255")),
        (IpToU32("222.0.0.0"), IpToU32("222.255.255.255")),
        (IpToU32("223.0.0.0"), IpToU32("223.255.255.255")),
    };

    // ====== Constructor ======
    public NetworkView() => InitializeComponent();

    // ====== Setup ======
    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
        _trafficStartTime = DateTime.Now;

        _dispatcherTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(1000) };
        _dispatcherTimer.Tick += OnDispatcherTick;
        _dispatcherTimer.Start();

        _updateTimer = new Timer(3000);
        _updateTimer.Elapsed += (_, _) => Dispatcher.Invoke(UpdateSlowData);
        _updateTimer.Start();

        LoadAdapterList();
        if (_adapters.Count > 0)
        {
            CmbAdapterSelect.SelectedIndex = 0;
            _selectedAdapterIndex = 0;
            LoadSelectedAdapter();
        }

        Task.Run(TrafficAccumulatorLoop);
    }

    // ====== Refresh ======
    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        LoadAdapterList();
        if (_selectedAdapterIndex >= _adapters.Count)
            _selectedAdapterIndex = _adapters.Count > 0 ? 0 : -1;
        if (_selectedAdapterIndex >= 0)
        {
            CmbAdapterSelect.SelectedIndex = _selectedAdapterIndex;
            LoadSelectedAdapter();
        }
        TxtDiagnosis.Text = "";
        TxtToolResult.Text = "";
    }

    private void CmbAdapterSelect_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbAdapterSelect.SelectedIndex >= 0 && CmbAdapterSelect.SelectedIndex < _adapters.Count)
        {
            _selectedAdapterIndex = CmbAdapterSelect.SelectedIndex;
            LoadSelectedAdapter();
        }
    }

    // ====== Timer Tick ======
    private void OnDispatcherTick(object? sender, EventArgs e)
    {
        TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");
        UpdateRealtimeTraffic();
        UpdateRealtimePing();
        DrawTrafficChart();
    }

    private void UpdateSlowData()
    {
        if (_selectedAdapterIndex < 0) return;
        Task.Run(() =>
        {
            var adapter = _sel;
            if (adapter == null) return;
            LoadSpeedAndErrors(adapter);
            UpdateConnectionCounts();
            UpdateAppConnections();
            UpdateDangerPorts();
            UpdateQualityScore();
        });
    }

    // ====== Adapter Model ======
    private class NetAdapterInfo
    {
        public string Name { get; set; } = "";
        public string Manufacturer { get; set; } = "";
        public string ProductName { get; set; } = "";
        public string AdapterType { get; set; } = "";
        public string NetConnectionID { get; set; } = "";
        public string MacAddress { get; set; } = "";
        public string DeviceID { get; set; } = "";
        public string DriverVersion { get; set; } = "";
        public string DriverDate { get; set; } = "";
        public ulong Speed { get; set; }
        public string[] IpAddresses { get; set; } = Array.Empty<string>();
        public string[] IpSubnets { get; set; } = Array.Empty<string>();
        public string[] Gateways { get; set; } = Array.Empty<string>();
        public string[] DnsServers { get; set; } = Array.Empty<string>();
        public string DhcpServer { get; set; } = "";
        public string DhcpLeaseObtained { get; set; } = "";
        public string DhcpLeaseExpires { get; set; } = "";
        public bool IsWireless { get; set; }
        public bool IsEnabled { get; set; }
        public string PnpDeviceId { get; set; } = "";
        public override string ToString()
        {
            string typeStr = IsWireless ? "Wi-Fi" : "有线";
            string connStr = string.IsNullOrEmpty(NetConnectionID) ? "" : $"({NetConnectionID})";
            return $"[{typeStr}] {Name} {connStr}";
        }
    }

    // ====== Section 1: Load Adapter List ======
    private void LoadAdapterList()
    {
        _adapters.Clear();
        CmbAdapterSelect.Items.Clear();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT * FROM Win32_NetworkAdapter WHERE NetEnabled=True");
            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                var info = new NetAdapterInfo
                {
                    Name = SafeStr(obj, "Name"),
                    Manufacturer = SafeStr(obj, "Manufacturer"),
                    ProductName = SafeStr(obj, "ProductName"),
                    AdapterType = SafeStr(obj, "AdapterType"),
                    NetConnectionID = SafeStr(obj, "NetConnectionID"),
                    MacAddress = SafeStr(obj, "MACAddress"),
                    DeviceID = SafeStr(obj, "DeviceID"),
                    PnpDeviceId = SafeStr(obj, "PNPDeviceID"),
                };

                info.IsWireless = info.Name.Contains("Wireless", StringComparison.OrdinalIgnoreCase)
                    || info.Name.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase)
                    || info.Name.Contains("WLAN", StringComparison.OrdinalIgnoreCase)
                    || info.AdapterType?.Contains("Wireless", StringComparison.OrdinalIgnoreCase) == true
                    || info.AdapterType?.Contains("802.11", StringComparison.OrdinalIgnoreCase) == true;

                info.IsEnabled = true;

                try { LoadPnPEntity(info); } catch { }
                try { LoadAdapterConfig(info); } catch { }

                _adapters.Add(info);
            }
        }
        catch { }

        if (_adapters.Count == 0)
            LoadAdaptersViaPowerShell();

        foreach (var a in _adapters)
            CmbAdapterSelect.Items.Add(a.ToString());
    }

    private void LoadAdaptersViaPowerShell()
    {
        try
        {
            string result = ExecPowerShell(
                "Get-NetAdapter | Where-Object {$_.Status -eq 'Up'} | Select-Object Name,InterfaceDescription,MacAddress,DeviceID,DriverVersion,DriverDate,LinkSpeed | ConvertTo-Json",
                8000);
            if (string.IsNullOrWhiteSpace(result)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(result);
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };

            foreach (var el in elements)
            {
                var info = new NetAdapterInfo
                {
                    Name = SafeJsonProp(el, "Name"),
                    ProductName = SafeJsonProp(el, "InterfaceDescription"),
                    MacAddress = SafeJsonProp(el, "MacAddress"),
                    DeviceID = SafeJsonProp(el, "DeviceID"),
                    DriverVersion = SafeJsonProp(el, "DriverVersion"),
                    DriverDate = SafeJsonProp(el, "DriverDate"),
                    Speed = SafeJsonPropUlong(el, "LinkSpeed"),
                    IsWireless = SafeJsonProp(el, "Name").Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase)
                        || SafeJsonProp(el, "InterfaceDescription").Contains("Wireless", StringComparison.OrdinalIgnoreCase),
                    IsEnabled = true,
                };
                _adapters.Add(info);
            }
        }
        catch { }
    }

    private void LoadPnPEntity(NetAdapterInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.PnpDeviceId)) return;
        string escapedId = info.PnpDeviceId.Replace("\\", "\\\\");
        using var searcher = new ManagementObjectSearcher(
            $"SELECT DriverVersion,DriverDate FROM Win32_PnPEntity WHERE DeviceID='{escapedId}'");
        foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
        {
            info.DriverVersion = SafeStr(obj, "DriverVersion");
            string rawDate = SafeStr(obj, "DriverDate");
            if (!string.IsNullOrWhiteSpace(rawDate) && rawDate.Length >= 8)
            {
                info.DriverDate = $"{rawDate.Substring(0,4)}-{rawDate.Substring(4,2)}-{rawDate.Substring(6,2)}";
            }
            break;
        }
    }

    private void LoadAdapterConfig(NetAdapterInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.DeviceID)) return;
        int idx = info.DeviceID.LastIndexOf('\\');
        string shortId = idx >= 0 ? info.DeviceID.Substring(idx + 1) : info.DeviceID;

        using var searcher = new ManagementObjectSearcher(
            $"SELECT * FROM Win32_NetworkAdapterConfiguration WHERE Index='{shortId}'");
        foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
        {
            info.IpAddresses = SafeStrArray(obj, "IPAddress");
            info.IpSubnets = SafeStrArray(obj, "IPSubnet");
            info.Gateways = SafeStrArray(obj, "DefaultIPGateway");
            info.DnsServers = SafeStrArray(obj, "DNSServerSearchOrder");
            info.DhcpServer = SafeStr(obj, "DHCPServer");
            try
            {
                var rawObtained = obj["DHCPLeaseObtained"]?.ToString();
                if (!string.IsNullOrWhiteSpace(rawObtained))
                {
                    info.DhcpLeaseObtained = ManagementDateTimeConverter.ToDateTime(rawObtained).ToString("yyyy-MM-dd HH:mm:ss");
                }
            }
            catch { }
            try
            {
                var rawExpires = obj["DHCPLeaseExpires"]?.ToString();
                if (!string.IsNullOrWhiteSpace(rawExpires))
                {
                    info.DhcpLeaseExpires = ManagementDateTimeConverter.ToDateTime(rawExpires).ToString("yyyy-MM-dd HH:mm:ss");
                }
            }
            catch { }
            break;
        }
    }

    // ====== Section 1: Load Selected Adapter ======
    private void LoadSelectedAdapter()
    {
        var a = _sel;
        if (a == null) return;

        BasicInfoCards.Children.Clear();
        AddInfoCard(BasicInfoCards, "名称", a.Name);
        AddInfoCard(BasicInfoCards, "制造商", !string.IsNullOrEmpty(a.Manufacturer) ? a.Manufacturer : "N/A");
        AddInfoCard(BasicInfoCards, "产品名", !string.IsNullOrEmpty(a.ProductName) ? a.ProductName : "N/A");
        AddInfoCard(BasicInfoCards, "适配器类型", !string.IsNullOrEmpty(a.AdapterType) ? a.AdapterType : "N/A");
        AddInfoCard(BasicInfoCards, "连接名", !string.IsNullOrEmpty(a.NetConnectionID) ? a.NetConnectionID : "N/A");
        AddInfoCard(BasicInfoCards, "MAC 地址", !string.IsNullOrEmpty(a.MacAddress) ? a.MacAddress : "N/A");
        AddInfoCard(BasicInfoCards, "设备ID", !string.IsNullOrEmpty(a.DeviceID) ? a.DeviceID : "N/A");
        AddInfoCard(BasicInfoCards, "协商速率", a.Speed > 0 ? FormatSpeedHuman(a.Speed) : "N/A");

        DriverInfoCards.Children.Clear();
        AddInfoCard(DriverInfoCards, "驱动版本", !string.IsNullOrEmpty(a.DriverVersion) ? a.DriverVersion : "N/A");
        AddInfoCard(DriverInfoCards, "驱动日期", !string.IsNullOrEmpty(a.DriverDate) ? a.DriverDate : "N/A");

        string ouiVendor = LookupOui(a.MacAddress);
        if (!string.IsNullOrEmpty(ouiVendor))
            AddInfoCard(DriverInfoCards, "网卡厂商(OUI)", ouiVendor);

        LoadPcieLink(a);
        LoadWiredAnalysis(a);
        if (a.IsWireless) LoadWirelessAnalysis(a);
        LoadIpLayer(a);
        InitTrafficCounters(a);
        Task.Run(() => LoadDeepDiagnosis(a));
        Task.Run(() => LoadPortSecurity(a));
    }

    private void LoadPcieLink(NetAdapterInfo a)
    {
        try
        {
            string name = a.Name.Replace("'", "''");
            string result = ExecPowerShell(
                $"Get-NetAdapterHardwareInfo -Name '{name}' | Select-Object BusType,MaxSpeed,CurrentLinkSpeed | ConvertTo-Json",
                8000);
            if (string.IsNullOrWhiteSpace(result)) { TxtPcieLink.Text = "N/A (非PCIe设备或无权限)"; return; }
            using var doc = System.Text.Json.JsonDocument.Parse(result);
            var el = doc.RootElement;

            var sb = new StringBuilder();
            sb.AppendLine($"总线类型: {SafeJsonProp(el, "BusType")}");
            sb.AppendLine($"最大速度: {SafeJsonProp(el, "MaxSpeed")}");
            sb.AppendLine($"当前链路速度: {SafeJsonProp(el, "CurrentLinkSpeed")}");
            TxtPcieLink.Text = sb.ToString();
        }
        catch { TxtPcieLink.Text = "N/A (查询失败)"; }
    }

    // ====== Section 2: Wired Analysis ======
    private void LoadWiredAnalysis(NetAdapterInfo a)
    {
        WiredInfoCards.Children.Clear();
        if (a.IsWireless)
        {
            AddInfoCard(WiredInfoCards, "状态", "无线适配器 - 有线分析不适用");
            return;
        }

        AddInfoCard(WiredInfoCards, "连接状态", "已连接");
        AddInfoCard(WiredInfoCards, "协商速率", a.Speed > 0 ? FormatSpeedHuman(a.Speed) : "N/A");

        try
        {
            string netName = a.NetConnectionID.Replace("'", "''");
            string duplex = ExecPowerShell(
                $"Get-NetAdapter -Name '{netName}' | Select-Object FullDuplex | ConvertTo-Json", 5000);
            if (!string.IsNullOrWhiteSpace(duplex))
            {
                using var d = System.Text.Json.JsonDocument.Parse(duplex);
                bool fullDub = d.RootElement.TryGetProperty("FullDuplex", out var fd) && fd.GetBoolean();
                AddInfoCard(WiredInfoCards, "双工模式", fullDub ? "全双工" : "半双工");
            }
        }
        catch { AddInfoCard(WiredInfoCards, "双工模式", "N/A"); }

        Task.Run(() => LoadSpeedAndErrors(a));
        Task.Run(() => LoadWiredAdvanced(a));
        Task.Run(() => LoadPowerMgmt(a));
    }

    private void LoadSpeedAndErrors(NetAdapterInfo a)
    {
        try
        {
            long recvErr = 0, outErr = 0;
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT PacketsReceivedErrors,PacketsOutboundErrors FROM Win32_PerfRawData_Tcpip_NetworkAdapter");
                foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
                {
                    string objName = obj["Name"]?.ToString() ?? "";
                    if (objName.Contains(a.Name.Split(' ')[0], StringComparison.OrdinalIgnoreCase))
                    {
                        recvErr = Convert.ToInt64(obj["PacketsReceivedErrors"] ?? 0L);
                        outErr = Convert.ToInt64(obj["PacketsOutboundErrors"] ?? 0L);
                        break;
                    }
                }
            }
            catch { }

            Dispatcher.Invoke(() =>
            {
                string status = recvErr + outErr == 0 ? "正常" : "存在错误，请检查网线质量";
                TxtWireErrors.Text = $"接收错误包: {recvErr:N0}\n发送错误包: {outErr:N0}\n状态: {status}";
            });
        }
        catch { }
    }

    private void LoadWiredAdvanced(NetAdapterInfo a)
    {
        try
        {
            string name = a.Name.Replace("'", "''");
            string result = ExecPowerShell(
                $"Get-NetAdapterAdvancedProperty -Name '{name}' | Where-Object {{$_.DisplayName -like '*Jumbo*' -or $_.DisplayName -like '*Flow Control*' -or $_.DisplayName -like '*Interrupt Moderation*' -or $_.DisplayName -like '*RSS*'}} | Select-Object DisplayName,DisplayValue,RegistryKeyword | Sort-Object DisplayName | ConvertTo-Json",
                8000);
            if (string.IsNullOrWhiteSpace(result)) { Dispatcher.Invoke(() => TxtWiredAdvanced.Text = "N/A"); return; }
            using var doc = System.Text.Json.JsonDocument.Parse(result);

            var sb = new StringBuilder();
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };

            foreach (var el in elements)
            {
                string dn = SafeJsonProp(el, "DisplayName");
                string dv = SafeJsonProp(el, "DisplayValue");
                if (!string.IsNullOrWhiteSpace(dn))
                    sb.AppendLine($"{dn,-35} = {dv}");
            }
            string text = sb.Length > 0 ? sb.ToString() : "N/A";
            Dispatcher.Invoke(() => TxtWiredAdvanced.Text = text);
        }
        catch { Dispatcher.Invoke(() => TxtWiredAdvanced.Text = "N/A (查询失败)"); }
    }

    private void LoadPowerMgmt(NetAdapterInfo a)
    {
        try
        {
            string name = a.Name.Replace("'", "''");
            string result = ExecPowerShell(
                $"Get-NetAdapterPowerManagement -Name '{name}' | Select-Object AllowComputerToTurnOffDevice,AllowDeviceToWakeHost,SelectiveSuspend | ConvertTo-Json",
                5000);
            if (string.IsNullOrWhiteSpace(result)) { Dispatcher.Invoke(() => TxtPowerMgmt.Text = "N/A"); return; }
            using var doc = System.Text.Json.JsonDocument.Parse(result);
            var el = doc.RootElement;

            var sb = new StringBuilder();
            sb.AppendLine($"允许计算机关闭此设备: {SafeJsonProp(el, "AllowComputerToTurnOffDevice")}");
            sb.AppendLine($"允许唤醒主机: {SafeJsonProp(el, "AllowDeviceToWakeHost")}");
            sb.AppendLine($"选择性挂起: {SafeJsonProp(el, "SelectiveSuspend")}");
            Dispatcher.Invoke(() => TxtPowerMgmt.Text = sb.ToString());
        }
        catch { Dispatcher.Invoke(() => TxtPowerMgmt.Text = "N/A (查询失败)"); }
    }

    // ====== Section 3: Wireless Analysis ======
    private void LoadWirelessAnalysis(NetAdapterInfo a)
    {
        WifiInfoCards.Children.Clear();

        try
        {
            string output = ExecCommand("netsh", "wlan show interfaces", 8000);
            if (!string.IsNullOrWhiteSpace(output))
            {
                ParseWlanInterfaces(output, a);
            }
        }
        catch { }

        Task.Run(LoadWifiScan);
        Task.Run(() => LoadWifiAdvanced(a));
    }

    private void ParseWlanInterfaces(string output, NetAdapterInfo a)
    {
        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        string ssid = "", bssid = "", radio = "", channel = "", signal = "", rxRate = "", txRate = "", band = "";

        foreach (var line in lines)
        {
            string l = line.Trim();
            int colon = l.IndexOf(':');
            if (colon < 0) continue;
            string key = l.Substring(0, colon).Trim();
            string val = l.Substring(colon + 1).Trim();

            switch (key)
            {
                case "SSID": ssid = val; break;
                case "BSSID": bssid = val; break;
                case "Radio type": radio = val; break;
                case "Channel": channel = val; break;
                case "Signal": signal = val; break;
                case "Receive rate (Mbps)": rxRate = val; break;
                case "Transmit rate (Mbps)": txRate = val; break;
                case "Band": band = val; break;
            }
        }

        int signalPercent = 0;
        if (!string.IsNullOrWhiteSpace(signal))
            int.TryParse(signal.Replace("%", ""), out signalPercent);

        Dispatcher.Invoke(() =>
        {
            WifiInfoCards.Children.Clear();
            AddInfoCard(WifiInfoCards, "SSID", !string.IsNullOrEmpty(ssid) ? ssid : "N/A");
            AddInfoCard(WifiInfoCards, "BSSID", !string.IsNullOrEmpty(bssid) ? bssid : "N/A");
            AddInfoCard(WifiInfoCards, "无线电类型", !string.IsNullOrEmpty(radio) ? radio : "N/A");
            AddInfoCard(WifiInfoCards, "信道", !string.IsNullOrEmpty(channel) ? channel : "N/A");
            AddInfoCard(WifiInfoCards, "信号强度", !string.IsNullOrEmpty(signal) ? signal : "N/A");
            AddInfoCard(WifiInfoCards, "频段", !string.IsNullOrEmpty(band) ? band : "N/A");
            AddInfoCard(WifiInfoCards, "接收速率", !string.IsNullOrEmpty(rxRate) ? $"{rxRate} Mbps" : "N/A");
            AddInfoCard(WifiInfoCards, "发送速率", !string.IsNullOrEmpty(txRate) ? $"{txRate} Mbps" : "N/A");

            string bssidOui = LookupOui(bssid);
            if (!string.IsNullOrEmpty(bssidOui))
                AddInfoCard(WifiInfoCards, "AP厂商(OUI)", bssidOui);

            var sb = new StringBuilder();
            sb.AppendLine($"信号强度: {signalPercent}%");
            if (signalPercent >= 80) sb.AppendLine("评级: 优秀 - 信号极佳");
            else if (signalPercent >= 60) sb.AppendLine("评级: 良好 - 信号正常");
            else if (signalPercent >= 40) sb.AppendLine("评级: 一般 - 信号偏弱");
            else sb.AppendLine("评级: 差 - 信号弱，建议靠近路由器");

            if (!string.IsNullOrEmpty(radio))
            {
                if (radio.Contains("802.11ax")) sb.AppendLine("协议: Wi-Fi 6 - 最新技术");
                else if (radio.Contains("802.11ac")) sb.AppendLine("协议: Wi-Fi 5 - 主流技术");
                else if (radio.Contains("802.11n")) sb.AppendLine("协议: Wi-Fi 4 - 较旧技术");
                else if (radio.Contains("802.11g")) sb.AppendLine("协议: 802.11g - 过时技术");
            }
            TxtWifiQuality.Text = sb.ToString();
        });
    }

    private void LoadWifiScan()
    {
        try
        {
            string output = ExecCommand("netsh", "wlan show networks mode=bssid", 10000);
            Dispatcher.Invoke(() =>
            {
                if (string.IsNullOrWhiteSpace(output))
                {
                    TxtWifiScan.Text = "扫描失败或无Wi-Fi适配器";
                    return;
                }

                var sb = new StringBuilder();
                var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                string curSsid = "";
                var channels = new Dictionary<int, int>();

                foreach (var line in lines)
                {
                    string l = line.Trim();
                    if (l.StartsWith("SSID"))
                    {
                        int idx = l.IndexOf(':');
                        curSsid = idx >= 0 ? l.Substring(idx + 1).Trim() : l;
                        sb.AppendLine($"--- {curSsid} ---");
                    }
                    else if (l.StartsWith("BSSID"))
                    {
                        int idx = l.IndexOf(':');
                        string mac = idx >= 0 ? l.Substring(idx + 1).Trim() : "";
                        string oui = LookupOui(mac);
                        sb.AppendLine($"  BSSID: {mac}  ({oui})");
                    }
                    else if (l.StartsWith("Signal"))
                    {
                        int idx = l.IndexOf(':');
                        sb.AppendLine($"  信号: {l.Substring(idx + 1).Trim()}");
                    }
                    else if (l.StartsWith("Channel"))
                    {
                        int idx = l.IndexOf(':');
                        string chStr = l.Substring(idx + 1).Trim();
                        sb.AppendLine($"  信道: {chStr}");
                        if (int.TryParse(chStr, out int ch))
                            channels[ch] = channels.GetValueOrDefault(ch) + 1;
                    }
                    else if (l.StartsWith("Radio type"))
                    {
                        int idx = l.IndexOf(':');
                        sb.AppendLine($"  类型: {l.Substring(idx + 1).Trim()}");
                    }
                    else if (l.StartsWith("Band"))
                    {
                        int idx = l.IndexOf(':');
                        sb.AppendLine($"  频段: {l.Substring(idx + 1).Trim()}");
                    }
                }

                sb.AppendLine();
                sb.AppendLine("=== 信道拥挤度 ===");
                foreach (var kv in channels.OrderByDescending(kv => kv.Value))
                {
                    string tag = kv.Value >= 4 ? "[拥挤!]" : kv.Value >= 2 ? "[偏多]" : "[良好]";
                    sb.AppendLine($"  信道 {kv.Key}: {kv.Value} 个网络{tag}");
                }

                TxtWifiScan.Text = sb.ToString();
            });
        }
        catch { Dispatcher.Invoke(() => TxtWifiScan.Text = "扫描异常"); }
    }

    private void LoadWifiAdvanced(NetAdapterInfo a)
    {
        var sb = new StringBuilder();
        try
        {
            string name = a.Name.Replace("'", "''");
            string advanced = ExecPowerShell(
                $"Get-NetAdapterAdvancedProperty -Name '{name}' | Where-Object {{$_.DisplayName -like '*FIPS*' -or $_.DisplayName -like '*802.11w*' -or $_.DisplayName -like '*PMF*'}} | Select-Object DisplayName,DisplayValue | Sort-Object DisplayName | ConvertTo-Json",
                5000);
            sb.AppendLine("--- 高级安全参数 ---");
            if (!string.IsNullOrWhiteSpace(advanced) && advanced != "null")
            {
                using var doc = System.Text.Json.JsonDocument.Parse(advanced);
                var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? doc.RootElement.EnumerateArray().ToArray()
                    : new[] { doc.RootElement };
                foreach (var el in elements)
                    sb.AppendLine($"  {SafeJsonProp(el, "DisplayName")}: {SafeJsonProp(el, "DisplayValue")}");
            }
            else sb.AppendLine("  N/A");

            sb.AppendLine();
            sb.AppendLine("--- Wi-Fi Direct ---");
            string wfdResult = ExecPowerShell(
                $"Get-NetAdapter -Name '{name}' | Select-Object Wi-FiDirectSupported,Wi-FiDirectConnected | ConvertTo-Json",
                5000);
            if (!string.IsNullOrWhiteSpace(wfdResult) && wfdResult != "null")
            {
                using var doc = System.Text.Json.JsonDocument.Parse(wfdResult);
                var el = doc.RootElement;
                sb.AppendLine($"  Wi-Fi Direct 支持: {SafeJsonProp(el, "Wi-FiDirectSupported")}");
                sb.AppendLine($"  Wi-Fi Direct 已连接: {SafeJsonProp(el, "Wi-FiDirectConnected")}");
            }
            else sb.AppendLine("  N/A");
        }
        catch { sb.AppendLine("查询失败"); }

        Dispatcher.Invoke(() => TxtWifiAdvanced.Text = sb.ToString());
    }

    // ====== Section 4: IP Layer ======
    private void LoadIpLayer(NetAdapterInfo a)
    {
        IpInfoCards.Children.Clear();

        if (a.IpAddresses.Length > 0)
            AddInfoCard(IpInfoCards, "IP 地址", string.Join(", ", a.IpAddresses));
        else
            AddInfoCard(IpInfoCards, "IP 地址", "N/A");

        if (a.IpSubnets.Length > 0)
            AddInfoCard(IpInfoCards, "子网掩码", string.Join(", ", a.IpSubnets));
        if (a.Gateways.Length > 0)
            AddInfoCard(IpInfoCards, "默认网关", string.Join(", ", a.Gateways));
        if (a.DnsServers.Length > 0)
            AddInfoCard(IpInfoCards, "DNS 服务器", string.Join(", ", a.DnsServers));

        AddInfoCard(IpInfoCards, "DHCP 服务器", !string.IsNullOrEmpty(a.DhcpServer) ? a.DhcpServer : "N/A");
        AddInfoCard(IpInfoCards, "DHCP 获取时间", !string.IsNullOrEmpty(a.DhcpLeaseObtained) ? a.DhcpLeaseObtained : "N/A");
        AddInfoCard(IpInfoCards, "DHCP 到期时间", !string.IsNullOrEmpty(a.DhcpLeaseExpires) ? a.DhcpLeaseExpires : "N/A");

        try { AddInfoCard(IpInfoCards, "主机名", Dns.GetHostName()); }
        catch { AddInfoCard(IpInfoCards, "主机名", "N/A"); }

        Task.Run(LoadDnsSpeed);
        Task.Run(LoadArpTable);
        Task.Run(LoadRouteTable);
        Task.Run(LoadNetConnectionProfile);
    }

    private void LoadDnsSpeed()
    {
        var sb = new StringBuilder();
        foreach (var dns in new[] { "8.8.8.8", "114.114.114.114", "223.5.5.5" })
        {
            try
            {
                var ping = new Ping();
                var reply = ping.Send(dns, 1000);
                if (reply.Status == IPStatus.Success)
                    sb.AppendLine($"{dns}: {reply.RoundtripTime}ms");
                else
                    sb.AppendLine($"{dns}: {reply.Status}");
            }
            catch { sb.AppendLine($"{dns}: 失败"); }
        }
        Dispatcher.Invoke(() => TxtDnsSpeed.Text = sb.Length > 0 ? sb.ToString() : "N/A");
    }

    private void LoadArpTable()
    {
        try
        {
            string output = ExecPowerShell(
                "Get-NetNeighbor -AddressFamily IPv4 | Where-Object {$_.State -ne 'Permanent'} | Select-Object IPAddress,LinkLayerAddress,State | Sort-Object IPAddress | Select-Object -First 30 | ConvertTo-Json",
                8000);
            if (string.IsNullOrWhiteSpace(output)) { Dispatcher.Invoke(() => TxtArpTable.Text = "N/A"); return; }
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };

            var sb = new StringBuilder();
            sb.AppendLine($"{"IP",-18} {"MAC",-20} {"状态"}");
            sb.AppendLine(new string('-', 55));
            foreach (var el in elements)
            {
                string ip = SafeJsonProp(el, "IPAddress");
                string mac = SafeJsonProp(el, "LinkLayerAddress");
                string state = SafeJsonProp(el, "State");
                if (!string.IsNullOrWhiteSpace(ip))
                    sb.AppendLine($"{ip,-18} {mac,-20} {state}");
            }
            Dispatcher.Invoke(() => TxtArpTable.Text = sb.ToString());
        }
        catch { Dispatcher.Invoke(() => TxtArpTable.Text = "N/A (查询失败)"); }
    }

    private void LoadRouteTable()
    {
        try
        {
            string output = ExecPowerShell(
                "Get-NetRoute -AddressFamily IPv4 | Select-Object DestinationPrefix,NextHop,InterfaceAlias,RouteMetric | Sort-Object RouteMetric | Select-Object -First 20 | ConvertTo-Json",
                8000);
            if (string.IsNullOrWhiteSpace(output)) { Dispatcher.Invoke(() => TxtRouteTable.Text = "N/A"); return; }
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };

            var sb = new StringBuilder();
            sb.AppendLine($"{"目标",-22} {"下一跳",-18} {"接口",-18} {"跃点"}");
            sb.AppendLine(new string('-', 70));
            foreach (var el in elements)
                sb.AppendLine($"{SafeJsonProp(el, "DestinationPrefix"),-22} {SafeJsonProp(el, "NextHop"),-18} {Truncate(SafeJsonProp(el, "InterfaceAlias"), 16),-18} {SafeJsonProp(el, "RouteMetric")}");
            Dispatcher.Invoke(() => TxtRouteTable.Text = sb.ToString());
        }
        catch { Dispatcher.Invoke(() => TxtRouteTable.Text = "N/A (查询失败)"); }
    }

    private void LoadNetConnectionProfile()
    {
        try
        {
            string output = ExecPowerShell(
                "Get-NetConnectionProfile | Select-Object Name,InterfaceAlias,NetworkCategory | ConvertTo-Json",
                5000);
            if (string.IsNullOrWhiteSpace(output)) { Dispatcher.Invoke(() => TxtNetProfile.Text = "N/A"); return; }
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };

            var sb = new StringBuilder();
            foreach (var el in elements)
                sb.AppendLine($"{SafeJsonProp(el, "Name")} | {SafeJsonProp(el, "InterfaceAlias")} | {SafeJsonProp(el, "NetworkCategory")}");
            Dispatcher.Invoke(() => TxtNetProfile.Text = sb.Length > 0 ? sb.ToString() : "N/A");
        }
        catch { Dispatcher.Invoke(() => TxtNetProfile.Text = "N/A (查询失败)"); }
    }

    // ====== Section 5: Real-time Traffic ======
    private void InitTrafficCounters(NetAdapterInfo a)
    {
        try
        {
            _bytesSentCounter?.Dispose();
            _bytesRecvCounter?.Dispose();

            string instance = FindNetworkPerfInstance(a.Name);
            if (!string.IsNullOrEmpty(instance))
            {
                _bytesSentCounter = SafeCreatePerfCounter("Network Interface", "Bytes Sent/sec", instance);
                _bytesRecvCounter = SafeCreatePerfCounter("Network Interface", "Bytes Received/sec", instance);
                _bytesSentCounter?.NextValue();
                _bytesRecvCounter?.NextValue();
            }

            _tcpRetransCounter?.Dispose();
            _tcpRetransCounter = SafeCreatePerfCounter("TCPv4", "Segments Retransmitted/sec", null);
            _tcpRetransCounter?.NextValue();
        }
        catch { }
    }

    private static string FindNetworkPerfInstance(string adapterName)
    {
        try
        {
            var cat = new PerformanceCounterCategory("Network Interface");
            foreach (var inst in cat.GetInstanceNames())
            {
                if (adapterName.Length > 3 && inst.Contains(adapterName.Substring(0, Math.Min(adapterName.Length, 8)), StringComparison.OrdinalIgnoreCase))
                    return inst;
            }
        }
        catch { }
        return "";
    }

    private static PerformanceCounter? SafeCreatePerfCounter(string category, string counter, string? instance)
    {
        try
        {
            return string.IsNullOrEmpty(instance)
                ? new PerformanceCounter(category, counter)
                : new PerformanceCounter(category, counter, instance);
        }
        catch { return null; }
    }

    private void UpdateRealtimeTraffic()
    {
        double sentBps = 0, recvBps = 0;
        try { sentBps = Math.Max(0, _bytesSentCounter?.NextValue() ?? 0); } catch { }
        try { recvBps = Math.Max(0, _bytesRecvCounter?.NextValue() ?? 0); } catch { }

        _totalUp24h += (long)(sentBps * 1);
        _totalDown24h += (long)(recvBps * 1);

        TxtDownSpeed.Text = FormatSpeed(recvBps);
        TxtUpSpeed.Text = FormatSpeed(sentBps);
        TxtTotalDown24h.Text = FormatBytes(_totalDown24h);
        TxtTotalUp24h.Text = FormatBytes(_totalUp24h);

        try
        {
            double retrans = _tcpRetransCounter?.NextValue() ?? 0;
            TxtTcpRetrans.Text = $"{retrans:F1}";
        }
        catch { TxtTcpRetrans.Text = "N/A"; }

        _sentHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = sentBps });
        _recvHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = recvBps });
        while (_sentHistory.Count > 600) _sentHistory.Dequeue();
        while (_recvHistory.Count > 600) _recvHistory.Dequeue();
    }

    private void UpdateRealtimePing()
    {
        try
        {
            var ping = new Ping();
            var reply = ping.Send("223.5.5.5", 500);
            if (reply.Status == IPStatus.Success)
            {
                _lastPingLatency = reply.RoundtripTime;
                _pingTotalCount++;
            }
            else
            {
                _pingLossCount++;
                _pingTotalCount++;
            }

            TxtLiveLatency.Text = $"{_lastPingLatency}ms";
        }
        catch
        {
            _pingLossCount++;
            _pingTotalCount++;
        }
    }

    private void UpdateConnectionCounts()
    {
        try
        {
            string tcpCount = ExecPowerShell("(Get-NetTCPConnection | Measure-Object).Count", 5000)?.Trim();
            string udpCount = ExecPowerShell("(Get-NetUDPEndpoint | Measure-Object).Count", 5000)?.Trim();

            Dispatcher.Invoke(() =>
            {
                if (!string.IsNullOrWhiteSpace(tcpCount)) TxtTcpConns.Text = tcpCount;
                if (!string.IsNullOrWhiteSpace(udpCount)) TxtUdpEndpoints.Text = udpCount;
            });
        }
        catch { }
    }

    private void UpdateAppConnections()
    {
        try
        {
            string output = ExecPowerShell(
                "Get-NetTCPConnection | Group-Object OwningProcess | Sort-Object Count -Descending | Select-Object -First 10 Count,Name | ForEach-Object { $proc = Get-Process -Id $_.Name -ErrorAction SilentlyContinue; [PSCustomObject]@{ProcessName=$proc.ProcessName; PID=$_.Name; Connections=$_.Count} } | ConvertTo-Json",
                8000);
            if (string.IsNullOrWhiteSpace(output)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };

            var sb = new StringBuilder();
            sb.AppendLine($"{"进程名",-25} {"PID",-8} {"连接数"}");
            sb.AppendLine(new string('-', 45));
            foreach (var el in elements)
            {
                sb.AppendLine($"{Truncate(SafeJsonProp(el, "ProcessName"), 23),-25} {Truncate(SafeJsonProp(el, "PID"), 6),-8} {SafeJsonProp(el, "Connections")}");
            }
            Dispatcher.Invoke(() => TxtAppConns.Text = sb.Length > 0 ? sb.ToString() : "N/A");
        }
        catch { }
    }

    private void DrawTrafficChart()
    {
        TrafficChart.Children.Clear();
        double w = TrafficChart.ActualWidth, h = TrafficChart.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double margin = 35, topMargin = 10, bottomMargin = 20;
        double chartW = w - margin - 8, chartH = h - topMargin - bottomMargin;

        double maxVal = 1;
        foreach (var p in _sentHistory) maxVal = Math.Max(maxVal, p.Value);
        foreach (var p in _recvHistory) maxVal = Math.Max(maxVal, p.Value);
        maxVal = Math.Max(maxVal, 1);

        DrawTrafficSeries(_recvHistory, Color.FromRgb(0x89, 0xB4, 0xFA), margin, topMargin, chartW, chartH, maxVal);
        DrawTrafficSeries(_sentHistory, Color.FromRgb(0xF3, 0x8B, 0xA8), margin, topMargin, chartW, chartH, maxVal);

        for (int i = 0; i <= 4; i++)
        {
            double y = topMargin + chartH * i / 4;
            TrafficChart.Children.Add(new Line
            {
                X1 = margin, Y1 = y, X2 = margin + chartW, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)),
                StrokeThickness = 0.5
            });
        }

        string unit = maxVal > 100_000_000 ? "MB/s" : maxVal > 100_000 ? "KB/s" : "B/s";
        double scale = maxVal > 100_000_000 ? 1_000_000.0 : maxVal > 100_000 ? 1000.0 : 1.0;
        TrafficChart.Children.Add(new TextBlock
        {
            Text = $"{unit} | 蓝:下载 红:上传",
            FontSize = 8, FontFamily = new FontFamily("Consolas"),
            Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)),
            Margin = new Thickness(margin, 2, 0, 0)
        });
    }

    private void DrawTrafficSeries(Queue<RealTimePoint> queue, Color color, double margin,
        double topMargin, double chartW, double chartH, double maxVal)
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
            double x = margin + chartW * i / 600;
            double y = topMargin + chartH * (1 - Math.Min(points[i].Value / maxVal, 1));
            poly.Points.Add(new Point(x, y));
        }
        TrafficChart.Children.Add(poly);
    }

    private async void TrafficAccumulatorLoop()
    {
        while (true)
        {
            await Task.Delay(10000);
            if (_totalDown24h > long.MaxValue / 2)
                _totalDown24h = long.MaxValue / 4;
            if (_totalUp24h > long.MaxValue / 2)
                _totalUp24h = long.MaxValue / 4;
        }
    }

    // ====== Section 6: Deep Diagnosis ======
    private void LoadDeepDiagnosis(NetAdapterInfo a)
    {
        LoadDpcLatency();
        LoadRssInfo(a);
        LoadBufferInfo(a);
        LoadTcpGlobal();
        LoadWinsockLsp();
        LoadHostsFile();
        LoadProxySettings();
        LoadVpnStatus();
    }

    private void LoadDpcLatency()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT PercentDPCTime FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'");
            double totalDpc = 0;
            int count = 0;
            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                totalDpc += Convert.ToDouble(obj["PercentDPCTime"] ?? 0);
                count++;
            }

            double avgDpc = count > 0 ? totalDpc / count : 0;
            string status = avgDpc > 10 ? "过高 (可能影响网络性能)" : avgDpc > 3 ? "偏高" : "正常";
            Dispatcher.Invoke(() => TxtDpcLatency.Text = $"{avgDpc:F2}%  -  {status}\n提示: 使用LatencyMon可获得精确DPC延迟");
        }
        catch { Dispatcher.Invoke(() => TxtDpcLatency.Text = "N/A"); }
    }

    private void LoadRssInfo(NetAdapterInfo a)
    {
        try
        {
            string name = a.Name.Replace("'", "''");
            string rssResult = ExecPowerShell(
                $"Get-NetAdapterAdvancedProperty -Name '{name}' | Where-Object {{$_.DisplayName -like '*RSS*'}} | Select-Object DisplayName,DisplayValue | ConvertTo-Json", 5000);
            Dispatcher.Invoke(() => TxtRssInfo.Text = !string.IsNullOrWhiteSpace(rssResult) && rssResult != "null"
                ? ParseAdvancedProps(rssResult) : "N/A");
        }
        catch { Dispatcher.Invoke(() => TxtRssInfo.Text = "N/A"); }
    }

    private void LoadBufferInfo(NetAdapterInfo a)
    {
        try
        {
            string name = a.Name.Replace("'", "''");
            string bufResult = ExecPowerShell(
                $"Get-NetAdapterAdvancedProperty -Name '{name}' | Where-Object {{$_.RegistryKeyword -like '*ReceiveBuffers*' -or $_.RegistryKeyword -like '*TransmitBuffers*'}} | Select-Object DisplayName,DisplayValue | ConvertTo-Json", 5000);
            Dispatcher.Invoke(() => TxtBufferInfo.Text = !string.IsNullOrWhiteSpace(bufResult) && bufResult != "null"
                ? ParseAdvancedProps(bufResult) : "N/A");
        }
        catch { Dispatcher.Invoke(() => TxtBufferInfo.Text = "N/A"); }
    }

    private void LoadTcpGlobal()
    {
        try
        {
            string output = ExecPowerShell(
                "Get-NetTCPSetting | Select-Object AutoTuningLevelLocal,Chimney,Timestamps,CongestionProvider,InitialCongestionWindowMss | ConvertTo-Json", 5000);
            if (string.IsNullOrWhiteSpace(output)) { Dispatcher.Invoke(() => TxtTcpGlobal.Text = "N/A"); return; }
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var el = doc.RootElement;

            var sb = new StringBuilder();
            sb.AppendLine($"自动调谐级别: {SafeJsonProp(el, "AutoTuningLevelLocal")}");
            sb.AppendLine($"Chimney卸载: {SafeJsonProp(el, "Chimney")}");
            sb.AppendLine($"时间戳: {SafeJsonProp(el, "Timestamps")}");
            sb.AppendLine($"拥塞算法: {SafeJsonProp(el, "CongestionProvider")}");
            sb.AppendLine($"初始拥塞窗口: {SafeJsonProp(el, "InitialCongestionWindowMss")}");
            Dispatcher.Invoke(() => TxtTcpGlobal.Text = sb.ToString());
        }
        catch { Dispatcher.Invoke(() => TxtTcpGlobal.Text = "N/A"); }
    }

    private void LoadWinsockLsp()
    {
        try
        {
            string output = ExecCommand("netsh", "winsock show catalog", 8000);
            Dispatcher.Invoke(() =>
            {
                if (string.IsNullOrWhiteSpace(output)) { TxtWinsockLsp.Text = "N/A"; return; }
                var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var sb = new StringBuilder();
                bool inLsp = false;
                int lspCount = 0;
                foreach (var line in lines)
                {
                    if (line.Contains("LSP") || line.Contains("Layered Service Provider"))
                        inLsp = true;
                    if (inLsp && lspCount < 30)
                    {
                        sb.AppendLine(line.Trim());
                        lspCount++;
                    }
                    if (line.Contains("Namespace") && !line.Contains("LSP"))
                        inLsp = false;
                }
                TxtWinsockLsp.Text = sb.Length > 0 ? sb.ToString() : "无异常LSP";
            });
        }
        catch { Dispatcher.Invoke(() => TxtWinsockLsp.Text = "N/A"); }
    }

    private void LoadHostsFile()
    {
        try
        {
            string hostsPath = @"C:\Windows\System32\drivers\etc\hosts";
            if (File.Exists(hostsPath))
            {
                var lines = File.ReadAllLines(hostsPath);
                var sb = new StringBuilder();
                int anomalyCount = 0;
                foreach (var line in lines)
                {
                    string trimmed = line.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed)) continue;
                    if (trimmed.StartsWith("#"))
                    {
                        sb.AppendLine($"[注释] {trimmed}");
                    }
                    else
                    {
                        anomalyCount++;
                        sb.AppendLine($"[条目] {trimmed}");
                    }
                }
                if (anomalyCount == 0)
                    sb.AppendLine("\n未发现非注释的Hosts条目，状态正常。");
                Dispatcher.Invoke(() => TxtHosts.Text = sb.ToString());
            }
            else
            {
                Dispatcher.Invoke(() => TxtHosts.Text = "Hosts文件不存在");
            }
        }
        catch { Dispatcher.Invoke(() => TxtHosts.Text = "读取Hosts失败 (权限不足?)"); }
    }

    private void LoadProxySettings()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if (key == null) { Dispatcher.Invoke(() => TxtProxy.Text = "N/A"); return; }

            int proxyEnable = (int)(key.GetValue("ProxyEnable") ?? 0);
            string proxyServer = key.GetValue("ProxyServer")?.ToString() ?? "";
            string autoConfigUrl = key.GetValue("AutoConfigURL")?.ToString() ?? "";

            var sb = new StringBuilder();
            sb.AppendLine($"代理启用: {(proxyEnable != 0 ? "是" : "否")}");
            if (!string.IsNullOrWhiteSpace(proxyServer))
                sb.AppendLine($"代理服务器: {proxyServer}");
            if (!string.IsNullOrWhiteSpace(autoConfigUrl))
                sb.AppendLine($"自动配置URL: {autoConfigUrl}");
            if (proxyEnable == 0 && string.IsNullOrWhiteSpace(proxyServer))
                sb.AppendLine("状态: 无代理(直连)");
            Dispatcher.Invoke(() => TxtProxy.Text = sb.ToString());
        }
        catch { Dispatcher.Invoke(() => TxtProxy.Text = "N/A"); }
    }

    private void LoadVpnStatus()
    {
        try
        {
            string output = ExecPowerShell(
                "Get-VpnConnection | Select-Object Name,ServerAddress,ConnectionStatus | ConvertTo-Json", 5000);
            Dispatcher.Invoke(() =>
            {
                if (string.IsNullOrWhiteSpace(output) || output == "[]" || output == "null")
                {
                    TxtVpnStatus.Text = "未配置VPN连接";
                    return;
                }
                using var doc = System.Text.Json.JsonDocument.Parse(output);
                var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? doc.RootElement.EnumerateArray().ToArray()
                    : new[] { doc.RootElement };
                var sb = new StringBuilder();
                foreach (var el in elements)
                    sb.AppendLine($"{SafeJsonProp(el, "Name")}: {SafeJsonProp(el, "ServerAddress")} [{SafeJsonProp(el, "ConnectionStatus")}]");
                TxtVpnStatus.Text = sb.ToString();
            });
        }
        catch { Dispatcher.Invoke(() => TxtVpnStatus.Text = "N/A"); }
    }

    // ====== Section 7: Port Security ======
    private void LoadPortSecurity(NetAdapterInfo a)
    {
        LoadListenPorts();
        LoadEstablishedConnections();
        UpdateDangerPorts();
        LoadUpnp();
    }

    private void LoadListenPorts()
    {
        try
        {
            string output = ExecPowerShell(
                "Get-NetTCPConnection -State Listen | Select-Object LocalAddress,LocalPort,OwningProcess | Sort-Object LocalPort | ConvertTo-Json",
                8000);
            if (string.IsNullOrWhiteSpace(output) || output == "null")
            { Dispatcher.Invoke(() => TxtListenPorts.Text = "N/A"); return; }
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };

            var sb = new StringBuilder();
            sb.AppendLine($"{"本地地址",-20} {"端口",-8} {"进程ID"}");
            sb.AppendLine(new string('-', 40));
            foreach (var el in elements)
            {
                string addr = SafeJsonProp(el, "LocalAddress");
                string port = SafeJsonProp(el, "LocalPort");
                string pid = SafeJsonProp(el, "OwningProcess");
                string procName = "";

                if (int.TryParse(pid, out int ipid))
                {
                    try { procName = Process.GetProcessById(ipid).ProcessName; }
                    catch { procName = "?"; }
                }

                string prefix = "";
                if (port is "445" or "135" or "139" or "3389")
                    prefix = "[!] ";

                sb.AppendLine($"{prefix}{addr,-20} {port,-8} {pid} ({procName})");
                if (sb.Length > 4000) break;
            }
            Dispatcher.Invoke(() => TxtListenPorts.Text = sb.ToString());
        }
        catch { Dispatcher.Invoke(() => TxtListenPorts.Text = "N/A (查询失败)"); }
    }

    private void LoadEstablishedConnections()
    {
        try
        {
            string output = ExecPowerShell(
                "Get-NetTCPConnection | Where-Object {$_.State -eq 'Established'} | Select-Object RemoteAddress,RemotePort,OwningProcess | Sort-Object RemoteAddress | Select-Object -First 20 | ConvertTo-Json",
                8000);
            if (string.IsNullOrWhiteSpace(output) || output == "null")
            { Dispatcher.Invoke(() => TxtEstablished.Text = "N/A"); return; }
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };

            var sb = new StringBuilder();
            sb.AppendLine($"{"远程地址",-22} {"端口",-8} {"归属地",-12} {"进程ID"}");
            sb.AppendLine(new string('-', 55));
            foreach (var el in elements)
            {
                string addr = SafeJsonProp(el, "RemoteAddress");
                string port = SafeJsonProp(el, "RemotePort");
                string pid = SafeJsonProp(el, "OwningProcess");
                string location = ClassifyIpLocation(addr);

                string procName = "";
                if (int.TryParse(pid, out int ipid))
                {
                    try { procName = Process.GetProcessById(ipid).ProcessName; }
                    catch { procName = "?"; }
                }
                sb.AppendLine($"{addr,-22} {port,-8} {location,-12} {pid} ({procName})");
            }
            Dispatcher.Invoke(() => TxtEstablished.Text = sb.ToString());
        }
        catch { Dispatcher.Invoke(() => TxtEstablished.Text = "N/A (查询失败)"); }
    }

    private void UpdateDangerPorts()
    {
        try
        {
            string output = ExecPowerShell(
                "Get-NetTCPConnection -State Listen | Where-Object {$_.LocalPort -in @(445,135,139,3389)} | Select-Object LocalPort,OwningProcess | ConvertTo-Json",
                5000);
            var sb = new StringBuilder();
            int dangerCount = 0;
            if (!string.IsNullOrWhiteSpace(output) && output != "null" && output != "[]")
            {
                using var doc = System.Text.Json.JsonDocument.Parse(output);
                var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? doc.RootElement.EnumerateArray().ToArray()
                    : new[] { doc.RootElement };

                foreach (var el in elements)
                {
                    string port = SafeJsonProp(el, "LocalPort");
                    string risk = port switch
                    {
                        "445" => "SMB - 勒索软件攻击常用端口",
                        "135" => "RPC - 蠕虫攻击常用端口",
                        "139" => "NetBIOS - 信息泄露风险",
                        "3389" => "RDP - 远程桌面暴力破解风险",
                        _ => ""
                    };
                    sb.AppendLine($"[危险] 端口 {port} 正在监听 - {risk}");
                    dangerCount++;
                }
            }

            _cachedDangerPortCount = dangerCount;
            Dispatcher.Invoke(() =>
            {
                if (dangerCount == 0)
                {
                    TxtDangerPorts.Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1));
                    TxtDangerPorts.Text = "未发现常见危险端口在监听。系统处于安全状态。";
                }
                else
                {
                    TxtDangerPorts.Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8));
                    TxtDangerPorts.Text = sb.ToString();
                }
            });
        }
        catch { Dispatcher.Invoke(() => TxtDangerPorts.Text = "N/A"); }
    }

    private void LoadUpnp()
    {
        try
        {
            string output = ExecPowerShell("Get-NetNatStaticMapping | ConvertTo-Json", 5000);
            Dispatcher.Invoke(() =>
            {
                if (string.IsNullOrWhiteSpace(output) || output == "[]" || output == "null")
                {
                    TxtUpnp.Text = "未发现UPnP/NAT静态映射\n\n提示: UPnP可能增加安全风险，如无必要建议在路由器上禁用。";
                    return;
                }
                TxtUpnp.Text = output;
            });
        }
        catch { Dispatcher.Invoke(() => TxtUpnp.Text = "N/A (查询失败)"); }
    }

    // ====== Section 8: Quality Score ======
    private void UpdateQualityScore()
    {
        int latencyScore = _lastPingLatency < 10 ? 30 : _lastPingLatency < 30 ? 25 : _lastPingLatency < 100 ? 15 : _lastPingLatency < 200 ? 8 : 0;
        double lossRate = _pingTotalCount > 0 ? (double)_pingLossCount / _pingTotalCount * 100 : 0;
        int stabilityScore = lossRate == 0 ? 25 : lossRate < 1 ? 20 : lossRate < 3 ? 10 : lossRate < 5 ? 5 : 0;

        int signalScore = 20;
        if (_sel?.IsWireless == true)
        {
            signalScore = 15;
        }

        ulong speed = _sel?.Speed ?? 0;
        int bandwidthScore = speed > 500_000_000 ? 15 : speed > 100_000_000 ? 12 : speed > 50_000_000 ? 8 : speed > 10_000_000 ? 4 : 0;

        int securityScore = 10 - (_cachedDangerPortCount > 0 ? 5 : 0) - (_hasSuspiciousConn ? 3 : 0);
        securityScore = Math.Max(0, securityScore);

        int total = latencyScore + stabilityScore + signalScore + bandwidthScore + securityScore;
        string grade = total >= 85 ? "优秀" : total >= 70 ? "良好" : total >= 50 ? "一般" : "较差";

        Dispatcher.Invoke(() =>
        {
            TxtLatencyScore.Text = $"{latencyScore}";
            TxtStabilityScore.Text = $"{stabilityScore}";
            TxtSignalScore.Text = $"{signalScore}";
            TxtBandwidthScore.Text = $"{bandwidthScore}";
            TxtSecurityScore.Text = $"{securityScore}";
            TxtQualityScore.Text = $"{total}";
            TxtQualityGrade.Text = grade;
            TxtQualityScore.Foreground = total >= 70
                ? new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1))
                : total >= 50
                    ? new SolidColorBrush(Color.FromRgb(0xF9, 0xE2, 0xAF))
                    : new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8));
        });
    }

    // ====== Section 9: Fault Diagnosis ======
    private void BtnDiagOffline_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 无法上网 诊断 ===");
        sb.AppendLine();

        bool linkUp = false;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT NetConnectionStatus FROM Win32_NetworkAdapter WHERE NetEnabled=True");
            foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
            {
                if (Convert.ToInt32(obj["NetConnectionStatus"] ?? 0) == 2)
                { linkUp = true; break; }
            }
        }
        catch { }
        sb.AppendLine($"[{(linkUp ? "正常" : "异常")}] 物理连接: {(linkUp ? "已连接" : "未连接 - 检查网线/Wi-Fi是否断开")}");

        bool hasIp = _sel != null && _sel.IpAddresses.Length > 0 &&
            !string.IsNullOrWhiteSpace(_sel.IpAddresses[0]) &&
            !_sel.IpAddresses[0].StartsWith("169.254");
        sb.AppendLine($"[{(hasIp ? "正常" : "异常")}] IP地址: {(hasIp ? _sel?.IpAddresses[0] : "未获取到有效IP - 可能是DHCP失败，检查路由器")}");

        string gwStatus = "N/A";
        if (_sel != null && _sel.Gateways.Length > 0)
        {
            try
            {
                var ping = new Ping();
                var reply = ping.Send(_sel.Gateways[0], 1000);
                gwStatus = reply.Status == IPStatus.Success ? $"可达 ({reply.RoundtripTime}ms)" : $"不可达({reply.Status})";
            }
            catch { gwStatus = "Ping失败"; }
        }
        string gwTag = gwStatus.Contains("可达") ? "正常" : "异常";
        sb.AppendLine($"[{gwTag}] 网关: {gwStatus} - {(gwTag == "异常" ? "检查路由器是否工作正常" : "")}");

        string dnsStatus = "N/A";
        if (_sel != null && _sel.DnsServers.Length > 0)
        {
            try
            {
                var ping = new Ping();
                var reply = ping.Send(_sel.DnsServers[0], 1000);
                dnsStatus = reply.Status == IPStatus.Success ? $"可达 ({reply.RoundtripTime}ms)" : $"不可达({reply.Status})";
            }
            catch { dnsStatus = "Ping失败"; }
        }
        string dnsTag = dnsStatus.Contains("可达") ? "正常" : "异常";
        sb.AppendLine($"[{dnsTag}] DNS: {dnsStatus} - {(dnsTag == "异常" ? "DNS服务器不可达，尝试更换DNS" : "")}");

        bool internetOk = false;
        try
        {
            var ping = new Ping();
            var reply = ping.Send("8.8.8.8", 2000);
            internetOk = reply.Status == IPStatus.Success;
        }
        catch { }
        sb.AppendLine($"[{(internetOk ? "正常" : "异常")}] 互联网连接: {(internetOk ? "可访问外网" : "无法访问外网")}");

        sb.AppendLine();
        string suggestion = linkUp && hasIp && internetOk
            ? "网络状态正常"
            : !linkUp ? "请检查物理连接或路由器"
            : !hasIp ? "请检查DHCP服务或手动设置IP"
            : "请检查路由器WAN口和运营商线路";
        sb.AppendLine($"建议: {suggestion}");

        TxtDiagnosis.Text = sb.ToString();
    }

    private void BtnDiagSlow_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 网速慢 诊断 ===");
        sb.AppendLine();
        sb.AppendLine($"当前延迟: {_lastPingLatency}ms");
        double diagLossRate = _pingTotalCount > 0 ? (double)_pingLossCount / _pingTotalCount * 100 : 0;
        sb.AppendLine($"丢包率: {diagLossRate:F1}%");
        string diagSpeedStr = _sel?.Speed > 0 ? FormatSpeedHuman(_sel!.Speed) : "N/A";
        sb.AppendLine($"协商速率: {diagSpeedStr}");
        sb.AppendLine();

        if (_lastPingLatency > 100)
            sb.AppendLine("[注意] 延迟偏高 - 检查网络拥塞、后台下载");
        else
            sb.AppendLine("[正常] 延迟正常");

        if (diagLossRate > 1)
            sb.AppendLine("[注意] 存在丢包 - 检查Wi-Fi信号或网线质量");
        else
            sb.AppendLine("[正常] 无丢包");

        if (_sel?.Speed < 100_000_000 && _sel?.Speed > 0)
            sb.AppendLine("[注意] 协商速率偏低 - 检查网线是否为Cat5e及以上");
        else
            sb.AppendLine("[正常] 协商速率正常");

        sb.AppendLine();
        sb.AppendLine("建议: 关闭后台占用带宽的应用，检查路由器QoS设置，2.4G Wi-Fi切换5G信道");

        TxtDiagnosis.Text = sb.ToString();
    }

    private void BtnDiagWifiDrop_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Wi-Fi 掉线 诊断 ===");
        sb.AppendLine();

        if (_sel == null || !_sel.IsWireless)
        {
            sb.AppendLine("当前不是Wi-Fi适配器，跳过无线诊断。");
            TxtDiagnosis.Text = sb.ToString();
            return;
        }

        sb.AppendLine("[信息] 建议检查以下项目:");
        sb.AppendLine("1. Wi-Fi信号强度: 确保RSSI > -70 dBm");
        sb.AppendLine("2. 信道拥挤: 使用Wi-Fi Analyzer检查周围信道，切换到空闲信道");
        sb.AppendLine("3. 节能设置: 检查网卡电源管理中是否允许关闭设备");
        sb.AppendLine("4. 漫游灵敏度: 检查网卡漫游攻击性设置");
        sb.AppendLine("5. 路由器固件: 更新到最新版本");
        sb.AppendLine("6. USB网卡: 检查USB省电策略");
        sb.AppendLine();
        sb.AppendLine("当前电源管理信息见上方'节能设置'卡片。");

        TxtDiagnosis.Text = sb.ToString();
    }

    private void BtnDiagSiteBlocked_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 网站打不开 诊断 ===");
        sb.AppendLine();
        sb.AppendLine("请提供目标网站地址，将进行以下检测:");
        sb.AppendLine("1. DNS解析: nslookup 目标域名");
        sb.AppendLine("2. 路由追踪: tracert 目标IP");
        sb.AppendLine("3. 端口可达: Test-NetConnection");
        sb.AppendLine();
        sb.AppendLine("提示: 可使用下方'DNS查询'和'Tracert'工具进行手动检测。");
        sb.AppendLine();
        sb.AppendLine("常见原因:");
        sb.AppendLine("- DNS劫持/污染: 尝试更换DNS为 8.8.8.8 或 114.114.114.114");
        sb.AppendLine("- 防火墙拦截: 检查Windows防火墙/第三方安全软件");
        sb.AppendLine("- Hosts文件劫持: 见上方Hosts检查");
        sb.AppendLine("- 代理/VPN干扰: 检查代理设置");
        sb.AppendLine("- GFW/运营商拦截: 使用tracert确认阻断点");

        TxtDiagnosis.Text = sb.ToString();
    }

    private void BtnDiagShare_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 局域网共享 诊断 ===");
        sb.AppendLine();
        sb.AppendLine("检查项目:");
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters");
            bool smbEnabled = key != null;
            sb.AppendLine($"[{(smbEnabled ? "正常" : "异常")}] SMB服务: {(smbEnabled ? "已安装" : "未安装 - 需要启用SMB 1.0/CIFS")}");

            string profile = ExecPowerShell(
                "(Get-NetConnectionProfile).NetworkCategory", 3000)?.Trim();
            sb.AppendLine($"[{(profile == "Private" ? "正常" : "注意")}] 网络类型: {(profile ?? "N/A")} - {(profile == "Private" ? "私有网络(可共享)" : "需要改为私有网络")}");

            string fwRule = ExecPowerShell(
                "Get-NetFirewallRule -DisplayName '*文件和打印机共享*SMB*' | Where-Object {$_.Enabled -eq 'True'} | Measure-Object | Select-Object -ExpandProperty Count",
                5000)?.Trim();
            bool fwOk = !string.IsNullOrWhiteSpace(fwRule) && fwRule != "0";
            sb.AppendLine($"[{(fwOk ? "正常" : "异常")}] 防火墙规则: {(fwOk ? "SMB入站规则已启用" : "SMB入站规则未启用")}");
        }
        catch { sb.AppendLine("检测失败"); }

        sb.AppendLine();
        sb.AppendLine("建议: 确保双方在同一工作组，网络类型设为'专用'，启用网络发现和文件共享。");

        TxtDiagnosis.Text = sb.ToString();
    }

    private void BtnDiagVpn_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== VPN 异常 诊断 ===");
        sb.AppendLine();
        sb.AppendLine("检查项目:");
        sb.AppendLine("1. 代理冲突: 检查是否同时开启了代理和VPN");
        sb.AppendLine("2. LSP冲突: 检查Winsock目录中是否存在第三方LSP拦截");
        sb.AppendLine("3. MTU问题: VPN隧道MTU应小于物理链路MTU");
        sb.AppendLine("4. 防火墙: 检查防火墙是否放行VPN协议端口 (PPTP=1723, L2TP=1701/500/4500, OpenVPN=1194, WireGuard=51820)");
        sb.AppendLine("5. DNS泄露: 检查VPN连接后DNS请求是否走VPN隧道");
        sb.AppendLine("6. 路由表: 确认VPN路由优先级");
        sb.AppendLine();
        sb.AppendLine("提示: 可使用下方'Winsock重置'工具修复LSP问题。");

        TxtDiagnosis.Text = sb.ToString();
    }

    // ====== Section 10: Professional Tools ======
    private async void BtnPing_Click(object sender, RoutedEventArgs e)
    {
        string target = "8.8.8.8";
        int count = 4;
        int packetSize = 32;

        try
        {
            var ping = new Ping();
            var options = new PingOptions { DontFragment = true };
            var buffer = new byte[packetSize];
            new Random().NextBytes(buffer);

            long minLatency = long.MaxValue, maxLatency = 0, totalLatency = 0;
            int received = 0;

            for (int i = 0; i < count; i++)
            {
                try
                {
                    var reply = await ping.SendPingAsync(target, 3000, buffer, options);
                    if (reply.Status == IPStatus.Success)
                    {
                        received++;
                        minLatency = Math.Min(minLatency, reply.RoundtripTime);
                        maxLatency = Math.Max(maxLatency, reply.RoundtripTime);
                        totalLatency += reply.RoundtripTime;
                    }
                }
                catch { }
                await Task.Delay(200);
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Ping {target} ({packetSize}字节 x {count}次)");
            sb.AppendLine($"发送: {count}, 接收: {received}, 丢失: {count - received} ({(count - received) * 100.0 / count:F0}%)");
            if (received > 0)
            {
                sb.AppendLine($"最短= {minLatency}ms, 最长= {maxLatency}ms, 平均 = {totalLatency / received}ms");
            }
            TxtToolResult.Text = sb.ToString();
        }
        catch (Exception ex)
        {
            TxtToolResult.Text = $"Ping失败: {ex.Message}";
        }
    }

    private async void BtnTracert_Click(object sender, RoutedEventArgs e)
    {
        string target = "8.8.8.8";
        TxtToolResult.Text = $"正在追踪路由到 {target} ...";

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "tracert.exe",
                Arguments = $"-d -h 15 -w 2000 {target}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var p = Process.Start(psi);
            if (p == null) { TxtToolResult.Text = "无法启动tracert"; return; }
            string output = await p.StandardOutput.ReadToEndAsync();
            p.WaitForExit(15000);

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var sb = new StringBuilder();
            sb.AppendLine($"Tracert {target}");
            sb.AppendLine(new string('-', 60));
            foreach (var line in lines)
            {
                string l = line.Trim();
                string[] parts = l.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                string ip = "";
                foreach (var part in parts)
                {
                    if (System.Net.IPAddress.TryParse(part, out _))
                    { ip = part; break; }
                }
                string loc = !string.IsNullOrEmpty(ip) ? ClassifyIpLocation(ip) : "";
                sb.AppendLine($"{l,-50} {loc}");
            }
            TxtToolResult.Text = sb.ToString();
        }
        catch (Exception ex)
        {
            TxtToolResult.Text = $"Tracert失败: {ex.Message}";
        }
    }

    private void BtnDnsQuery_Click(object sender, RoutedEventArgs e)
    {
        string domain = "baidu.com";
        var sb = new StringBuilder();
        sb.AppendLine($"=== DNS查询: {domain} ===");

        try
        {
            var addresses = Dns.GetHostAddresses(domain);
            sb.AppendLine("\n[A记录]");
            foreach (var addr in addresses)
                sb.AppendLine($"  {addr}");
        }
        catch (Exception ex) { sb.AppendLine($"A记录查询失败: {ex.Message}"); }

        try
        {
            string mxResult = ExecCommand("nslookup", $"-type=mx {domain}", 5000);
            if (!string.IsNullOrWhiteSpace(mxResult))
            {
                sb.AppendLine("\n[MX记录]");
                sb.AppendLine(mxResult);
            }
        }
        catch { sb.AppendLine("MX记录查询失败"); }

        try
        {
            string nsResult = ExecCommand("nslookup", $"-type=ns {domain}", 5000);
            if (!string.IsNullOrWhiteSpace(nsResult))
            {
                sb.AppendLine("\n[NS记录]");
                sb.AppendLine(nsResult);
            }
        }
        catch { sb.AppendLine("NS记录查询失败"); }

        TxtToolResult.Text = sb.ToString();
    }

    private void BtnIpLookup_Click(object sender, RoutedEventArgs e)
    {
        string ip = "8.8.8.8";
        string location = ClassifyIpLocation(ip);

        var sb = new StringBuilder();
        sb.AppendLine($"=== IP归属查询: {ip} ===");
        sb.AppendLine($"结果: {location}");
        sb.AppendLine();
        sb.AppendLine("提示: 内网IP段: 10.x.x.x / 172.16-31.x.x / 192.168.x.x");
        sb.AppendLine("国内IP: 基于内置数据库匹配，精度有限");
        sb.AppendLine("国外IP: 标记为\"国外\"，精确归属需联网查询");
        TxtToolResult.Text = sb.ToString();
    }

    private async void BtnPortScan_Click(object sender, RoutedEventArgs e)
    {
        string target = "127.0.0.1";
        int startPort = 1, endPort = 1024;
        int timeout = 500;

        var sb = new StringBuilder();
        sb.AppendLine($"=== 端口扫描: {target} ({startPort}-{endPort}) ===");
        sb.AppendLine();

        var openPorts = new List<int>();
        var semaphore = new System.Threading.SemaphoreSlim(50);
        var tasks = new List<Task>();

        for (int port = startPort; port <= endPort; port++)
        {
            int p = port;
            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync();
                try
                {
                    using var client = new TcpClient();
                    var connectTask = client.ConnectAsync(target, p);
                    if (await Task.WhenAny(connectTask, Task.Delay(timeout)) == connectTask && client.Connected)
                    {
                        lock (openPorts) openPorts.Add(p);
                    }
                }
                catch { }
                finally { semaphore.Release(); }
            }));
        }

        await Task.WhenAll(tasks);

        openPorts.Sort();
        if (openPorts.Count > 0)
        {
            sb.AppendLine($"发现 {openPorts.Count} 个开放端口:");
            foreach (var p in openPorts)
            {
                string service = GetWellKnownService(p);
                sb.AppendLine($"  {p,-6} {service}");
            }
        }
        else
        {
            sb.AppendLine("未发现开放端口（或目标不可达）");
        }

        TxtToolResult.Text = sb.ToString();
    }

    private void BtnWakeOnLan_Click(object sender, RoutedEventArgs e)
    {
        string mac = "00-00-00-00-00-00";

        try
        {
            string cleanMac = mac.Replace(":", "").Replace("-", "").Replace(" ", "");
            if (cleanMac.Length != 12)
            {
                TxtToolResult.Text = "MAC地址格式无效，请使用 XX:XX:XX:XX:XX:XX 格式";
                return;
            }

            byte[] macBytes = new byte[6];
            for (int i = 0; i < 6; i++)
                macBytes[i] = Convert.ToByte(cleanMac.Substring(i * 2, 2), 16);

            byte[] packet = new byte[6 + 16 * 6];
            for (int i = 0; i < 6; i++) packet[i] = 0xFF;
            for (int i = 0; i < 16; i++)
                Array.Copy(macBytes, 0, packet, 6 + i * 6, 6);

            using var udp = new UdpClient();
            udp.EnableBroadcast = true;
            udp.Send(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, 9));

            TxtToolResult.Text = $"已发送魔术包到 {mac}\n目标设备应被唤醒。\n\n注意: 需要目标设备在BIOS中启用WOL功能。";
        }
        catch (Exception ex)
        {
            TxtToolResult.Text = $"发送失败: {ex.Message}";
        }
    }

    private void BtnDhcpRenew_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            TxtToolResult.Text = "正在释放并更新IP地址...";
            var psi = new ProcessStartInfo
            {
                FileName = "ipconfig.exe",
                Arguments = "/release && ipconfig /renew",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) { TxtToolResult.Text = "无法启动ipconfig"; return; }
            p.WaitForExit(30000);
            string output = p.StandardOutput.ReadToEnd();
            string error = p.StandardError.ReadToEnd();
            TxtToolResult.Text = $"DHCP续租完成\n\n输出:\n{output}\n{(string.IsNullOrEmpty(error) ? "" : $"错误:\n{error}")}";
        }
        catch (Exception ex)
        {
            TxtToolResult.Text = $"DHCP续租失败: {ex.Message}";
        }
    }

    private void BtnFlushDns_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ipconfig.exe",
                Arguments = "/flushdns",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) { TxtToolResult.Text = "无法启动ipconfig"; return; }
            p.WaitForExit(5000);
            string output = p.StandardOutput.ReadToEnd();
            TxtToolResult.Text = $"DNS缓存刷新完成\n{output}";
        }
        catch (Exception ex)
        {
            TxtToolResult.Text = $"刷新失败: {ex.Message}";
        }
    }

    private void BtnWinsockReset_Click(object sender, RoutedEventArgs e)
    {
        TxtToolResult.Text = "Winsock重置将清除所有LSP和网络协议配置。\n\n请确认执行: 打开管理员权限的命令提示符，执行:\nnetsh winsock reset\n\n然后重启计算机。\n\n本程序不自动执行此操作以避免风险。";
    }

    private void BtnAdapterReset_Click(object sender, RoutedEventArgs e)
    {
        var a = _sel;
        if (a == null)
        {
            TxtToolResult.Text = "请先选择一个网络适配器";
            return;
        }

        TxtToolResult.Text = "网卡重置操作需要通过管理员权限执行。\n\n手动步骤:\n1. 打开设备管理器\n2. 找到网络适配器\n3. 右键 -> 禁用\n4. 几秒后再右键 -> 启用\n\n本程序不自动执行此操作以避免网络中断。";
    }

    private void BtnIpConflictDetect_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "arp.exe",
                Arguments = "-a",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) { TxtToolResult.Text = "无法启动arp"; return; }
            p.WaitForExit(5000);
            string output = p.StandardOutput.ReadToEnd();

            var macDict = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                string l = line.Trim();
                var parts = l.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    if (parts[i].Count(c => c == '-') >= 2 && parts[i].Length >= 17)
                    {
                        string macAddr = parts[i].Trim();
                        string ip = "";
                        for (int j = 0; j < i; j++)
                        {
                            if (System.Net.IPAddress.TryParse(parts[j], out _))
                            { ip = parts[j]; break; }
                        }

                        if (!macDict.ContainsKey(macAddr))
                            macDict[macAddr] = new List<string>();
                        if (!string.IsNullOrWhiteSpace(ip))
                            macDict[macAddr].Add(ip);
                        break;
                    }
                }
            }

            var dups = macDict.Where(kv => kv.Value.Distinct().Count() > 1).ToList();

            var sb = new StringBuilder();
            sb.AppendLine("=== IP冲突检测 ===");
            sb.AppendLine();
            if (dups.Count > 0)
            {
                sb.AppendLine("[警告] 发现可能的IP冲突 (同一MAC映射到多个IP):");
                foreach (var kv in dups)
                {
                    sb.AppendLine($"  MAC: {kv.Key}");
                    sb.AppendLine($"  IP:  {string.Join(", ", kv.Value.Distinct())}");
                    sb.AppendLine();
                }
            }
            else
            {
                sb.AppendLine("[正常] 未发现IP冲突");
            }
            sb.AppendLine();
            sb.AppendLine("完整ARP表:");
            sb.AppendLine(output);
            TxtToolResult.Text = sb.ToString();
        }
        catch (Exception ex)
        {
            TxtToolResult.Text = $"IP冲突检测失败: {ex.Message}";
        }
    }

    // ====== Helper Methods ======
    private static string SafeStr(ManagementObject obj, string prop)
    {
        try { return obj[prop]?.ToString()?.Trim() ?? ""; }
        catch { return ""; }
    }

    private static string[] SafeStrArray(ManagementObject obj, string prop)
    {
        try
        {
            var val = obj[prop];
            if (val is string[] arr) return arr;
            if (val is string s) return new[] { s };
        }
        catch { }
        return Array.Empty<string>();
    }

    private static string ExecPowerShell(string script, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -Command \"{script}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            p.WaitForExit(timeoutMs);
            return p.StandardOutput.ReadToEnd().Trim();
        }
        catch { return ""; }
    }

    private static string ExecCommand(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            p.WaitForExit(timeoutMs);
            string output = p.StandardOutput.ReadToEnd();
            string error = p.StandardError.ReadToEnd();
            return string.IsNullOrEmpty(output) ? error : output;
        }
        catch { return ""; }
    }

    private static string SafeJsonProp(System.Text.Json.JsonElement el, string prop)
    {
        try
        {
            if (el.TryGetProperty(prop, out var val))
            {
                return val.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.String => val.GetString() ?? "",
                    System.Text.Json.JsonValueKind.Number => val.GetRawText(),
                    System.Text.Json.JsonValueKind.True => "True",
                    System.Text.Json.JsonValueKind.False => "False",
                    _ => val.GetRawText()
                };
            }
        }
        catch { }
        return "";
    }

    private static ulong SafeJsonPropUlong(System.Text.Json.JsonElement el, string prop)
    {
        try
        {
            if (el.TryGetProperty(prop, out var val))
                return val.GetUInt64();
        }
        catch { }
        return 0;
    }

    private static string LookupOui(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac) || mac.Length < 8) return "";
        string prefix = mac[..8].Replace("-", ":");
        return OuiDb.TryGetValue(prefix, out var vendor) ? vendor : "未知厂商";
    }

    private static string ClassifyIpLocation(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return "未知";
        if (!System.Net.IPAddress.TryParse(ip, out var addr)) return "无效IP";

        byte[] bytes = addr.GetAddressBytes();
        if (bytes[0] == 127) return "本地回环";
        if (bytes[0] == 10) return "内网(A类)";
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return "内网(B类)";
        if (bytes[0] == 192 && bytes[1] == 168) return "内网(C类)";
        if (bytes[0] == 169 && bytes[1] == 254) return "链路本地";
        if (bytes[0] == 224 || bytes[0] >= 239) return "组播/保留";

        uint ipUint = BitConverter.ToUInt32(bytes.Reverse().ToArray(), 0);
        foreach (var (start, end) in ChinaIpRanges)
        {
            if (ipUint >= start && ipUint <= end)
                return "国内";
        }
        return "国外（需联网查询）";
    }

    private static string GetWellKnownService(int port) => port switch
    {
        21 => "FTP",
        22 => "SSH",
        23 => "Telnet",
        25 => "SMTP",
        53 => "DNS",
        80 => "HTTP",
        110 => "POP3",
        135 => "RPC (高危)",
        139 => "NetBIOS (高危)",
        143 => "IMAP",
        443 => "HTTPS",
        445 => "SMB (高危)",
        993 => "IMAPS",
        995 => "POP3S",
        1723 => "PPTP VPN",
        3306 => "MySQL",
        3389 => "RDP (高危)",
        5432 => "PostgreSQL",
        5900 => "VNC",
        6379 => "Redis",
        8080 => "HTTP-Alt",
        8443 => "HTTPS-Alt",
        27017 => "MongoDB",
        _ => ""
    };

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1_000_000_000) return $"{bytesPerSec / 1_000_000_000:F2} GB/s";
        if (bytesPerSec >= 1_000_000) return $"{bytesPerSec / 1_000_000:F1} MB/s";
        if (bytesPerSec >= 1_000) return $"{bytesPerSec / 1_000:F1} KB/s";
        return $"{bytesPerSec:F0} B/s";
    }

    private static string FormatSpeedHuman(ulong bps)
    {
        if (bps >= 1_000_000_000) return $"{bps / 1_000_000_000.0:F1} Gbps";
        if (bps >= 1_000_000) return $"{bps / 1_000_000.0:F0} Mbps";
        if (bps >= 1_000) return $"{bps / 1_000.0:F0} Kbps";
        return $"{bps} bps";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1_073_741_824_000) return $"{bytes / 1_073_741_824_000.0:F1} TB";
        if (bytes >= 1_073_741_824) return $"{bytes / 1_073_741_824.0:F1} GB";
        if (bytes >= 1_048_576) return $"{bytes / 1_048_576.0:F1} MB";
        if (bytes >= 1_024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    private static string Truncate(string s, int maxLen) =>
        string.IsNullOrEmpty(s) ? "" : s.Length <= maxLen ? s : s[..maxLen];

    private static string ParseAdvancedProps(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var elements = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };
            var sb = new StringBuilder();
            foreach (var el in elements)
                sb.AppendLine($"{SafeJsonProp(el, "DisplayName")}: {SafeJsonProp(el, "DisplayValue")}");
            return sb.Length > 0 ? sb.ToString() : "N/A";
        }
        catch { return "N/A"; }
    }

    private static uint IpToU32(string ip)
    {
        var bytes = System.Net.IPAddress.Parse(ip).GetAddressBytes();
        Array.Reverse(bytes);
        return BitConverter.ToUInt32(bytes, 0);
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
}
