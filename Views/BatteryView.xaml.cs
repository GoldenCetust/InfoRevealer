using System;
using System.Collections.Generic;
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

public partial class BatteryView : UserControl
{
    private HardwareMonitorService? _hw;
    private readonly Queue<RealTimePoint> _chargeHistory = new();
    private Timer? _chartTimer;

    public BatteryView() => InitializeComponent();

    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
        hw.SensorsUpdated += OnSensorsUpdated;
        LoadBatteryInfo();

        _chartTimer = new Timer(1000);
        _chartTimer.Elapsed += (_, _) => Dispatcher.Invoke(DrawChart);
        _chartTimer.Start();
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        LoadBatteryInfo();
        if (_hw != null) OnSensorsUpdated(_hw.GetAllReadings());
    }

    private void LoadBatteryInfo()
    {
        TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_Battery");
            var batteries = searcher.Get().Cast<ManagementObject>().ToList();

            if (batteries.Count == 0)
            {
                TxtBatStatus.Text = "Desktop / No Battery Detected";
                return;
            }

            foreach (var bat in batteries)
            {
                TxtBatStatus.Text = bat["BatteryStatus"]?.ToString() switch
                {
                    "1" => "Discharging",
                    "2" => "AC Power",
                    "3" => "Fully Charged",
                    "4" => "Low",
                    "5" => "Critical",
                    "6" => "Charging",
                    "7" => "Charging & High",
                    "8" => "Charging & Low",
                    _ => bat["BatteryStatus"]?.ToString() ?? ""
                };

                uint designCap = Convert.ToUInt32(bat["DesignCapacity"] ?? 0);
                uint fullCap = Convert.ToUInt32(bat["FullChargeCapacity"] ?? 0);
                ushort estCharge = Convert.ToUInt16(bat["EstimatedChargeRemaining"] ?? 0);
                int estRuntime = Convert.ToInt32(bat["EstimatedRunTime"] ?? 0);

                TxtBatCharge.Text = $"{estCharge}%";
                TxtBatRemain.Text = estRuntime > 0 ? $"{estRuntime} min" : "Calculating...";
                TxtBatDesign.Text = $"{designCap} mWh";
                TxtBatFull.Text = $"{fullCap} mWh";

                if (designCap > 0)
                {
                    double wear = (1 - (double)fullCap / designCap) * 100;
                    TxtBatWear.Text = $"{wear:F1}%";
                    TxtBatWear.Foreground = wear > 30
                        ? new SolidColorBrush(Color.FromRgb(0xF3, 0x8B, 0xA8))
                        : new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1));
                }
                else TxtBatWear.Text = "--%";

                TxtBatMfr.Text = bat["Manufacturer"]?.ToString()?.Trim() ?? "--";
                TxtBatChem.Text = bat["Chemistry"]?.ToString() ?? "--";
            }
        }
        catch { }
    }

    private void OnSensorsUpdated(List<SensorReading> readings)
    {
        Dispatcher.Invoke(() =>
        {
            TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");

            var batReadings = readings.Where(r => r.HardwareType.Contains("Battery")).ToList();

            var voltage = batReadings.FirstOrDefault(r => r.SensorType == "Voltage");
            var rate = batReadings.FirstOrDefault(r => r.SensorType == "Power" || r.SensorType == "Current");

            TxtBatVoltage.Text = voltage?.Value != null ? $"{voltage.Value:F3} V" : "-- V";
            TxtBatRate.Text = rate?.Value != null ? $"{rate.Value:F2} {rate.Unit}" : "--";

            // Charge history
            var charge = batReadings.FirstOrDefault(r => r.SensorType == "Level" ||
                (r.SensorType == "Load" && r.Name.Contains("Charge")));
            if (charge?.Value != null)
            {
                _chargeHistory.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = charge.Value.Value });
                while (_chargeHistory.Count > 60) _chargeHistory.Dequeue();
            }
        });
    }

    private void DrawChart()
    {
        BatChart.Children.Clear();
        double w = BatChart.ActualWidth, h = BatChart.ActualHeight;
        if (w <= 0 || h <= 0 || _chargeHistory.Count < 2) return;

        double margin = 30, topMargin = 10, bottomMargin = 20, chartW = w - margin - 8, chartH = h - topMargin - bottomMargin;

        for (int i = 0; i <= 4; i++)
        {
            double y = topMargin + chartH * i / 4;
            BatChart.Children.Add(new Line { X1 = margin, Y1 = y, X2 = margin + chartW, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)), StrokeThickness = 0.5 });
            BatChart.Children.Add(new TextBlock { Text = $"{100 - i * 25}%", FontSize = 8, FontFamily = new FontFamily("Consolas"),
                Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(2, y - 6, 0, 0) });
        }

        var points = _chargeHistory.ToList();
        var poly = new Polyline { Stroke = new SolidColorBrush(Color.FromRgb(0xA6, 0xE3, 0xA1)), StrokeThickness = 1.5 };
        for (int i = 0; i < points.Count; i++)
        {
            double x = margin + chartW * i / 60;
            double y = topMargin + chartH * (1 - points[i].Value / 100.0);
            poly.Points.Add(new Point(x, y));
        }
        BatChart.Children.Add(poly);
    }
}
