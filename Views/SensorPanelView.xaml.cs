using System;
using System.Collections.Generic;
using System.Linq;
using System.Timers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using InfoRevealer.Models;
using InfoRevealer.Services;
using Timer = System.Timers.Timer;

namespace InfoRevealer.Views;

public partial class SensorPanelView : UserControl
{
    private HardwareMonitorService? _hw;
    private readonly HashSet<string> _selectedIdentifiers = new();
    private readonly Dictionary<string, Queue<RealTimePoint>> _seriesData = new();
    private readonly Dictionary<string, Color> _seriesColors = new();
    private Timer? _chartTimer;
    private static readonly Color[] Palette =
    [
        Color.FromRgb(0x89, 0xB4, 0xFA), Color.FromRgb(0xA6, 0xE3, 0xA1),
        Color.FromRgb(0xF9, 0xE2, 0xAF), Color.FromRgb(0xF3, 0x8B, 0xA8),
        Color.FromRgb(0xCA, 0xB0, 0xF5), Color.FromRgb(0x94, 0xE2, 0xD5),
        Color.FromRgb(0xFB, 0xB0, 0x80), Color.FromRgb(0x74, 0xC7, 0xF6)
    ];

    public SensorPanelView() => InitializeComponent();

    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
        hw.SensorsUpdated += OnSensorsUpdated;
        BuildSensorTree(hw.GetAllReadings());

