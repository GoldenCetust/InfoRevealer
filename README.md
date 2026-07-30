# InfoRevealer

**InfoRevealer** is a comprehensive hardware diagnostics and real-time monitoring toolkit for Windows, built by the CETUST team. It provides deep visibility into every subsystem of your PC — CPU, GPU, memory, storage, motherboard, network, battery, and sensors — with stress testing, silicon quality analysis, SMART health assessment, and professional-grade troubleshooting tools, all in a single desktop application.

---

## Features

### CPU
- Full CPU identification: model, stepping, lithography, socket, core/thread count, cache topology
- Instruction set detection (SSE, AVX, AVX2, AVX-512, etc.) and virtualization support
- Real-time monitoring: temperature, power draw, core voltage, per-core frequency and temperature
- Frequency/voltage curve plotting with scatter analysis
- V-F silicon quality scoring — ES/QS detection, slope grading, voltage-to-frequency ratio evaluation
- Thermal throttle and power-limit throttle detection
- Built-in stress test with performance scoring

### GPU
- WMI-based GPU enumeration with automatic virtual adapter filtering
- In-house GPU database covering NVIDIA RTX 30/40/50 series, AMD RX 6000/7000 series, Intel Arc
- Real-time sensors: core/hotspot/memory/VRM temperatures, clocks, load, power, fan speed
- V-F silicon quality analysis and mining-risk assessment
- PCIe link speed, lane width, and Resizable BAR (ReBAR) detection
- NVENC / NVDEC hardware codec capability listing
- Stress test with performance scoring

### Memory
- Basic information: total capacity, slot population, memory type (DDR4/DDR5), frequency, channel mode
- SPD detail extraction: manufacturer, part number, serial, JEDEC timing tables
- Real-time monitoring: DRAM frequency, voltage, utilization, PMIC and SPD hub temperature
- JEDEC timing inference and classification
- Performance benchmark: sequential read/write/copy and latency (unsafe pointer-based)
- Stability diagnostics: WHEA error scanning, system event log mining, minidump detection, application crash history
- Overclocking potential evaluation: XMP/EXPO status, die type inference, OC score
- Second-hand validation checklist

### Storage
- Disk enumeration via WMI with PowerShell fallback
- Basic information: brand, model, interface type, firmware revision, partition layout
- Real-time performance counters: read/write throughput, disk busy time, queue depth, response time
- **SMART health assessment** via four independent backends:
  - LibreHardwareMonitor
  - NVMe pass-through (DeviceIoControl)
  - WMI (`MSStorageDriver_*`)
  - PowerShell (`Get-StorageReliabilityCounter`)
- SSD-specific analysis: NAND type, controller, DRAM cache, SLC caching, TRIM status
- HDD-specific analysis: rotational speed, buffer size, CMR vs SMR, helium-sealed detection
- Built-in disk benchmark: sequential read/write, random 4K, mixed I/O
- Health scoring and warning system

### Motherboard
- Basic identification: manufacturer, model, BIOS version, UUID, chipset inference
- VRM analysis: voltage rails, MOSFET temperature monitoring with historical charts
- Sensor hub monitoring: SuperIO chip readings, system voltages, temperatures, fan speeds
- Slot analysis: PCIe slots, memory slots, SATA and M.2 interfaces
- Onboard device inventory: Ethernet, audio, Wi-Fi, Bluetooth
- BIOS deep inspection: UEFI mode, TPM version and status, Secure Boot state
- Hardware change detection via snapshot diffing
- **Fault diagnostics wizard** covering: boot failure, USB dropouts, network disconnects, BIOS entry, RGB control, M.2 detection, PCIe issues
- Professional tools: CMOS reset guidance, BIOS backup/upgrade risk assessment, hardware compatibility checker, bottleneck analysis, PSU sizing calculator, PCIe bandwidth visualization

### Network
- Adapter enumeration with real-time traffic graphs (sent/received)
- ICMP ping latency monitoring with packet loss tracking
- Built-in OUI (MAC prefix) database for device manufacturer identification
- Network quality score: TCP retransmission rate, suspicious connection detection, dangerous open port inventory
- Gateway and DNS information

### Battery
- Battery status detection (discharging, AC power, charging, critical)
- Design capacity vs. full charge capacity with wear-level percentage
- Estimated remaining runtime
- Charge/discharge rate monitoring
- Per-battery reporting for multi-battery systems

### Sensor Panel
- Complete LibreHardwareMonitor sensor tree browser
- Multi-series overlay charting — select any combination of sensors and visualize them on one canvas
- Custom color palette for up to 8 simultaneous sensor traces
- High refresh rate (200 ms) for fine-grained trend analysis

### Professional Tools
- **Sensor snapshots**: capture point-in-time readings and compare any two snapshots side by side, with delta ranking
- **DPC latency measurement**: measure deferred procedure call latency for real-time audio/streaming suitability
- Export snapshots to disk for external analysis

---

## Screenshots

<!-- TODO: add screenshots -->
| Module | Screenshot |
|--------|-----------|
| CPU | *(placeholder)* |
| GPU | *(placeholder)* |
| Memory | *(placeholder)* |
| Storage | *(placeholder)* |
| Motherboard | *(placeholder)* |
| Network | *(placeholder)* |
| Battery | *(placeholder)* |
| Sensor Panel | *(placeholder)* |
| Professional Tools | *(placeholder)* |

---

## Tech Stack

| Component | Technology |
|-----------|-----------|
| Runtime | .NET 8.0 (Windows Desktop) |
| UI Framework | WPF (Windows Presentation Foundation) |
| Hardware Monitoring | [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) 0.9.4 |
| System Interfaces | `System.Management` (WMI), `System.Diagnostics.PerformanceCounter` |
| Data Serialization | Newtonsoft.Json |
| Platform | Windows 10 / 11 (x64) |

---

## Quick Start

### Prerequisites

- [.NET 8.0 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) (for building from source)
- Windows 10 or 11 (64-bit)

### Build & Run

```bash
# Clone the repository
git clone https://github.com/cetust/InfoRevealer.git
cd InfoRevealer

# Restore dependencies
dotnet restore

# Build
dotnet build -c Release

# Run
dotnet run -c Release
```

### Publish (self-contained)

```bash
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ./publish
```

Then launch `./publish/InfoRevealer.exe`.

---

## Notes

- **Administrator privileges are required** for accessing hardware sensors (LibreHardwareMonitor), WMI queries, and SMART data. Without elevation, some modules will show reduced information.
- The application reads sensor data, WMI classes, and the Windows registry. No system settings are modified unless explicitly triggered by the user (e.g., snapshot export).
- Some features (SMART NVMe pass-through, DPC latency measurement) rely on Windows APIs that are not available in virtualized or heavily sandboxed environments.

---

## About CETUST

InfoRevealer is developed and maintained by the **CETUST** team.

- Website: [https://cetust.com](https://cetust.com)

CETUST builds efficient, professional system utilities with a focus on deep hardware visibility and a clean user experience.

---

## License

Copyright (C) 2026 CETUST. All rights reserved.

