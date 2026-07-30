using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using InfoRevealer.Services;

namespace InfoRevealer;

public partial class MainWindow : Window
{
    private readonly HardwareMonitorService _hwService;
    private readonly Dictionary<string, (Button btn, UIElement panel)> _navItems;

    public MainWindow()
    {
        InitializeComponent();

        // Global mouse wheel: handledEventsToo=true ensures we fire even if child controls eat the event
        this.AddHandler(PreviewMouseWheelEvent, new MouseWheelEventHandler(OnGlobalPreviewMouseWheel), true);

        _hwService = new HardwareMonitorService();

        _navItems = new()
        {
            ["cpu"] = (BtnCpu, CpuPanel),
            ["gpu"] = (BtnGpu, GpuPanel),
            ["memory"] = (BtnMemory, MemoryPanel),
            ["storage"] = (BtnStorage, StoragePanel),
            ["motherboard"] = (BtnMotherboard, MotherboardPanel),
            ["network"] = (BtnNetwork, NetworkPanel),
            ["battery"] = (BtnBattery, BatteryPanel),
            ["sensor"] = (BtnSensorPanel, SensorPanelPanel),
            ["tools"] = (BtnProfessionalTools, ProfessionalToolsPanel)
        };

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _hwService.Start();

        CpuPanel.Setup(_hwService);
        GpuPanel.Setup(_hwService);
        MemoryPanel.Setup(_hwService);
        StoragePanel.Setup(_hwService);
        MotherboardPanel.Setup(_hwService);
        NetworkPanel.Setup(_hwService);
        BatteryPanel.Setup(_hwService);
        SensorPanelPanel.Setup(_hwService);
        ProfessionalToolsPanel.Setup(_hwService);

        ActivateNav("cpu");
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            string key = btn.Name switch
            {
                "BtnCpu" => "cpu",
                "BtnGpu" => "gpu",
                "BtnMemory" => "memory",
                "BtnStorage" => "storage",
                "BtnMotherboard" => "motherboard",
                "BtnNetwork" => "network",
                "BtnBattery" => "battery",
                "BtnSensorPanel" => "sensor",
                "BtnProfessionalTools" => "tools",
                _ => "cpu"
            };
            ActivateNav(key);
        }
    }

    private void ActivateNav(string key)
    {
        foreach (var (btn, panel) in _navItems.Values)
        {
            panel.Visibility = Visibility.Collapsed;
            btn.Style = (Style)FindResource("NavButton");
        }

        if (_navItems.TryGetValue(key, out var item))
        {
            item.panel.Visibility = Visibility.Visible;
            item.btn.Style = (Style)FindResource("NavButtonActive");
        }
    }

    private void OnGlobalPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ContentScrollViewer.ScrollToVerticalOffset(
            ContentScrollViewer.VerticalOffset - e.Delta / 3.0);
        e.Handled = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _hwService.Dispose();
        base.OnClosed(e);
    }
}