        _chartTimer = new Timer(200);
        _chartTimer.Elapsed += (_, _) => Dispatcher.Invoke(DrawSensorChart);
        _chartTimer.Start();
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_hw != null)
        {
            var readings = _hw.GetAllReadings();
            BuildSensorTree(readings);
            OnSensorsUpdated(readings);
        }
    }

    private void BuildSensorTree(List<SensorReading> readings)
    {
        SensorTree.Items.Clear();

        var groups = readings.GroupBy(r => r.HardwareType).OrderBy(g => g.Key);
        foreach (var group in groups)
        {
            var parent = new TreeViewItem { Header = group.Key, IsExpanded = false, Foreground = new SolidColorBrush(Color.FromRgb(0x89, 0xB4, 0xFA)), FontWeight = FontWeights.Bold };

            var sensorTypes = group.GroupBy(r => r.SensorType).OrderBy(g => g.Key);
            foreach (var typeGroup in sensorTypes)
            {
                var typeNode = new TreeViewItem { Header = typeGroup.Key, Foreground = new SolidColorBrush(Color.FromRgb(0xCD, 0xD6, 0xF4)) };
                foreach (var sensor in typeGroup.OrderBy(s => s.Name))
                {
                    var item = new TreeViewItem
                    {
                        Header = CreateSensorHeader(sensor),
                        Tag = sensor.Identifier
                    };
                    item.Selected += SensorItem_Selected;
                    item.Unselected += SensorItem_Unselected;
                    typeNode.Items.Add(item);
                }
                parent.Items.Add(typeNode);
            }
            SensorTree.Items.Add(parent);
        }
    }

    private static StackPanel CreateSensorHeader(SensorReading sensor)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        string valueStr = sensor.Value != null ? $"{sensor.Value:F2}" : "--";
        string unit = sensor.Unit ?? "";
        sp.Children.Add(new TextBlock { Text = sensor.Name, Width = 180, Foreground = new SolidColorBrush(Color.FromRgb(0xCD, 0xD6, 0xF4)) });
        sp.Children.Add(new TextBlock { Text = $"{valueStr} {unit}", Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), FontFamily = new FontFamily("Consolas") });
        return sp;
    }

    private void SensorItem_Selected(object sender, RoutedEventArgs e)
    {
        if (sender is TreeViewItem item && item.Tag is string identifier)
        {
            _selectedIdentifiers.Add(identifier);
            lock (_seriesData)
            {
                if (!_seriesData.ContainsKey(identifier))
                {
                    _seriesData[identifier] = new Queue<RealTimePoint>();
                    _seriesColors[identifier] = Palette[_seriesData.Count % Palette.Length];
                }
            }
        }
    }

    private void SensorItem_Unselected(object sender, RoutedEventArgs e)
    {
        if (sender is TreeViewItem item && item.Tag is string identifier)
        {
            _selectedIdentifiers.Remove(identifier);
        }
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        SelectTreeItemsRecursive(SensorTree, true);
    }

    private void BtnDeselectAll_Click(object sender, RoutedEventArgs e)
    {
        SelectTreeItemsRecursive(SensorTree, false);
    }

    private void SelectTreeItemsRecursive(ItemsControl parent, bool select)
    {
        foreach (var child in parent.Items)
        {
            if (child is TreeViewItem item)
            {
                if (select)
                {
                    item.IsSelected = true;
                    if (item.Tag is string id)
                    {
                        _selectedIdentifiers.Add(id);
                        lock (_seriesData)
                        {
                            if (!_seriesData.ContainsKey(id))
                            {
                                _seriesData[id] = new Queue<RealTimePoint>();
                                _seriesColors[id] = Palette[_seriesData.Count % Palette.Length];
                            }
                        }
                    }
                }
                else
                {
                    item.IsSelected = false;
                    if (item.Tag is string id) _selectedIdentifiers.Remove(id);
                }
                SelectTreeItemsRecursive(item, select);
            }
        }
    }

    private void OnSensorsUpdated(List<SensorReading> readings)
    {
        Dispatcher.Invoke(() =>
        {
            TxtUpdateTime.Text = DateTime.Now.ToString("HH:mm:ss");
            lock (_seriesData)
            {
                foreach (var id in _selectedIdentifiers)
                {
                    var match = readings.FirstOrDefault(r => r.Identifier == id);
                    if (match?.Value != null)
                    {
                        var q = _seriesData[id];
                        q.Enqueue(new RealTimePoint { Time = DateTime.Now, Value = match.Value.Value });
                        while (q.Count > 300) q.Dequeue();
                    }
                }
            }
        });
    }

    private void DrawSensorChart()
    {
        SensorChart.Children.Clear();
        double w = SensorChart.ActualWidth, h = SensorChart.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double margin = 36, topMargin = 10, bottomMargin = 25, chartW = w - margin - 8, chartH = h - topMargin - bottomMargin;

        double maxVal = 1;
        lock (_seriesData)
        {
            foreach (var q in _seriesData.Values)
                if (q.Count > 0) maxVal = Math.Max(maxVal, q.Max(p => p.Value));
        }
        maxVal = Math.Ceiling(maxVal / 10) * 10;
        if (maxVal < 10) maxVal = 10;

        // Grid
        for (int i = 0; i <= 5; i++)
        {
            double y = topMargin + chartH * i / 5;
            SensorChart.Children.Add(new Line { X1 = margin, Y1 = y, X2 = margin + chartW, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)), StrokeThickness = 0.5 });
            SensorChart.Children.Add(new TextBlock { Text = $"{(maxVal * (5 - i) / 5):F0}", FontSize = 8, FontFamily = new FontFamily("Consolas"),
                Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xAD, 0xC8)), Margin = new Thickness(2, y - 6, 0, 0) });
        }

        lock (_seriesData)
        {
            foreach (var kv in _seriesData)
            {
                if (!_seriesColors.TryGetValue(kv.Key, out var color)) continue;
                var points = kv.Value.ToList();
                if (points.Count < 2) continue;

                var poly = new Polyline { Stroke = new SolidColorBrush(color), StrokeThickness = 1.5 };
                for (int i = 0; i < points.Count; i++)
                {
                    double x = margin + chartW * i / 300;
                    double y = topMargin + chartH * (1 - Math.Min(points[i].Value / maxVal, 1));
                    poly.Points.Add(new Point(x, y));
                }
                SensorChart.Children.Add(poly);
            }
        }
    }

    private void BtnExportCsv_Click(object sender, RoutedEventArgs e)
    {
        string outputDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "infoRevealer", "exports");
        System.IO.Directory.CreateDirectory(outputDir);
        string path = System.IO.Path.Combine(outputDir,
            $"sensor_export_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

        var lines = new List<string>();
        lines.Add("Timestamp,Identifier,HardwareType,SensorType,Name,Value,Unit");

        lock (_seriesData)
        {
            foreach (var kv in _seriesData)
            {
                foreach (var pt in kv.Value)
                {
                    lines.Add($"{pt.Time:yyyy-MM-dd HH:mm:ss.fff},{kv.Key},,,,{pt.Value:F4},");
                }
            }
        }

        System.IO.File.WriteAllText(path, string.Join("\n", lines));
        MessageBox.Show($"CSV exported to:\n{path}", "Export Complete");
    }
}
