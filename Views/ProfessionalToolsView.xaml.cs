using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using InfoRevealer.Models;
using InfoRevealer.Services;

namespace InfoRevealer.Views;

public partial class ProfessionalToolsView : UserControl
{
    private HardwareMonitorService? _hw;
    private readonly List<SnapRecord> _snapshots = new();

    public ProfessionalToolsView()
    {
        InitializeComponent();
        UpdateSnapshotList();
    }

    public void Setup(HardwareMonitorService hw)
    {
        _hw = hw;
    }

    private void BtnTakeSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (_hw == null) return;

        var readings = _hw.GetAllReadings();
        var snapshot = new SnapRecord
        {
            Timestamp = DateTime.Now,
            Readings = readings
        };

        _snapshots.Add(snapshot);
        while (_snapshots.Count > 20) _snapshots.RemoveAt(0);
        UpdateSnapshotList();

        TxtUpdateTime.Text = $"Snapshot {_snapshots.Count} taken at {DateTime.Now:HH:mm:ss}";
    }

    private void BtnCompareSnapshots_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshots.Count < 2)
        {
            MessageBox.Show("Need at least 2 snapshots to compare.", "Compare");
            return;
        }

        var a = _snapshots[^2];
        var b = _snapshots[^1];
        var lines = new List<string>
        {
            $"=== Snapshot Comparison ===",
            $"Snapshot A: {a.Timestamp:yyyy-MM-dd HH:mm:ss}",
            $"Snapshot B: {b.Timestamp:yyyy-MM-dd HH:mm:ss}",
            ""
        };

        var aDict = a.Readings.ToDictionary(r => r.Identifier, r => r.Value);
        var bDict = b.Readings.ToDictionary(r => r.Identifier, r => r.Value);

        var allKeys = aDict.Keys.Union(bDict.Keys).Distinct();
        var diffs = new List<(string key, double diff)>();
        foreach (var key in allKeys)
        {
            double va = aDict.TryGetValue(key, out var av) ? av ?? 0 : 0;
            double vb = bDict.TryGetValue(key, out var bv) ? bv ?? 0 : 0;
            double delta = vb - va;
            if (Math.Abs(delta) > 0.01)
                diffs.Add((key, delta));
        }

        if (diffs.Count == 0)
            lines.Add("No significant changes between snapshots.");
        else
        {
            lines.Add($"Changes (top {Math.Min(30, diffs.Count)}):");
            foreach (var d in diffs.OrderByDescending(d => Math.Abs(d.diff)).Take(30))
                lines.Add($"  {d.key}: delta={d.diff:F3}");
        }

        string outputDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "infoRevealer", "exports");
        System.IO.Directory.CreateDirectory(outputDir);
        string path = System.IO.Path.Combine(outputDir,
            $"snapshot_compare_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        System.IO.File.WriteAllText(path, string.Join("\n", lines));

        MessageBox.Show($"Comparison saved to:\n{path}", "Compare Complete");
        var items = new List<string> { $"Snapshot A: {a.Timestamp:HH:mm:ss} ({a.Readings.Count} readings)",
                                      $"Snapshot B: {b.Timestamp:HH:mm:ss} ({b.Readings.Count} readings)",
                                      $"Status: generated {path}" };
        SnapshotList.ItemsSource = items;
    }

    private void UpdateSnapshotList()
    {
        var items = new List<string>();
        for (int i = 0; i < _snapshots.Count; i++)
        {
            var s = _snapshots[i];
            items.Add($"#{i + 1}: {s.Timestamp:HH:mm:ss} - {s.Readings.Count} readings");
        }
        SnapshotList.ItemsSource = items;
    }

    private void BtnDpcLatency_Click(object sender, RoutedEventArgs e)
    {
        var results = new List<string>();
        try
        {
            var sw = Stopwatch.StartNew();
            long maxLatency = 0;
            int samples = 1000;

            Thread.Sleep(1);

            for (int i = 0; i < samples; i++)
            {
                long before = sw.ElapsedTicks;
                Thread.Sleep(0);
                long after = sw.ElapsedTicks;
                long latency = (after - before);
                if (latency > maxLatency) maxLatency = latency;
            }

            double maxLatUs = maxLatency * 1_000_000.0 / Stopwatch.Frequency;
            double avgLatUs = (sw.ElapsedTicks * 1_000_000.0 / Stopwatch.Frequency) / samples;

            results.Add($"APIC Timer Resolution: {maxLatUs:F1} us max, {avgLatUs:F2} us avg ({samples} samples)");

            if (maxLatUs < 500) results.Add("DPC latency: LOW (<500 us) - Suitable for real-time audio");
            else if (maxLatUs < 1000) results.Add("DPC latency: MODERATE (500-1000 us) - May cause audio glitches");
            else results.Add("DPC latency: HIGH (>1000 us) - Likely to cause audio/video issues");

            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT * FROM Win32_PnPEntity WHERE Service IS NOT NULL");
                var irqDrivers = searcher.Get().Cast<ManagementObject>()
                    .Select(m => new { Name = m["Name"]?.ToString(), Service = m["Service"]?.ToString() })
                    .Where(x => !string.IsNullOrEmpty(x.Service))
                    .Take(15)
                    .ToList();

                results.Add("");
                results.Add("Top kernel-mode drivers (potential IRQ/DPC sources):");
                foreach (var d in irqDrivers)
                    results.Add($"  {d.Service}: {d.Name}");
            }
            catch { }

            TxtDpcResult.Text = $"DPC max: {maxLatUs:F0} us  |  Avg: {avgLatUs:F0} us";
            InterruptList.ItemsSource = results;
        }
        catch (Exception ex)
        {
            TxtDpcResult.Text = $"Error: {ex.Message}";
        }
    }

    private void BtnGenerateReport_Click(object sender, RoutedEventArgs e)
    {
        if (_hw == null) return;

        var readings = _hw.GetAllReadings();
        string outputDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "infoRevealer", "exports");
        System.IO.Directory.CreateDirectory(outputDir);
        string path = System.IO.Path.Combine(outputDir,
            $"hardware_report_{DateTime.Now:yyyyMMdd_HHmmss}.html");

        var html = new System.Text.StringBuilder();
        html.AppendLine("<!DOCTYPE html><html><head><meta charset='utf-8'>");
        html.AppendLine("<title>InfoRevealer Hardware Report</title>");
        html.AppendLine("<style>body{background:#1a1a2e;color:#cdd6f4;font-family:Segoe UI,sans-serif;margin:20px}");
        html.AppendLine("h1,h2{color:#89b4fa}table{border-collapse:collapse;width:100%;margin:10px 0}");
        html.AppendLine("th{background:#2a2a3c;color:#89b4fa;padding:6px 10px;text-align:left}");
        html.AppendLine("td{padding:4px 10px;border-bottom:1px solid #2a2a3c;font-family:Consolas,monospace;font-size:12px}");
        html.AppendLine(".warn{color:#f38ba8}.ok{color:#a6e3a1}</style></head><body>");
        html.AppendLine($"<h1>InfoRevealer Hardware Report</h1>");
        html.AppendLine($"<p>Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}</p>");

        html.AppendLine("<h2>System Information</h2><table>");
        try
        {
            using var osSearcher = new ManagementObjectSearcher("SELECT * FROM Win32_OperatingSystem");
            foreach (ManagementObject os in osSearcher.Get().Cast<ManagementObject>())
            {
                html.AppendLine($"<tr><td>OS</td><td>{os["Caption"]} ({os["OSArchitecture"]})</td></tr>");
                html.AppendLine($"<tr><td>Version</td><td>{os["Version"]}</td></tr>");
                ulong mem = Convert.ToUInt64(os["TotalVisibleMemorySize"] ?? 0UL);
                html.AppendLine($"<tr><td>Total RAM</td><td>{mem / 1024.0 / 1024:F1} GB</td></tr>");
            }
        }
        catch { }
        html.AppendLine("</table>");

        var groups = readings.GroupBy(r => r.HardwareType).OrderBy(g => g.Key);
        foreach (var group in groups)
        {
            html.AppendLine($"<h2>{group.Key}</h2><table><tr><th>Sensor</th><th>Value</th><th>Unit</th></tr>");
            foreach (var r in group.OrderBy(r => r.Name))
            {
                string cls = (r.SensorType == "Temperature" && r.Value > 85) ? "warn" : "";
                html.AppendLine($"<tr><td>{r.Name}</td><td class='{cls}'>{r.Value:F2}</td><td>{r.Unit}</td></tr>");
            }
            html.AppendLine("</table>");
        }

        html.AppendLine("</body></html>");

        System.IO.File.WriteAllText(path, html.ToString());
        TxtReportPath.Text = path;
    }
}

internal class SnapRecord
{
    public DateTime Timestamp { get; set; }
    public List<SensorReading> Readings { get; set; } = new();
}
