using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using Mechrevo.Contracts;
using Windows.Devices.Radios;

namespace Mechrevo.Hardware.Core;

public sealed class TelemetryEngine : IDisposable
{
    private readonly IEcTransport _ec;
    private readonly BatteryEngine _battery;
    private readonly SmbiosIdentity? _smbiosOverride;
    private ulong _prevIdle, _prevKernel, _prevUser;
    private long _lastRxBytes;
    private long _lastTxBytes;
    private DateTime _lastNetTime = DateTime.UtcNow;
    private bool _nvReady;
    private readonly object _identityLock = new();
    private bool _identityProbed;
    private long _lastIdentityAttemptTickMs;
    private SmbiosIdentity _cachedSmbios = new("", "", "", "", "", "");
    private string _cachedDiskModel = "";
    private string _cachedBiosVersion = "";
    private string _cachedEcVersion = "";
    private string _cachedCpuName = "";
    private string _cachedGpuName = "";
    private string _cachedIGpuName = "";
    private string _cachedDisplaySummary = "";
    private string _cachedPanelModel = "";
    private string _cachedPanelHardwareId = "";
    private bool _cachedOemEnvDetected;
    private double _cpuBaseClockMhz = 2200.0;
    private PerformanceCounter? _cpuPerfCounter;
    private double _lastCpuFreqGhz = -1;
    private int _cachedDiskTempC = -1;
    private int _cachedDiskHealthPct = -1;
    private DateTime _lastDiskPoll = DateTime.MinValue;

    private double _lastNvidiaTemp = 0;
    private double _lastNvidiaLoad = 0;
    private int _lastNvidiaCore = 0;
    private int _lastNvidiaMem = 0;
    private double _lastNvidiaW = 0;
    private double _lastNvidiaVramUsed = 0;
    private double _lastNvidiaVramTotal = 8.0;
    private int _cachedGpuDefaultTgpWatts;
    private int _cachedGpuMaxTgpWatts;
    private bool _gpuPowerBoundsProbed;
    private DateTime _lastSmiPoll = DateTime.MinValue;
    private double _lastAcpiCpuTemp;
    private volatile TelemetrySnapshot? _latestSnapshot;
    private long _lastSnapshotTickMs;
    private int _bgSampleRunning;
    private volatile bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private IntPtr _nvmlDevice;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong Total; public ulong Free; public ulong Used; }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetClockInfo(IntPtr device, uint clockType, out uint clockMhz);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMw);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint defaultLimitMw);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minLimitMw, out uint maxLimitMw);

    public bool NvApiReady => _nvReady;

    public (int DefaultTgpWatts, int MaxTgpWatts) GetGpuPowerBounds()
    {
        if (!_gpuPowerBoundsProbed)
        {
            _gpuPowerBoundsProbed = true;
            ProbeGpuPowerBoundsOnce();
        }
        return (_cachedGpuDefaultTgpWatts, _cachedGpuMaxTgpWatts);
    }

    private void ProbeGpuPowerBoundsOnce()
    {
        if (_nvReady && _nvmlDevice != IntPtr.Zero)
        {
            try
            {
                if (nvmlDeviceGetPowerManagementDefaultLimit(_nvmlDevice, out uint defMw) == 0 && defMw >= 15000)
                {
                    _cachedGpuDefaultTgpWatts = (int)Math.Round(defMw / 1000.0);
                }
                if (nvmlDeviceGetPowerManagementLimitConstraints(_nvmlDevice, out _, out uint maxMw) == 0 && maxMw >= 15000)
                {
                    _cachedGpuMaxTgpWatts = (int)Math.Round(maxMw / 1000.0);
                }
                if (_cachedGpuMaxTgpWatts > 0) return;
            }
            catch { }
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo("nvidia-smi",
                "--query-gpu=power.default_limit,power.max_limit --format=csv,noheader,nounits")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc is null) return;
            var readTask = proc.StandardOutput.ReadLineAsync();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return;
            }
            string line = readTask.Wait(250) ? (readTask.Result ?? "") : "";
            var parts = line.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length >= 2)
            {
                if (double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out double defW) && defW >= 15)
                    _cachedGpuDefaultTgpWatts = (int)Math.Round(defW);
                if (double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double maxW) && maxW >= 15)
                    _cachedGpuMaxTgpWatts = (int)Math.Round(maxW);
            }
        }
        catch { }
    }

    public TelemetryEngine(IEcTransport ec, BatteryEngine battery, SmbiosIdentity? smbiosOverride = null)
    {
        _ec = ec;
        _battery = battery;
        _smbiosOverride = smbiosOverride;
        if (GetSystemTimes(out var i, out var k, out var u))
        {
            _prevIdle = ToUInt64(i);
            _prevKernel = ToUInt64(k);
            _prevUser = ToUInt64(u);
        }

        try
        {
            if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _nvmlDevice) == 0 && _nvmlDevice != IntPtr.Zero)
            {
                _nvReady = true;
                var sb = new StringBuilder(96);
                if (nvmlDeviceGetName(_nvmlDevice, sb, 96) == 0 && sb.Length > 0)
                    _cachedGpuName = sb.ToString();
            }
        }
        catch { _nvReady = false; }

        _ = Task.Run(ProbeStaticSmbiosAndCounters);
        (_lastRxBytes, _lastTxBytes) = ReadTotalNetBytes();
        _lastNetTime = DateTime.UtcNow;
        TriggerBackgroundRefresh();
    }

    /// <summary>
    /// Returns the most recent telemetry snapshot in &lt;5ms without ever blocking on nvidia-smi or WMI.
    /// Triggers a single coalesced background refresh when the cached snapshot ages past 800ms.
    /// </summary>
    public TelemetrySnapshot GetLatestSnapshotFast()
    {
        var cached = _latestSnapshot;
        if (cached is not null)
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastSnapshotTickMs) >= 800)
                TriggerBackgroundRefresh();
            return cached;
        }

        var quick = SampleCore(allowSlowExternalQueries: false);
        _latestSnapshot = quick;
        Interlocked.Exchange(ref _lastSnapshotTickMs, Environment.TickCount64);
        TriggerBackgroundRefresh();
        return quick;
    }

    private void TriggerBackgroundRefresh()
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _bgSampleRunning, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                if (_disposed) return;
                var fresh = SampleCore(allowSlowExternalQueries: true);
                _latestSnapshot = fresh;
                Interlocked.Exchange(ref _lastSnapshotTickMs, Environment.TickCount64);
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _bgSampleRunning, 0);
            }
        });
    }

    private void EnsureIdentityProbed()
    {
        if (_identityProbed) return;
        long now = Environment.TickCount64;
        long lastAttempt = Interlocked.Read(ref _lastIdentityAttemptTickMs);
        if (lastAttempt != 0 && now - lastAttempt < 2000) return;

        lock (_identityLock)
        {
            if (_identityProbed) return;
            now = Environment.TickCount64;
            if (_lastIdentityAttemptTickMs != 0 && now - _lastIdentityAttemptTickMs < 2000) return;
            _lastIdentityAttemptTickMs = now;

            if (_smbiosOverride is not null)
            {
                _cachedSmbios = _smbiosOverride;
                _cachedBiosVersion = _smbiosOverride.BiosVersion;
                _identityProbed = true;
                return;
            }

            var (smbios, allSmbiosQueriesSucceeded) = HardwareCompatibilityEvaluator.ProbeCurrentSmbiosIdentityDetailed();
            _cachedSmbios = smbios;
            _cachedBiosVersion = _cachedSmbios.BiosVersion;
            _cachedEcVersion = HardwareCompatibilityEvaluator.ProbeEcFirmwareVersion();
            _cachedOemEnvDetected = OemEnvironmentDiscovery.DetectOemEnvironmentInstalled();

            try
            {
                using var cpu = new ManagementObjectSearcher("SELECT Name, MaxClockSpeed FROM Win32_Processor");
                foreach (ManagementObject o in cpu.Get())
                {
                    string? name = o["Name"]?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(name))
                        _cachedCpuName = name;
                    if (o["MaxClockSpeed"] is not null && double.TryParse(o["MaxClockSpeed"].ToString(), out double mhz) && mhz > 500)
                        _cpuBaseClockMhz = mhz;
                    break;
                }
            }
            catch { }

            try
            {
                using var gpu = new ManagementObjectSearcher("SELECT Name, ConfigManagerErrorCode FROM Win32_VideoController");
                var allGpus = new List<string>();
                foreach (ManagementObject o in gpu.Get())
                {
                    string? g = o["Name"]?.ToString()?.Trim();
                    int errCode = o["ConfigManagerErrorCode"] is null ? 0 : Convert.ToInt32(o["ConfigManagerErrorCode"]);
                    if (!string.IsNullOrWhiteSpace(g) && errCode == 0 && !GeneralDevicesEngine.IsVirtualDisplayAdapter(g))
                    {
                        allGpus.Add(g);
                    }
                }

                if (string.IsNullOrWhiteSpace(_cachedGpuName))
                {
                    _cachedGpuName = allGpus.FirstOrDefault(GeneralDevicesEngine.IsDiscreteGpuName)
                        ?? allGpus.FirstOrDefault()
                        ?? "";
                }

                _cachedIGpuName = allGpus.FirstOrDefault(g =>
                    !string.Equals(g, _cachedGpuName, StringComparison.OrdinalIgnoreCase) &&
                    GeneralDevicesEngine.IsIntegratedGpuName(g))
                    ?? "";
            }
            catch { }

            var (resSummary, panelDesc, panelHwId) = HardwareCompatibilityEvaluator.ProbePrimaryDisplayInfo();
            _cachedDisplaySummary = resSummary;
            _cachedPanelModel = panelDesc;
            _cachedPanelHardwareId = panelHwId;

            bool hasAnySmbiosIdentity =
                !string.IsNullOrWhiteSpace(_cachedSmbios.SystemManufacturer) ||
                !string.IsNullOrWhiteSpace(_cachedSmbios.SystemModel) ||
                !string.IsNullOrWhiteSpace(_cachedSmbios.ProductName) ||
                !string.IsNullOrWhiteSpace(_cachedSmbios.BaseBoardManufacturer) ||
                !string.IsNullOrWhiteSpace(_cachedSmbios.BaseBoardProduct);
            if (allSmbiosQueriesSucceeded && hasAnySmbiosIdentity)
                _identityProbed = true;
        }
    }

    private void ProbeStaticSmbiosAndCounters()
    {
        EnsureIdentityProbed();
        try
        {
            using var disk = new ManagementObjectSearcher("SELECT Model FROM Win32_DiskDrive");
            foreach (ManagementObject o in disk.Get()) { _cachedDiskModel = o["Model"]?.ToString()?.Trim() ?? ""; break; }
        }
        catch { }
        try
        {
            _cpuPerfCounter = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", readOnly: true);
            _cpuPerfCounter.NextValue(); // prime counter
        }
        catch { _cpuPerfCounter = null; }

        PollDiskSmartHealth();
    }

    private void PollDiskSmartHealth()
    {
        if ((DateTime.UtcNow - _lastDiskPoll).TotalSeconds < 30.0) return;
        _lastDiskPoll = DateTime.UtcNow;
        try
        {
            var scope = new ManagementScope(@"\\.\ROOT\Microsoft\Windows\Storage");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Temperature, Wear FROM MSFT_StorageReliabilityCounter"));
            foreach (ManagementObject o in searcher.Get())
            {
                if (o["Temperature"] is not null)
                {
                    int t = Convert.ToInt32(o["Temperature"]);
                    if (t > 0 && t < 120) _cachedDiskTempC = t;
                }
                if (o["Wear"] is not null)
                {
                    int wear = Convert.ToInt32(o["Wear"]);
                    if (wear >= 0 && wear <= 100) _cachedDiskHealthPct = Math.Clamp(100 - wear, 0, 100);
                }
                if (_cachedDiskHealthPct >= 0 || _cachedDiskTempC >= 0) break;
            }
        }
        catch { }
    }

    public HardwareCapabilities ProbeCapabilities(
        IUefiTransport uefi,
        bool forceCompatible = false,
        string? acceptedExperimentalFingerprint = null)
    {
        EnsureIdentityProbed();

        bool isElevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        int? realProjectId = null;
        if (_ec.IsAvailable && _ec.TryReadByte(EcRegisterMap.ProjectId, out byte pid))
            realProjectId = pid;

        var compat = HardwareCompatibilityEvaluator.Evaluate(
            _cachedSmbios,
            ecChannelReady: _ec.IsAvailable,
            ecProjectId: realProjectId,
            forceCompatible: forceCompatible,
            oemEnvironmentDetected: _cachedOemEnvDetected,
            acceptedExperimentalFingerprint: acceptedExperimentalFingerprint);

        int adapterW = 0;
        bool allowReadOnlyAdapterProbe =
            compat.IsCompatible || compat.Tier == HardwareCompatibilityTier.ExperimentalCandidate;
        if (allowReadOnlyAdapterProbe && _ec.IsAvailable && _ec.TryReadByte(EcRegisterMap.AdapterWattInfo, out byte adp))
        {
            adapterW = (adp & 0x78) switch
            {
                0 => 330, 8 => 230, 16 => 180, 24 => 150, 32 => 120, 40 => 90, 48 => 65, 56 => 40, 64 => 280, _ => 230
            };
        }
        bool xtuReady = false;
        try
        {
            using var sc = new ServiceController("XTU3SERVICE");
            xtuReady = sc.Status == ServiceControllerStatus.Running;
        }
        catch { }

        bool uefiReady = uefi.TryReadStruct(out var nvram, out _);
        bool isAmd =
            _cachedCpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            _cachedCpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase);
        bool supportsVoltageOffset = !isAmd && (!uefiReady || nvram.ICpuCoreVoltageOffsetSupport != 0);

        return new HardwareCapabilities
        {
            DeviceModel = compat.FullModelName,
            ShortModelName = compat.ShortModelName,
            SystemManufacturer = _cachedSmbios.SystemManufacturer,
            SystemModel = _cachedSmbios.SystemModel,
            ProductName = _cachedSmbios.ProductName,
            BaseBoardManufacturer = _cachedSmbios.BaseBoardManufacturer,
            BaseBoardProduct = _cachedSmbios.BaseBoardProduct,
            CpuName = _cachedCpuName,
            DGpuName = _cachedGpuName,
            IGpuName = _cachedIGpuName,
            PanelModel = _cachedPanelModel,
            PanelHardwareId = _cachedPanelHardwareId,
            DisplaySummary = _cachedDisplaySummary,
            BiosVersion = _cachedBiosVersion,
            EcVersion = _cachedEcVersion,
            ProjectId = realProjectId ?? 0,
            AdapterWatts = adapterW,
            IsHardwareCompatible = compat.IsCompatible,
            IsCompatibilityEvaluated = true,
            CompatibilityTier = compat.Tier,
            CompatibilityFingerprint = compat.HardwareFingerprint,
            OemEnvironmentDetected = _cachedOemEnvDetected,
            CompatibilityNotice = compat.UserNotice,
            IsElevatedBackend = isElevated,
            AcpiDriverReady = _ec.IsAvailable,
            NvApiReady = _nvReady || _lastNvidiaTemp > 0,
            UefiReady = uefiReady,
            XtuServiceReady = xtuReady,
            IsAmdPlatform = isAmd,
            SupportsCpuVoltageOffset = supportsVoltageOffset
        };
    }

    public TelemetrySnapshot Sample()
    {
        var snap = SampleCore(allowSlowExternalQueries: true);
        _latestSnapshot = snap;
        Interlocked.Exchange(ref _lastSnapshotTickMs, Environment.TickCount64);
        return snap;
    }

    private TelemetrySnapshot SampleCore(bool allowSlowExternalQueries)
    {
        double cpuLoad = 0;
        if (GetSystemTimes(out var fi, out var fk, out var fu))
        {
            ulong idle = ToUInt64(fi), kernel = ToUInt64(fk), user = ToUInt64(fu);
            ulong dIdle = idle - _prevIdle, dKernel = kernel - _prevKernel, dUser = user - _prevUser;
            ulong dSys = dKernel + dUser;
            if (dSys > 0) cpuLoad = Math.Round(Math.Clamp((1.0 - (double)dIdle / dSys) * 100.0, 0.0, 100.0), 1);
            _prevIdle = idle; _prevKernel = kernel; _prevUser = user;
        }

        // Genuine Windows Performance Counter CPU frequency (% Processor Performance * Base Clock)
        if (_cpuPerfCounter is not null)
        {
            try
            {
                float perfPct = _cpuPerfCounter.NextValue();
                if (perfPct > 5f && perfPct < 400f)
                    _lastCpuFreqGhz = Math.Round((_cpuBaseClockMhz * (perfPct / 100.0)) / 1000.0, 2);
            }
            catch { }
        }

        if (allowSlowExternalQueries)
        {
            PollNvidiaGpu();
            if ((DateTime.UtcNow - _lastDiskPoll).TotalSeconds >= 30.0)
                _ = Task.Run(PollDiskSmartHealth);
        }

        double cpuTemp = allowSlowExternalQueries
            ? ReadAcpiThermalZoneTemp()
            : (_lastAcpiCpuTemp > 0 ? _lastAcpiCpuTemp : (_lastNvidiaTemp > 0 ? Math.Round(_lastNvidiaTemp + 3.0, 1) : 0));
        int cpuFanRpm = -1, gpuFanRpm = -1, cpuDuty = -1, gpuDuty = -1;
        bool fanError = false;

        if (_ec.IsAvailable)
        {
            if (_ec.TryReadByte(EcRegisterMap.CpuFanRpmHigh, out byte ch) && _ec.TryReadByte(EcRegisterMap.CpuFanRpmLow, out byte cl))
                cpuFanRpm = (ch << 8) | cl;
            if (_ec.TryReadByte(EcRegisterMap.GpuFanRpmHigh, out byte gh) && _ec.TryReadByte(EcRegisterMap.GpuFanRpmLow, out byte gl))
                gpuFanRpm = (gh << 8) | gl;
            if (_ec.TryReadByte(EcRegisterMap.CpuFanDutyX2, out byte cd)) cpuDuty = Math.Clamp(cd / 2, 0, 100);
            if (_ec.TryReadByte(EcRegisterMap.GpuFanDutyX2, out byte gd)) gpuDuty = Math.Clamp(gd / 2, 0, 100);
            if (_ec.TryReadByte(EcRegisterMap.ApOemByte, out byte fAlert)) fanError = (fAlert & 0x04) != 0;
        }

        // Memory
        double ramUsed = 0, ramTotal = 32.0;
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref ms))
        {
            ramTotal = Math.Round(ms.ullTotalPhys / 1073741824.0, 1);
            ramUsed  = Math.Round((ms.ullTotalPhys - ms.ullAvailPhys) / 1073741824.0, 1);
        }

        // Network speed Mbps
        var now = DateTime.UtcNow;
        var (rx, tx) = ReadTotalNetBytes();
        double dt = Math.Max(0.25, (now - _lastNetTime).TotalSeconds);
        double downMbps = Math.Round(Math.Max(0, (rx - _lastRxBytes) * 8.0 / 1_000_000.0 / dt), 2);
        double upMbps   = Math.Round(Math.Max(0, (tx - _lastTxBytes) * 8.0 / 1_000_000.0 / dt), 2);
        _lastRxBytes = rx; _lastTxBytes = tx; _lastNetTime = now;

        // Battery
        var bat = _battery.ReadTelemetry();

        return new TelemetrySnapshot
        {
            TimestampUtc = now,
            CpuTempC = cpuTemp,
            CpuLoadPercent = cpuLoad,
            CpuFreqGhz = _lastCpuFreqGhz,       // Real PerfCounter value, or -1 if unavailable
            CpuPowerWatts = -1,                 // Honest sentinel when ring-0 RAPL/MSR is unavailable
            GpuTempC = _lastNvidiaTemp,
            GpuLoadPercent = _lastNvidiaLoad,
            GpuCoreClockMhz = _lastNvidiaCore,
            GpuMemClockMhz = _lastNvidiaMem,
            GpuPowerWatts = _lastNvidiaW,
            GpuVramUsedGb = _lastNvidiaVramUsed,
            GpuVramTotalGb = _lastNvidiaVramTotal,
            CpuFanRpm = cpuFanRpm,
            CpuFanDutyPercent = cpuDuty,
            GpuFanRpm = gpuFanRpm,
            GpuFanDutyPercent = gpuDuty,
            FanErrorAlert = fanError,
            RamUsedGb = ramUsed,
            RamTotalGb = ramTotal,
            BatteryPercent = bat.Percent,
            AcOnline = bat.AcOnline,
            BatteryPowerWatts = bat.Watts,
            BatteryVoltageV = bat.VoltageV,
            BatteryTempC = bat.TempC,
            BatteryDesignWh = bat.DesignWh,
            BatteryFullChargeWh = bat.FullWh,
            BatteryHealthPercent = bat.HealthPct,
            BatteryCycleCount = bat.Cycles,
            BatteryAbnormal = bat.Abnormal,
            PrimaryDiskModel = string.IsNullOrEmpty(_cachedDiskModel) ? "NVMe PCIe 4.0 SSD" : _cachedDiskModel,
            PrimaryDiskTempC = _cachedDiskTempC,
            PrimaryDiskHealthPercent = _cachedDiskHealthPct,
            NetDownloadMbps = downMbps,
            NetUploadMbps = upMbps
        };
    }

    private double ReadAcpiThermalZoneTemp()
    {
        try
        {
            var opts = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromMilliseconds(900), ReturnImmediately = true };
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"\\.\root\WMI"),
                new ObjectQuery("SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"),
                opts);
            foreach (ManagementObject obj in searcher.Get())
            {
                double deciK = Convert.ToDouble(obj["CurrentTemperature"]);
                double c = (deciK / 10.0) - 273.15;
                if (c > 20 && c < 115)
                {
                    _lastAcpiCpuTemp = Math.Round(c, 1);
                    return _lastAcpiCpuTemp;
                }
            }
        }
        catch { }
        return _lastAcpiCpuTemp > 0 ? _lastAcpiCpuTemp : (_lastNvidiaTemp > 0 ? Math.Round(_lastNvidiaTemp + 3.0, 1) : 0);
    }

    private void PollNvidiaGpu()
    {
        if (_nvReady && _nvmlDevice != IntPtr.Zero)
        {
            try
            {
                if (nvmlDeviceGetTemperature(_nvmlDevice, 0, out uint temp) == 0) _lastNvidiaTemp = temp;
                if (nvmlDeviceGetUtilizationRates(_nvmlDevice, out var util) == 0) _lastNvidiaLoad = util.Gpu;
                if (nvmlDeviceGetClockInfo(_nvmlDevice, 0, out uint gfx) == 0) _lastNvidiaCore = (int)gfx;
                if (nvmlDeviceGetClockInfo(_nvmlDevice, 2, out uint mem) == 0) _lastNvidiaMem = (int)mem;
                if (nvmlDeviceGetPowerUsage(_nvmlDevice, out uint mw) == 0) _lastNvidiaW = Math.Round(mw / 1000.0, 1);
                if (nvmlDeviceGetMemoryInfo(_nvmlDevice, out var vram) == 0 && vram.Total > 0)
                {
                    _lastNvidiaVramUsed = Math.Round(vram.Used / 1073741824.0, 2);
                    _lastNvidiaVramTotal = Math.Round(vram.Total / 1073741824.0, 1);
                }
                return;
            }
            catch { _nvReady = false; }
        }

        if ((DateTime.UtcNow - _lastSmiPoll).TotalSeconds < 2.0) return;
        _lastSmiPoll = DateTime.UtcNow;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("nvidia-smi",
                "--query-gpu=name,temperature.gpu,utilization.gpu,clocks.current.graphics,clocks.current.memory,power.draw,memory.used,memory.total --format=csv,noheader,nounits")
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            });
            if (proc is null) return;

            // Async read BEFORE WaitForExit so a hung nvidia-smi can NEVER deadlock the telemetry thread!
            var readTask = proc.StandardOutput.ReadLineAsync();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return;
            }
            string line = readTask.Wait(250) ? (readTask.Result ?? "") : "";
            var parts = line.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length >= 8)
            {
                _cachedGpuName = parts[0];
                if (double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double t)) _lastNvidiaTemp = t;
                if (double.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double u)) _lastNvidiaLoad = u;
                if (int.TryParse(parts[3], out int clk)) _lastNvidiaCore = clk;
                if (int.TryParse(parts[4], out int mclk)) _lastNvidiaMem = mclk;
                if (double.TryParse(parts[5], NumberStyles.Any, CultureInfo.InvariantCulture, out double pw)) _lastNvidiaW = Math.Round(pw, 1);
                if (double.TryParse(parts[6], NumberStyles.Any, CultureInfo.InvariantCulture, out double vu)) _lastNvidiaVramUsed = Math.Round(vu / 1024.0, 2);
                if (double.TryParse(parts[7], NumberStyles.Any, CultureInfo.InvariantCulture, out double vt)) _lastNvidiaVramTotal = Math.Round(vt / 1024.0, 1);
            }
        }
        catch { }
    }

    private static (long Rx, long Tx) ReadTotalNetBytes()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                {
                    var st = nic.GetIPv4Statistics();
                    rx += st.BytesReceived;
                    tx += st.BytesSent;
                }
            }
        }
        catch { }
        return (rx, tx);
    }

    public void Dispose()
    {
        _disposed = true;
        try { _cpuPerfCounter?.Dispose(); } catch { }
    }
}

public sealed class HardwareOrchestrator : IDisposable
{
    private readonly IEcTransport _ec;
    private readonly IUefiTransport _uefi;
    private readonly PerformanceEngine _perf;
    private readonly SingleZoneRgbEngine _rgb;
    private readonly BatteryEngine _battery;
    private readonly DisplayColorEngine _display;
    private readonly GeneralDevicesEngine _general;
    private readonly TelemetryEngine _telemetry;
    private readonly string _stateFilePath;
    private readonly bool _enforceCompatibilityGate;
    private readonly object _gate = new();

    private ConsoleFullState _state;
    private DateTime? _lastBsodRestoredUtc;
    private ManagementEventWatcher? _wmiScanWatcher;
    private bool _suppressAutoSaveDueToCorruptLoad;
    private DateTime _lastStateFileWriteUtc = DateTime.MinValue;
    private long _lastStateFileLength = -1;
    private volatile TakeoverStatus? _cachedTakeover;
    private long _lastTakeoverProbeTickMs;

    // Anti-feedback-loop timestamps: EC emits WMI scan codes (167 / 176) right after our own writes!
    private DateTime _lastSelfFanBoostWriteUtc = DateTime.MinValue;
    private DateTime _lastSelfModeWriteUtc = DateTime.MinValue;

    public event Action<HardwareOsdEvent>? OsdEventRaised;

    private bool IsHardwareWriteBlocked =>
        _enforceCompatibilityGate &&
        _state.Capabilities.IsCompatibilityEvaluated &&
        !_state.Capabilities.IsHardwareCompatible;

    public HardwareOrchestrator(
        IEcTransport? ec = null,
        IUefiTransport? uefi = null,
        string? stateFilePath = null,
        bool? enforceCompatibilityGate = null,
        SmbiosIdentity? smbiosOverride = null)
    {
        _enforceCompatibilityGate = enforceCompatibilityGate ?? (ec is null);
        _ec = ec ?? new NativeAcpiEcTransport();
        _uefi = uefi ?? new NativeUefiTransport();
        _perf = new PerformanceEngine(_ec, _uefi);
        _rgb = new SingleZoneRgbEngine(_ec);
        _battery = new BatteryEngine(_ec);
        _display = new DisplayColorEngine();
        _general = new GeneralDevicesEngine(_ec, _uefi);
        _telemetry = new TelemetryEngine(_ec, _battery, smbiosOverride);

        _stateFilePath = stateFilePath ?? ConsolePaths.StateFilePath;
        _state = LoadOrCreateInitialState();
        (_lastStateFileWriteUtc, _lastStateFileLength) = TryGetStateFileMetadata();
        if (!IsHardwareWriteBlocked)
        {
            RunBootGuardrails();
            TryStartWmiScanCodeWatcher();
        }
    }

    private ConsoleFullState LoadOrCreateInitialState()
    {
        var loadRes = ConsoleStateStore.Load(_stateFilePath);
        ConsoleFullState? loaded = loadRes.State;
        if (loadRes.Outcome == ConsoleStateLoadOutcome.CorruptPreserved)
        {
            _suppressAutoSaveDueToCorruptLoad = true;
        }

        var prefs = loaded?.Preferences ?? new AppPreferences();
        var caps = _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: prefs.ExperimentalCompatibilityFingerprint);
        var topology = GeneralDevicesEngine.ProbeOsDisplayGpuTopology();
        caps = caps with
        {
            ActiveDisplayTopology = topology.Summary,
            DGpuName = string.IsNullOrEmpty(caps.DGpuName) ? topology.DGpuName : caps.DGpuName,
            IGpuName = string.IsNullOrEmpty(caps.IGpuName) ? topology.IGpuName : caps.IGpuName
        };

        var tel = _telemetry.GetLatestSnapshotFast();
        var iccList = _display.DiscoverIccProfiles(caps.PanelHardwareId);
        var liveColor = _display.QueryLiveColorState(iccList);
        var gpuBounds = _telemetry.GetGpuPowerBounds();

        // Clean out legacy explorer.exe / dummy sample bindings from v1 state files
        var appBinding = loaded?.AppBinding ?? new AppBindingConfig();
        if (appBinding.Rules.Any(r => r.ProcessName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)))
        {
            appBinding = appBinding with
            {
                Rules = appBinding.Rules
                    .Where(r => !r.ProcessName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                    .ToList()
            };
        }

        bool allowEcRead = caps.IsHardwareCompatible || caps.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate;
        var perf = ReadLivePerformanceState(loaded?.Performance, allowEcRead, caps, gpuBounds);

        bool hasBright = _general.TryGetScreenBrightness(out int hwBright, out var brightStatus);
        var (hwCam, camStatus) = _general.ReadWebcamState();
        var muxRead = _general.ReadMuxState(caps.IsAmdPlatform, caps.IsElevatedBackend, topology);
        if (muxRead.RawCode.HasValue && !caps.IsAmdPlatform)
        {
            prefs = CaptureObservedHybridMux(prefs, muxRead.RawCode.Value, caps.CompatibilityFingerprint);
        }

        var general = ReadLiveGeneralState(
            loaded?.General ?? new GeneralSettings(),
            allowEcRead,
            hasBright,
            hwBright,
            brightStatus,
            hwCam,
            camStatus,
            muxRead);

        var battery = ReadLiveBatteryState(loaded?.Battery ?? new BatterySettings(), allowEcRead);
        var lighting = ReadLiveLightingState(loaded?.Lighting ?? new KeyboardLightingSettings(), allowEcRead, !tel.AcOnline);
        var display = BuildLiveDisplayState(loaded?.Display ?? new DisplaySettings(), iccList, liveColor);

        bool applyStartupOnBoot = loaded?.Takeover.ApplyStartupModeOnBoot ?? false;
        var startupMode = loaded?.Takeover.ConfiguredStartupMode ?? OperatingMode.Balanced;

        return new ConsoleFullState
        {
            Capabilities = caps,
            General = general,
            Performance = perf,
            Lighting = lighting,
            Battery = battery,
            Display = display,
            Safety = new SafetyGuardrailStatus { OnBatteryPower = !tel.AcOnline, FanSafetyFloorActive = perf.FanCurve.SafetyFloorEnabled },
            Telemetry = tel,
            Takeover = GetTakeoverStatusFast(applyStartupOnBoot, startupMode, forceRefresh: true),
            AppBinding = appBinding,
            Preferences = prefs
        };
    }

    private PerformanceSettings ReadLivePerformanceState(
        PerformanceSettings? fallback,
        bool allowEcRead,
        HardwareCapabilities caps,
        (int DefaultTgpWatts, int MaxTgpWatts) gpuBounds)
    {
        var basePerf = fallback ?? PerformanceEngine.CreatePreset(OperatingMode.Balanced);
        basePerf = basePerf with { AppBindings = new List<AppProfileBindingRule>() };

        int gpuBase = gpuBounds.DefaultTgpWatts is >= 35 and <= 200
            ? gpuBounds.DefaultTgpWatts
            : (basePerf.GpuBaseTgpWatts is >= 35 and <= 200 ? basePerf.GpuBaseTgpWatts : 100);
        int gpuMax = gpuBounds.MaxTgpWatts is >= 35 and <= 250
            ? Math.Max(gpuBase, gpuBounds.MaxTgpWatts)
            : Math.Max(gpuBase, basePerf.GpuMaxTgpWatts is >= 35 and <= 250 ? basePerf.GpuMaxTgpWatts : 140);

        if (!allowEcRead || !_perf.TryReadCurrentModeAndBoost(out var hwMode, out bool hwBoost))
        {
            var curveFallback = basePerf.FanCurve.CpuPoints.Count >= 16
                ? basePerf.FanCurve
                : PerformanceEngine.CreateDefaultCurve(basePerf.Mode);
            return basePerf with
            {
                ReadStatus = allowEcRead ? HardwareItemStatus.UnavailableRetryable : HardwareItemStatus.Available,
                GpuBaseTgpWatts = gpuBase,
                GpuMaxTgpWatts = gpuMax,
                FanCurve = curveFallback
            };
        }

        var meta = _perf.ReadFactoryPowerMetadata();
        var modePreset = _perf.CreatePresetForHardware(hwMode);

        int pl1 = modePreset.CpuPl1Watts;
        int pl2 = modePreset.CpuPl2Watts;
        int pl4 = modePreset.CpuPl4Watts;
        if (_perf.TryReadActivePowerLimits(out int activePl1, out int activePl2, out int activePl4))
        {
            (pl1, pl2, pl4) = (activePl1, activePl2, activePl4);
        }
        else if (hwMode == OperatingMode.Custom && fallback is not null && fallback.Mode == OperatingMode.Custom)
        {
            (pl1, pl2, pl4) = SafetyGuardrails.SanitizePowerLimits(
                fallback.CpuPl1Watts,
                fallback.CpuPl2Watts,
                fallback.CpuPl4Watts,
                meta.MaxPl1,
                meta.MaxPl2);
        }

        int tcc = _perf.TryReadCpuTccOffset(out int hwTcc) ? hwTcc : modePreset.CpuTccOffsetC;
        int ctgp = basePerf.GpuConfigurableTgpWatts;
        int db = basePerf.GpuDynamicBoostWatts;
        if (_perf.TryReadGpuEcPowerSettings(gpuBase, gpuMax, out int hwCtgp, out int hwDb))
        {
            ctgp = hwCtgp;
            db = hwDb;
        }

        int voltageMv = 0;
        if (caps.SupportsCpuVoltageOffset && _uefi.TryReadStruct(out var nvram, out _))
        {
            voltageMv = nvram.ICpuCoreVoltageOffsetNegativeValue > 0
                ? -nvram.ICpuCoreVoltageOffsetNegativeValue
                : nvram.ICpuCoreVoltageOffsetValue;
        }

        FanCurveTable liveCurve = _perf.TryReadValidRamFan1p5Table(out var hwCurve, basePerf.FanCurve.SafetyFloorEnabled)
            ? hwCurve
            : (basePerf.FanCurve.CpuPoints.Count >= 16 ? basePerf.FanCurve : PerformanceEngine.CreateDefaultCurve(hwMode));

        return basePerf with
        {
            ReadStatus = HardwareItemStatus.Available,
            Mode = hwMode,
            FanBoostEnabled = hwBoost,
            CpuPl1Watts = pl1,
            CpuPl2Watts = pl2,
            CpuPl4Watts = pl4,
            OfficeDefaultPl1Watts = meta.OfficePl1,
            BalancedDefaultPl1Watts = meta.BalancedPl1,
            TurboDefaultPl1Watts = meta.TurboPl1,
            CpuPl1MaxWatts = meta.MaxPl1,
            CpuPl2MaxWatts = meta.MaxPl2,
            CpuTccOffsetC = tcc,
            CpuVoltageOffsetMv = caps.SupportsCpuVoltageOffset ? voltageMv : 0,
            GpuConfigurableTgpWatts = ctgp,
            GpuBaseTgpWatts = gpuBase,
            GpuMaxTgpWatts = gpuMax,
            GpuDynamicBoostWatts = db,
            FanCurve = liveCurve
        };
    }

    private GeneralSettings ReadLiveGeneralState(
        GeneralSettings current,
        bool allowEcRead,
        bool hasBright,
        int hwBright,
        HardwareItemStatus brightStatus,
        bool? hwCam,
        HardwareItemStatus camStatus,
        MuxStateReadResult muxRead)
    {
        var general = current;
        if (allowEcRead && _general.TryReadEcFlags(out bool winLock, out bool usbCharge, out bool fnLock, out bool acRec))
        {
            bool tpEnabled = _general.TryReadTouchpadEcEnabled(out bool hwTp) ? hwTp : general.TouchpadEnabled;
            general = general with
            {
                WinKeyLocked = winLock,
                UsbSleepChargeEnabled = usbCharge,
                FnKeyLocked = fnLock,
                AcRecoveryEnabled = acRec,
                TouchpadEnabled = tpEnabled,
                EcFlagsStatus = HardwareItemStatus.Available
            };
        }
        else if (allowEcRead)
        {
            general = general with { EcFlagsStatus = HardwareItemStatus.UnavailableRetryable };
        }

        return general with
        {
            ScreenBrightnessPercent = hasBright ? hwBright : general.ScreenBrightnessPercent,
            BrightnessStatus = brightStatus,
            CurrentMuxMode = muxRead.Mode,
            MuxStatus = muxRead.Status,
            MuxStatusReason = muxRead.Reason,
            WebcamEnabled = hwCam ?? general.WebcamEnabled,
            WebcamStatus = camStatus
        };
    }

    private BatterySettings ReadLiveBatteryState(BatterySettings current, bool allowEcRead)
    {
        if (!allowEcRead) return current;
        if (_battery.TryReadHardwareSettings(out var hwBat)) return hwBat;
        return current with { ReadStatus = HardwareItemStatus.UnavailableRetryable };
    }

    private KeyboardLightingSettings ReadLiveLightingState(KeyboardLightingSettings current, bool allowEcRead, bool onBattery)
    {
        if (!allowEcRead) return current;
        if (_rgb.TryReadFullHardwareState(current, onBattery, out var hwLight)) return hwLight;
        return current with { ReadStatus = HardwareItemStatus.UnavailableRetryable };
    }

    private static DisplaySettings BuildLiveDisplayState(
        DisplaySettings current,
        List<string> iccList,
        (string ActiveIccProfile, bool FactoryCalibrationActive, bool? IsLinearNeutralGamma) liveColor)
    {
        string activeIcc = !string.IsNullOrWhiteSpace(liveColor.ActiveIccProfile)
            ? liveColor.ActiveIccProfile
            : (string.IsNullOrEmpty(current.ActiveIccProfile) ? (iccList.FirstOrDefault() ?? "") : current.ActiveIccProfile);

        var next = current with
        {
            AvailableIccProfiles = iccList,
            ActiveIccProfile = activeIcc,
            FactoryCalibrationActive = liveColor.FactoryCalibrationActive
        };

        if (liveColor.IsLinearNeutralGamma == true && next.Preset != DisplayPresetMode.Standard)
        {
            next = DisplayColorEngine.CreatePreset(DisplayPresetMode.Standard, next);
        }
        return next;
    }

    private TakeoverStatus GetTakeoverStatusFast(bool applyOnBoot, OperatingMode startupMode, bool forceRefresh = false)
    {
        var cached = _cachedTakeover;
        long now = Environment.TickCount64;
        if (!forceRefresh && cached is not null && now - Interlocked.Read(ref _lastTakeoverProbeTickMs) < 4000)
        {
            return cached.ConfiguredStartupMode == startupMode && cached.ApplyStartupModeOnBoot == applyOnBoot
                ? cached
                : cached with { ApplyStartupModeOnBoot = applyOnBoot, ConfiguredStartupMode = startupMode };
        }

        var probed = ProbeTakeoverStatus(applyOnBoot, startupMode);
        _cachedTakeover = probed;
        Interlocked.Exchange(ref _lastTakeoverProbeTickMs, now);
        return probed;
    }

    public ConsoleFullState SyncFromHardware()
    {
        string expFp;
        bool applyOnBoot;
        OperatingMode startupMode;
        lock (_gate)
        {
            ReconcileExternalDiskConsentLocked();
            expFp = _state.Preferences.ExperimentalCompatibilityFingerprint;
            applyOnBoot = _state.Takeover.ApplyStartupModeOnBoot;
            startupMode = _state.Takeover.ConfiguredStartupMode;
        }

        // Run potentially slow telemetry/WMI/ServiceController probes OUTSIDE _gate
        var tel = _telemetry.Sample();
        var caps = _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: expFp);
        var topology = GeneralDevicesEngine.ProbeOsDisplayGpuTopology();
        caps = caps with
        {
            ActiveDisplayTopology = topology.Summary,
            DGpuName = string.IsNullOrEmpty(caps.DGpuName) ? topology.DGpuName : caps.DGpuName,
            IGpuName = string.IsNullOrEmpty(caps.IGpuName) ? topology.IGpuName : caps.IGpuName
        };
        bool hasBright = _general.TryGetScreenBrightness(out int hwBright, out var brightStatus);
        var muxRead = _general.ReadMuxState(caps.IsAmdPlatform, caps.IsElevatedBackend, topology);
        var (hwCam, camStatus) = _general.ReadWebcamState();
        var gpuBounds = _telemetry.GetGpuPowerBounds();
        var iccList = _display.DiscoverIccProfiles(caps.PanelHardwareId);
        var liveColor = _display.QueryLiveColorState(iccList);
        var takeover = GetTakeoverStatusFast(applyOnBoot, startupMode, forceRefresh: true);

        lock (_gate)
        {
            ReconcileExternalDiskConsentLocked();
            if (!string.Equals(expFp, _state.Preferences.ExperimentalCompatibilityFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                caps = _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: _state.Preferences.ExperimentalCompatibilityFingerprint) with
                {
                    ActiveDisplayTopology = topology.Summary,
                    DGpuName = string.IsNullOrEmpty(caps.DGpuName) ? topology.DGpuName : caps.DGpuName,
                    IGpuName = string.IsNullOrEmpty(caps.IGpuName) ? topology.IGpuName : caps.IGpuName
                };
            }

            bool allowEcRead = caps.IsHardwareCompatible || caps.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate;
            var perf = ReadLivePerformanceState(_state.Performance, allowEcRead, caps, gpuBounds);
            var general = ReadLiveGeneralState(_state.General, allowEcRead, hasBright, hwBright, brightStatus, hwCam, camStatus, muxRead);
            var battery = ReadLiveBatteryState(_state.Battery, allowEcRead);
            var lighting = ReadLiveLightingState(_state.Lighting, allowEcRead, !tel.AcOnline);
            var display = BuildLiveDisplayState(_state.Display, iccList, liveColor);

            var nextPrefs = muxRead.RawCode.HasValue && !caps.IsAmdPlatform
                ? CaptureObservedHybridMux(_state.Preferences, muxRead.RawCode.Value, caps.CompatibilityFingerprint)
                : _state.Preferences;
            bool observedMuxUpdated = nextPrefs != _state.Preferences;

            _state = _state with
            {
                Capabilities = caps,
                Telemetry = tel,
                Performance = perf,
                General = general,
                Battery = battery,
                Lighting = lighting,
                Display = display,
                Preferences = nextPrefs,
                Safety = _state.Safety with { OnBatteryPower = !tel.AcOnline },
                Takeover = takeover
            };
            if (observedMuxUpdated && !IsHardwareWriteBlocked)
                SaveState();
            return _state;
        }
    }

    private void RunBootGuardrails()
    {
        if (!_state.Preferences.AutoRestoreOnCrashEnabled) return;

        var (bsod, lastUtc) = SafetyGuardrails.CheckAbnormalShutdownEvent(_lastBsodRestoredUtc);
        bool biosRecovery = _uefi.TryReadStruct(out var nvram, out int sz) && nvram.OverClockRecoveryFlag == 1;
        if (bsod || biosRecovery)
        {
            _lastBsodRestoredUtc = DateTime.UtcNow;
            var safePerf = _perf.CreatePresetForHardware(OperatingMode.Balanced);
            _lastSelfModeWriteUtc = DateTime.UtcNow;
            _perf.ApplyModeAndSettings(safePerf, !_state.Telemetry.AcOnline);
            if (biosRecovery)
            {
                nvram.OverClockRecoveryFlag = 0;
                _uefi.TryWriteStruct(nvram, sz);
            }
            _state = _state with
            {
                Performance = safePerf,
                Safety = _state.Safety with
                {
                    BsodRollbackTriggered = true,
                    LastBsodEventUtc = lastUtc,
                    LastGuardrailNotice = "检测到上次异常重启/蓝屏，硬件安全护栏已自动恢复所有自定义超频与风扇曲线至安全默认。"
                }
            };
            SaveState();
        }
    }

    /// <summary>
    /// Collects a strictly read-only deep hardware diagnostic snapshot (OEM registry matrix,
    /// UEFI UniWillVariable capability header, EC register baseline, GPU TGP bounds, HID VID/PID).
    /// Safe to invoke even when hardware writes are locked on unadapted/candidate machines.
    /// </summary>
    public HardwareDiagnosticSnapshot CollectDeepDiagnostics(bool collectedByElevatedService = false)
    {
        string cpuName;
        bool nvReady;
        lock (_gate)
        {
            cpuName = _state.Capabilities.CpuName;
            nvReady = _perf.NvControlReady;
        }
        return HardwareDiagnosticCollector.Collect(_ec, _uefi, cpuName, collectedByElevatedService, nvReady);
    }

    public void EnsureApExistIfActive()
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked || !_ec.IsAvailable) return;
            _perf.EnsureApExistEnabled();
        }
    }

    public void ClearApExistForShutdown()
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked || !_ec.IsAvailable) return;
            _perf.ClearApExistOnShutdown();
        }
    }

    public ConsoleFullState GetFullState()
    {
        // Never hold _gate while querying telemetry or ServiceController (ADR-0010)!
        var tel = _telemetry.GetLatestSnapshotFast();
        bool applyOnBoot;
        OperatingMode startupMode;
        lock (_gate)
        {
            applyOnBoot = _state.Takeover.ApplyStartupModeOnBoot;
            startupMode = _state.Takeover.ConfiguredStartupMode;
        }
        var takeover = GetTakeoverStatusFast(applyOnBoot, startupMode);

        lock (_gate)
        {
            ReconcileExternalDiskConsentLocked();

            // Keep FanBoost / Mode synced with real EC if changed externally
            var perf = _state.Performance;
            if (_perf.TryReadCurrentModeAndBoost(out var hwMode, out bool hwBoost))
            {
                perf = perf with { Mode = hwMode, FanBoostEnabled = hwBoost };
            }
            _state = _state with
            {
                Telemetry = tel,
                Performance = perf,
                Safety = _state.Safety with { OnBatteryPower = !tel.AcOnline },
                Takeover = takeover
            };
            return _state;
        }
    }

    public TelemetrySnapshot GetTelemetryOnly()
    {
        var tel = _telemetry.GetLatestSnapshotFast();
        lock (_gate) { _state = _state with { Telemetry = tel }; }
        return tel;
    }

    public (bool Success, string Message, ConsoleFullState State) SetOperatingMode(
        OperatingMode mode,
        bool raiseOsd = false,
        bool persistState = true)
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked)
                return (false, "当前电脑暂未适配，性能模式控制已停用", _state);

            bool onBattery = !_state.Telemetry.AcOnline;
            bool guardEnabled = _state.Preferences.BatteryAutoSaveEnabled;
            var (allowed, effectiveMode, notice) = guardEnabled
                ? SafetyGuardrails.EvaluateBatteryModeGuard(mode, onBattery)
                : (true, mode, string.Empty);

            var nextPerf = _perf.CreatePresetForHardware(effectiveMode) with
            {
                FanBoostEnabled = _state.Performance.FanBoostEnabled,
                CustomProfileIndex = _state.Performance.CustomProfileIndex
            };

            _lastSelfModeWriteUtc = DateTime.UtcNow;
            _lastSelfFanBoostWriteUtc = DateTime.UtcNow;
            _perf.ApplyModeAndSettings(nextPerf, onBattery && guardEnabled, _state.Capabilities.SupportsCpuVoltageOffset);
            _state = _state with
            {
                Performance = nextPerf,
                Safety = _state.Safety with { OnBatteryPower = onBattery, BatteryOcLockActive = !allowed, LastGuardrailNotice = notice }
            };
            if (persistState)
                SaveState(isExplicitUserWrite: true);
            if (raiseOsd) RaiseModeOsd(effectiveMode);
            return (allowed, allowed ? $"已切换至 {ModeDisplayName(effectiveMode)}" : notice, _state);
        }
    }

    public (bool Success, string Message, ConsoleFullState State) SetFanBoost(bool enabled, bool raiseOsd = false)
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked)
                return (false, "当前电脑暂未适配，强冷控制已停用", _state);

            // Prevent redundant EC writes that trigger extra WMI scan codes
            if (_perf.TryReadCurrentModeAndBoost(out _, out bool hwBoost) && hwBoost == enabled && _state.Performance.FanBoostEnabled == enabled)
            {
                return (true, enabled ? "一键强冷已开启" : "一键强冷已关闭", _state);
            }

            _lastSelfFanBoostWriteUtc = DateTime.UtcNow;
            bool ok = _perf.SetFanBoostOnly(_state.Performance.Mode, enabled);
            if (!ok)
            {
                return (false, "EC 硬件通道未就绪，无法切换强冷状态", _state);
            }

            var nextPerf = _state.Performance with { FanBoostEnabled = enabled };
            _state = _state with { Performance = nextPerf };
            SaveState(isExplicitUserWrite: true);

            if (raiseOsd)
            {
                OsdEventRaised?.Invoke(new HardwareOsdEvent
                {
                    ScanCode = 167,
                    Title = enabled ? "一键强冷已开启" : "一键强冷已关闭",
                    Subtitle = enabled ? "双风扇全速散热降温" : "已恢复智能温控调速",
                    IconGlyph = "\uE9CA",
                    AccentHex = "#14B8A6"
                });
            }
            return (true, enabled ? "一键强冷已开启" : "一键强冷已关闭", _state);
        }
    }

    public ConsoleFullState UpdatePerformance(PerformanceSettings updated) =>
        UpdatePerformanceDetailed(updated).State;

    public (bool Success, string Message, ConsoleFullState State) UpdatePerformanceDetailed(PerformanceSettings updated)
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked) return (false, "当前电脑暂未适配，性能参数控制已停用", _state);
            var prev = _state.Performance;
            bool onBattery = !_state.Telemetry.AcOnline && _state.Preferences.BatteryAutoSaveEnabled;
            int maxPl1 = Math.Max(140, Math.Max(prev.CpuPl1MaxWatts, updated.CpuPl1MaxWatts));
            int maxPl2 = Math.Max(165, Math.Max(prev.CpuPl2MaxWatts, updated.CpuPl2MaxWatts));
            var (pl1, pl2, pl4) = SafetyGuardrails.SanitizePowerLimits(
                updated.CpuPl1Watts,
                updated.CpuPl2Watts,
                updated.CpuPl4Watts,
                maxPl1,
                maxPl2);
            var safeCurve = updated.FanCurve with
            {
                CpuPoints = SafetyGuardrails.SanitizeFanCurve(updated.FanCurve.CpuPoints, updated.FanCurve.SafetyFloorEnabled),
                GpuPoints = SafetyGuardrails.SanitizeFanCurve(updated.FanCurve.GpuPoints, updated.FanCurve.SafetyFloorEnabled)
            };
            var clean = updated with
            {
                ReadStatus = HardwareItemStatus.Available,
                CpuPl1Watts = pl1,
                CpuPl2Watts = pl2,
                CpuPl4Watts = pl4,
                OfficeDefaultPl1Watts = updated.OfficeDefaultPl1Watts > 0 ? updated.OfficeDefaultPl1Watts : prev.OfficeDefaultPl1Watts,
                BalancedDefaultPl1Watts = updated.BalancedDefaultPl1Watts > 0 ? updated.BalancedDefaultPl1Watts : prev.BalancedDefaultPl1Watts,
                TurboDefaultPl1Watts = updated.TurboDefaultPl1Watts > 0 ? updated.TurboDefaultPl1Watts : prev.TurboDefaultPl1Watts,
                CpuPl1MaxWatts = maxPl1,
                CpuPl2MaxWatts = maxPl2,
                GpuBaseTgpWatts = updated.GpuBaseTgpWatts > 0 ? updated.GpuBaseTgpWatts : prev.GpuBaseTgpWatts,
                GpuMaxTgpWatts = updated.GpuMaxTgpWatts > 0 ? updated.GpuMaxTgpWatts : prev.GpuMaxTgpWatts,
                CpuVoltageOffsetMv = _state.Capabilities.SupportsCpuVoltageOffset ? updated.CpuVoltageOffsetMv : 0,
                FanCurve = safeCurve
            };

            bool modeOrBoostChanged = prev.Mode != clean.Mode || prev.FanBoostEnabled != clean.FanBoostEnabled;
            bool voltageChanged = _state.Capabilities.SupportsCpuVoltageOffset && prev.CpuVoltageOffsetMv != clean.CpuVoltageOffsetMv;
            bool powerOrGpuChanged =
                prev.CpuPl1Watts != clean.CpuPl1Watts ||
                prev.CpuPl2Watts != clean.CpuPl2Watts ||
                prev.CpuPl4Watts != clean.CpuPl4Watts ||
                prev.CpuTccOffsetC != clean.CpuTccOffsetC ||
                voltageChanged ||
                prev.GpuCoreClockOffsetMhz != clean.GpuCoreClockOffsetMhz ||
                prev.GpuMemClockOffsetMhz != clean.GpuMemClockOffsetMhz ||
                prev.GpuConfigurableTgpWatts != clean.GpuConfigurableTgpWatts ||
                prev.GpuDynamicBoostWatts != clean.GpuDynamicBoostWatts ||
                prev.GpuTempLimitC != clean.GpuTempLimitC;
            bool whisperChanged =
                prev.WhisperModeEnabled != clean.WhisperModeEnabled ||
                prev.WhisperTargetFps != clean.WhisperTargetFps;
            bool fanCurveChanged = !AreFanCurvesEqual(prev.FanCurve, clean.FanCurve);

            bool fanVerified = true;
            string fanWarning = "";

            // ADR-0006 safety boundary: ANY mode/boost transition runs full OEM ApplyModeAndSettings;
            // only strictly isolated same-mode sub-operations skip unrelated hardware domains.
            if (modeOrBoostChanged || (powerOrGpuChanged && fanCurveChanged))
            {
                _lastSelfModeWriteUtc = DateTime.UtcNow;
                _lastSelfFanBoostWriteUtc = DateTime.UtcNow;
                (fanVerified, fanWarning) = _perf.ApplyModeAndSettings(clean, onBattery, _state.Capabilities.SupportsCpuVoltageOffset);
            }
            else if (whisperChanged && !powerOrGpuChanged && !fanCurveChanged)
            {
                _perf.ApplyWhisperModeOnly(clean);
            }
            else if (fanCurveChanged && !powerOrGpuChanged && !whisperChanged)
            {
                (fanVerified, fanWarning) = _perf.ApplyFanCurveOnly(clean.FanCurve);
            }
            else if ((powerOrGpuChanged || whisperChanged) && !fanCurveChanged)
            {
                _perf.ApplyPowerAndGpuTuningOnly(clean, onBattery, voltageChanged, _state.Capabilities.SupportsCpuVoltageOffset);
            }

            _state = _state with
            {
                Performance = clean,
                Safety = _state.Safety with { FanSafetyFloorActive = clean.FanCurve.SafetyFloorEnabled }
            };
            SaveState(isExplicitUserWrite: true);
            return (fanVerified, fanVerified ? "性能设置已生效" : fanWarning, _state);
        }
    }

    private static bool AreFanCurvesEqual(FanCurveTable a, FanCurveTable b)
    {
        if (a.IndependentControl != b.IndependentControl ||
            a.SmoothSwitchMs != b.SmoothSwitchMs ||
            a.SafetyFloorEnabled != b.SafetyFloorEnabled ||
            a.CpuPoints.Count != b.CpuPoints.Count ||
            a.GpuPoints.Count != b.GpuPoints.Count)
            return false;

        for (int i = 0; i < a.CpuPoints.Count; i++)
        {
            if (a.CpuPoints[i] != b.CpuPoints[i]) return false;
        }
        for (int i = 0; i < a.GpuPoints.Count; i++)
        {
            if (a.GpuPoints[i] != b.GpuPoints[i]) return false;
        }
        return true;
    }

    public (bool Success, string Message, ConsoleFullState State) UpdateGeneral(GeneralSettings updated)
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked)
                return (false, "当前电脑暂未适配，硬件开关已停用", _state);

            var effective = _state.General;
            bool allOk = true;
            var errors = new List<string>();

            if (updated.WinKeyLocked != effective.WinKeyLocked)
            {
                if (_general.SetWinKeyLock(updated.WinKeyLocked))
                    effective = effective with { WinKeyLocked = updated.WinKeyLocked };
                else { allOk = false; errors.Add("Win 键锁定写入失败（EC 未就绪）"); }
            }
            if (updated.UsbSleepChargeEnabled != effective.UsbSleepChargeEnabled)
            {
                if (_general.SetUsbSleepCharge(updated.UsbSleepChargeEnabled))
                    effective = effective with { UsbSleepChargeEnabled = updated.UsbSleepChargeEnabled };
                else { allOk = false; errors.Add("关机 USB 供电写入失败（EC 未就绪）"); }
            }
            if (updated.TouchpadEnabled != effective.TouchpadEnabled)
            {
                // Sync EC touchpad LED/flag; Session-1 Precision TouchPad toggle is executed by ConsoleBackendClient/TrayOsd
                _general.SetTouchpadEcFlag(updated.TouchpadEnabled);
                effective = effective with { TouchpadEnabled = updated.TouchpadEnabled };
            }
            if (updated.FnKeyLocked != effective.FnKeyLocked)
            {
                if (_general.SetFnKeyLock(updated.FnKeyLocked))
                    effective = effective with { FnKeyLocked = updated.FnKeyLocked };
                else { allOk = false; errors.Add("Fn 锁定写入失败（EC/UEFI 未就绪）"); }
            }
            if (updated.AcRecoveryEnabled != effective.AcRecoveryEnabled)
            {
                var (acOk, _, acMsg) = _general.SetAcRecoveryDetailed(updated.AcRecoveryEnabled, _state.Capabilities.IsElevatedBackend);
                if (acOk) effective = effective with { AcRecoveryEnabled = updated.AcRecoveryEnabled };
                else { allOk = false; errors.Add(string.IsNullOrWhiteSpace(acMsg) ? "接通电源自启写入失败" : acMsg); }
            }
            if (updated.ScreenBrightnessPercent != effective.ScreenBrightnessPercent)
            {
                if (_general.SetScreenBrightness(updated.ScreenBrightnessPercent))
                    effective = effective with { ScreenBrightnessPercent = updated.ScreenBrightnessPercent };
                else { allOk = false; errors.Add("屏幕亮度调节失败"); }
            }
            if (updated.WebcamEnabled != effective.WebcamEnabled)
            {
                var (camOk, _, camMsg) = _general.SetWebcamEnabledDetailed(updated.WebcamEnabled, _state.Capabilities.IsElevatedBackend);
                if (camOk) effective = effective with { WebcamEnabled = updated.WebcamEnabled };
                else { allOk = false; errors.Add(camMsg); }
            }

            // User-session managed flags (Osd, KeyboardSleepMinutes, Wifi, Bluetooth) are persisted cleanly
            effective = effective with
            {
                OsdEnabled = updated.OsdEnabled,
                KeyboardSleepMinutes = updated.KeyboardSleepMinutes,
                WifiEnabled = updated.WifiEnabled,
                BluetoothEnabled = updated.BluetoothEnabled
            };

            _state = _state with { General = effective };
            SaveState(isExplicitUserWrite: true);
            return (allOk, allOk ? "设置已生效" : string.Join("；", errors), _state);
        }
    }

    public (bool Success, string Message, ConsoleFullState State) SetMuxMode(MuxDisplayMode target)
    {
        var res = SetMuxModeDetailed(target);
        return (res.Success, res.Message, res.State ?? _state);
    }

    public MuxSwitchResponse SetMuxModeDetailed(MuxDisplayMode target)
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked)
                return new MuxSwitchResponse(false, MuxFailureKind.WriteRejected, "当前电脑暂未适配，显卡切换已停用", _state);

            var nextPrefs = _state.Preferences;
            if (!_state.Capabilities.IsAmdPlatform && _general.TryReadRawMuxMode(out byte rawMux))
                nextPrefs = CaptureObservedHybridMux(nextPrefs, rawMux, _state.Capabilities.CompatibilityFingerprint);

            byte preferredHybridCode =
                string.Equals(
                    nextPrefs.ObservedHybridMuxFingerprint,
                    _state.Capabilities.CompatibilityFingerprint,
                    StringComparison.OrdinalIgnoreCase)
                    ? nextPrefs.ObservedHybridMuxCode
                    : (byte)0;
            bool allowFallback = _state.Capabilities.CompatibilityTier == HardwareCompatibilityTier.Verified;

            var res = _general.SetMuxModeDetailed(
                target,
                _state.Capabilities.IsAmdPlatform,
                _state.Capabilities.IsElevatedBackend,
                preferredHybridCode,
                allowFallback);
            if (res.Success)
            {
                _state = _state with
                {
                    General = _state.General with
                    {
                        PendingMuxMode = target,
                        MuxStatus = HardwareItemStatus.Available,
                        MuxStatusReason = ""
                    },
                    Preferences = nextPrefs
                };
                SaveState(isExplicitUserWrite: true);
            }
            return new MuxSwitchResponse(res.Success, res.FailureKind, res.Message, _state);
        }
    }

    public void TriggerDisplayOff() => _general.TurnOffDisplayNow();

    public ConsoleFullState UpdateLighting(KeyboardLightingSettings updated)
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked) return _state;
            _rgb.Apply(updated, !_state.Telemetry.AcOnline);
            _state = _state with { Lighting = updated };
            SaveState(isExplicitUserWrite: true);
            return _state;
        }
    }

    public void SetKeyboardTempSleep(bool sleepOff)
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked) return;
            _rgb.SetTemporarySleepOff(sleepOff);
        }
    }

    public (bool Success, string Message, ConsoleFullState State) UpdateBattery(BatterySettings updated)
    {
        lock (_gate)
        {
            if (IsHardwareWriteBlocked)
                return (false, "当前电脑暂未适配，电池养护已停用", _state);

            bool ok = _battery.Apply(updated);
            if (!ok) return (false, "EC 硬件通道未就绪，电池上限未写入", _state);
            _state = _state with { Battery = updated };
            SaveState(isExplicitUserWrite: true);
            return (true, "电池养护策略已更新", _state);
        }
    }

    public ConsoleFullState UpdateDisplay(DisplaySettings updated)
    {
        lock (_gate)
        {
            _display.ApplyColorSettings(updated);
            _state = _state with { Display = updated with { FactoryCalibrationActive = false } };
            SaveState(isExplicitUserWrite: true);
            return _state;
        }
    }

    public (bool Success, ConsoleFullState State) ApplyIccProfile(string fileName)
    {
        lock (_gate)
        {
            bool ok = _display.ApplyFactoryIccProfile(fileName);
            _state = _state with
            {
                Display = _state.Display with
                {
                    ColorFeatureEnabled = !ok && _state.Display.ColorFeatureEnabled,
                    FactoryCalibrationActive = ok,
                    ActiveIccProfile = ok ? fileName : _state.Display.ActiveIccProfile
                }
            };
            SaveState(isExplicitUserWrite: true);
            return (ok, _state);
        }
    }

    public ConsoleFullState ResetDisplayColor()
    {
        lock (_gate)
        {
            _display.ResetToNeutral();
            var neutral = DisplayColorEngine.CreatePreset(DisplayPresetMode.Standard, _state.Display) with { ColorFeatureEnabled = true, FactoryCalibrationActive = false };
            _state = _state with { Display = neutral };
            SaveState(isExplicitUserWrite: true);
            return _state;
        }
    }

    public ConsoleFullState SetStartupMode(OperatingMode startupMode) => SetStartupMode(true, startupMode);

    public ConsoleFullState SetStartupMode(bool applyOnBoot, OperatingMode startupMode)
    {
        lock (_gate)
        {
            _state = _state with
            {
                Takeover = _state.Takeover with
                {
                    ApplyStartupModeOnBoot = applyOnBoot,
                    ConfiguredStartupMode = startupMode
                }
            };
            SaveState(isExplicitUserWrite: true);
            return _state;
        }
    }

    public ConsoleFullState UpdatePreferences(AppPreferences prefs)
    {
        lock (_gate)
        {
            ReconcileExternalDiskConsentLocked();

            // Single-authority guardrail (ADR-0013 / ADR-0014): ordinary preference updates NEVER alter
            // or revoke experimental compatibility consent, consent revision, or observed hybrid MUX code.
            var sanitizedPrefs = prefs with
            {
                ExperimentalCompatibilityFingerprint = _state.Preferences.ExperimentalCompatibilityFingerprint,
                ExperimentalConsentRevision = _state.Preferences.ExperimentalConsentRevision,
                ObservedHybridMuxCode = _state.Preferences.ObservedHybridMuxCode,
                ObservedHybridMuxFingerprint = _state.Preferences.ObservedHybridMuxFingerprint
            };

            _state = _state with { Preferences = sanitizedPrefs };
            SaveState(isExplicitUserWrite: true);
            return _state;
        }
    }

    public (bool Success, string Message, ConsoleFullState State) SetExperimentalCompatibility(bool enable)
    {
        bool shouldSync;
        ConsoleFullState snapshot;
        lock (_gate)
        {
            ReconcileExternalDiskConsentLocked();

            var currentTier = _state.Capabilities.CompatibilityTier;
            if (enable && currentTier == HardwareCompatibilityTier.Blocked)
                return (false, "当前电脑不支持开启试验性兼容模式", _state);

            if (enable && currentTier == HardwareCompatibilityTier.Verified)
                return (true, "当前电脑已通过官方机型验证", _state);

            var prevState = _state;
            bool wasBlocked = IsHardwareWriteBlocked;
            string nextFingerprint = enable ? _state.Capabilities.CompatibilityFingerprint : "";
            long nextRevision = _state.Preferences.ExperimentalConsentRevision + 1;
            var nextPrefs = _state.Preferences with
            {
                ExperimentalCompatibilityFingerprint = nextFingerprint,
                ExperimentalConsentRevision = nextRevision
            };
            var nextCaps = _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: nextFingerprint);

            _state = _state with
            {
                Capabilities = nextCaps,
                Preferences = nextPrefs
            };

            if (!SaveState(
                out string saveError,
                isExplicitUserWrite: true,
                allowClearExperimentalConsent: !enable))
            {
                _state = prevState;
                string errMsg = string.IsNullOrWhiteSpace(saveError)
                    ? "无法保存试验性兼容模式配置，请检查 %ProgramData%\\MechrevoConsole\\config 目录写入权限。"
                    : saveError;
                return (false, errMsg, _state);
            }

            HandleCompatibilityTransitionLocked(wasBlocked);
            shouldSync = enable && nextCaps.IsHardwareCompatible;
            snapshot = _state;
        }

        if (shouldSync)
            return (true, "已开启试验性兼容模式", SyncFromHardware());

        return (true, "已关闭试验性兼容模式并恢复锁定保护", snapshot);
    }

    private void ReconcileExternalDiskConsentLocked()
    {
        var (diskWriteUtc, diskLength) = TryGetStateFileMetadata();
        if (diskWriteUtc == DateTime.MinValue)
            return;
        if (diskWriteUtc == _lastStateFileWriteUtc && diskLength == _lastStateFileLength)
            return;

        _lastStateFileWriteUtc = diskWriteUtc;
        _lastStateFileLength = diskLength;

        // ADR-0014: Cross-process reconciliation MUST acquire the cross-process lock and read ONLY primary console-state.json.
        // Never fall back to .bak here, which can contain a pre-unlock empty fingerprint immediately after first unlock.
        var diskState = ConsoleStateStore.TryReadPrimarySnapshotLocked(_stateFilePath);
        if (diskState is null)
            return;

        string diskFp = diskState.Preferences.ExperimentalCompatibilityFingerprint ?? "";
        long diskRev = diskState.Preferences.ExperimentalConsentRevision;
        string memFp = _state.Preferences.ExperimentalCompatibilityFingerprint ?? "";
        long memRev = _state.Preferences.ExperimentalConsentRevision;

        bool fpChanged = !string.Equals(diskFp, memFp, StringComparison.OrdinalIgnoreCase);
        bool attemptingRevoke = !string.IsNullOrWhiteSpace(memFp) && string.IsNullOrWhiteSpace(diskFp);

        // An unlocked in-memory consent can ONLY be revoked externally when the primary file explicitly carries a strictly newer revision.
        if (attemptingRevoke && diskRev <= memRev)
        {
            fpChanged = false;
        }

        var nextPrefs = _state.Preferences;
        if (fpChanged)
        {
            nextPrefs = nextPrefs with
            {
                ExperimentalCompatibilityFingerprint = diskFp,
                ExperimentalConsentRevision = Math.Max(memRev, diskRev)
            };
        }
        else if (diskRev > memRev && !attemptingRevoke)
        {
            nextPrefs = nextPrefs with { ExperimentalConsentRevision = diskRev };
        }

        if (nextPrefs.ObservedHybridMuxCode == 0 &&
            GeneralDevicesEngine.IsKnownHybridMuxCode(diskState.Preferences.ObservedHybridMuxCode) &&
            !string.IsNullOrWhiteSpace(diskState.Preferences.ObservedHybridMuxFingerprint))
        {
            nextPrefs = nextPrefs with
            {
                ObservedHybridMuxCode = diskState.Preferences.ObservedHybridMuxCode,
                ObservedHybridMuxFingerprint = diskState.Preferences.ObservedHybridMuxFingerprint
            };
        }

        if (nextPrefs == _state.Preferences)
            return;

        bool wasBlocked = IsHardwareWriteBlocked;
        var nextCaps = fpChanged
            ? _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: nextPrefs.ExperimentalCompatibilityFingerprint)
            : _state.Capabilities;
        _state = _state with
        {
            Capabilities = nextCaps,
            Preferences = nextPrefs
        };
        if (fpChanged)
            HandleCompatibilityTransitionLocked(wasBlocked);
    }

    private (DateTime WriteUtc, long Length) TryGetStateFileMetadata()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_stateFilePath) || !File.Exists(_stateFilePath))
                return (DateTime.MinValue, -1);
            var fi = new FileInfo(_stateFilePath);
            return (fi.LastWriteTimeUtc, fi.Length);
        }
        catch
        {
            return (DateTime.MinValue, -1);
        }
    }

    private static AppPreferences CaptureObservedHybridMux(
        AppPreferences prefs,
        byte rawMuxMode,
        string hardwareFingerprint)
    {
        if (!GeneralDevicesEngine.IsKnownHybridMuxCode(rawMuxMode) ||
            string.IsNullOrWhiteSpace(hardwareFingerprint))
            return prefs;

        if (prefs.ObservedHybridMuxCode == rawMuxMode &&
            string.Equals(prefs.ObservedHybridMuxFingerprint, hardwareFingerprint, StringComparison.OrdinalIgnoreCase))
            return prefs;

        return prefs with
        {
            ObservedHybridMuxCode = rawMuxMode,
            ObservedHybridMuxFingerprint = hardwareFingerprint
        };
    }

    private void HandleCompatibilityTransitionLocked(bool wasBlocked)
    {
        bool nowBlocked = IsHardwareWriteBlocked;
        if (wasBlocked && !nowBlocked)
        {
            RunBootGuardrails();
            if (_wmiScanWatcher is null)
                TryStartWmiScanCodeWatcher();
        }
        else if (!wasBlocked && nowBlocked)
        {
            var watcher = Interlocked.Exchange(ref _wmiScanWatcher, null);
            if (watcher is not null)
            {
                _ = Task.Run(() =>
                {
                    try { watcher.Stop(); } catch { }
                    try { watcher.Dispose(); } catch { }
                });
            }
        }
    }

    public ConsoleFullState UpdateAppBindings(AppBindingConfig config)
    {
        lock (_gate)
        {
            _state = _state with { AppBinding = config };
            SaveState(isExplicitUserWrite: true, allowEmptyAppBindingsOverwrite: true);
            return _state;
        }
    }

    private void RaiseModeOsd(OperatingMode mode)
    {
        var (title, sub, hex) = mode switch
        {
            OperatingMode.Office   => ("办公静音", "低噪节能 · 适合办公与长续航", "#38BDF8"),
            OperatingMode.Turbo    => ("狂暴性能", "双核满血释放 · 高刷游戏首选", "#14B8A6"),
            OperatingMode.Custom   => ("自定义模式", "应用自定义功耗与风扇曲线", "#14B8A6"),
            _                      => ("智能均衡", "性能与温控自动平衡", "#14B8A6")
        };
        OsdEventRaised?.Invoke(new HardwareOsdEvent { ScanCode = 176, Title = title, Subtitle = sub, IconGlyph = "\uE945", AccentHex = hex });
    }

    private static string ModeDisplayName(OperatingMode m) => m switch
    {
        OperatingMode.Office => "办公静音", OperatingMode.Turbo => "狂暴性能", OperatingMode.Custom => "自定义模式", _ => "智能均衡"
    };

    private static TakeoverStatus ProbeTakeoverStatus(bool applyOnBoot, OperatingMode startupMode)
    {
        bool origInst = false, origRun = false, newInst = false, newRun = false;
        foreach (var oemSvc in OemEnvironmentDiscovery.KnownOemServiceNames)
        {
            try
            {
                using var sc = new ServiceController(oemSvc);
                var status = sc.Status;
                origInst = true;
                if (status == ServiceControllerStatus.Running || status == ServiceControllerStatus.StartPending)
                    origRun = true;
            }
            catch { }
        }
        try
        {
            using var sc = new ServiceController("MechrevoConsoleService");
            newInst = true;
            newRun = sc.Status == ServiceControllerStatus.Running;
        }
        catch { }

        return new TakeoverStatus
        {
            OriginalGcuBridgeInstalled = origInst,
            OriginalGcuBridgeRunning = origRun,
            NewServiceInstalled = newInst,
            NewServiceRunning = newRun,
            LegacyStartupBalancedTaskExists = !string.IsNullOrEmpty(ConsolePaths.GetLegacyStartupBalancedScriptPath())
                && File.Exists(ConsolePaths.GetLegacyStartupBalancedScriptPath()),
            ApplyStartupModeOnBoot = applyOnBoot,
            ConfiguredStartupMode = startupMode
        };
    }

    private void TryStartWmiScanCodeWatcher()
    {
        try
        {
            var query = new WqlEventQuery("SELECT * FROM AcpiTest_EventULong");
            _wmiScanWatcher = new ManagementEventWatcher(new ManagementScope(@"\\.\Root\WMI"), query);
            _wmiScanWatcher.EventArrived += (_, e) =>
            {
                try
                {
                    int code = Convert.ToInt32(e.NewEvent.Properties["ULong"].Value);
                    HandleScanCode(code);
                }
                catch { }
            };
            _wmiScanWatcher.Start();
        }
        catch { }
    }

    /// <summary>
    /// Handles asynchronous WMI hardware scan codes safely with zero write-back feedback loops!
    /// Public internal entry point also enables unit testing of scan-code anti-loop guarantees.
    /// </summary>
    public void HandleScanCode(int code)
    {
        switch (code)
        {
            case 64:
            case 65:
                lock (_gate)
                {
                    _state = _state with { General = _state.General with { WinKeyLocked = code == 64 } };
                    SaveState();
                }
                OsdEventRaised?.Invoke(new HardwareOsdEvent
                {
                    ScanCode = code,
                    Title = code == 64 ? "Win 键已锁定" : "Win 键已解锁",
                    Subtitle = code == 64 ? "防止游戏误触弹出开始菜单" : "系统键恢复正常",
                    IconGlyph = code == 64 ? "\uE72E" : "\uE785"
                });
                break;

            case 4:
            case 5:
                lock (_gate)
                {
                    _state = _state with { General = _state.General with { TouchpadEnabled = code == 4 } };
                    SaveState();
                }
                OsdEventRaised?.Invoke(new HardwareOsdEvent
                {
                    ScanCode = code,
                    Title = code == 4 ? "触控板已启用" : "触控板已停用",
                    Subtitle = "快捷键状态已同步",
                    IconGlyph = "\uEFA5"
                });
                break;

            case 59 or 60 or 61 or 62 or 63:
                int lv = code - 59;
                lock (_gate)
                {
                    bool onBat = !_state.Telemetry.AcOnline;
                    _state = _state with
                    {
                        Lighting = _state.Lighting with
                        {
                            PowerOn = lv > 0,
                            AcBrightnessLevel = onBat ? _state.Lighting.AcBrightnessLevel : lv,
                            DcBrightnessLevel = onBat ? lv : _state.Lighting.DcBrightnessLevel
                        }
                    };
                    SaveState();
                }
                OsdEventRaised?.Invoke(new HardwareOsdEvent { ScanCode = code, Title = $"键盘背光 · {lv * 25}%", Subtitle = $"亮度 {lv} 级", IconGlyph = "\uE765" });
                break;

            case 167:
                // CRITICAL ANTI-LOOP FIX:
                // EC emits scan code 167 AFTER EC 1873 bit 6 changes (both from our own write and from Fn key).
                // NEVER write back to EC 1873 here! Suppress self-initiated echo within 1500ms,
                // otherwise READ actual EC state and only sync UI + notify once.
                if ((DateTime.UtcNow - _lastSelfFanBoostWriteUtc).TotalMilliseconds < 1500)
                    return;

                bool actualBoost;
                lock (_gate)
                {
                    actualBoost = _perf.TryReadCurrentModeAndBoost(out _, out bool hwBoost)
                        ? hwBoost
                        : !_state.Performance.FanBoostEnabled;
                    if (_state.Performance.FanBoostEnabled == actualBoost)
                        return;
                    _state = _state with { Performance = _state.Performance with { FanBoostEnabled = actualBoost } };
                    SaveState();
                }
                OsdEventRaised?.Invoke(new HardwareOsdEvent
                {
                    ScanCode = 167,
                    Title = actualBoost ? "一键强冷已开启" : "一键强冷已关闭",
                    Subtitle = actualBoost ? "双风扇全速散热降温" : "已恢复智能温控调速",
                    IconGlyph = "\uE9CA",
                    AccentHex = "#14B8A6"
                });
                break;

            case 172:
                // EC auto-exited FanBoost — sync state without writing back to EC
                lock (_gate)
                {
                    if (!_state.Performance.FanBoostEnabled) return;
                    _state = _state with { Performance = _state.Performance with { FanBoostEnabled = false } };
                    SaveState();
                }
                OsdEventRaised?.Invoke(new HardwareOsdEvent
                {
                    ScanCode = 172,
                    Title = "一键强冷已结束",
                    Subtitle = "风扇已自动恢复智能温控",
                    IconGlyph = "\uE9CA",
                    AccentHex = "#14B8A6"
                });
                break;

            case 176:
                if ((DateTime.UtcNow - _lastSelfModeWriteUtc).TotalMilliseconds < 1500)
                    return;
                OperatingMode next;
                lock (_gate)
                {
                    next = _state.Performance.Mode switch
                    {
                        OperatingMode.Office => OperatingMode.Balanced,
                        OperatingMode.Balanced => OperatingMode.Turbo,
                        _ => OperatingMode.Office
                    };
                }
                SetOperatingMode(next, raiseOsd: true);
                break;

            case 195: // Lid Closed
            case 196: // Lid Opened
                lock (_gate)
                {
                    if (_state.Preferences.SleepAutoOffBacklightEnabled)
                        _rgb.SetTemporarySleepOff(code == 195);
                }
                break;
        }
    }

    private bool SaveState(
        out string errorDetail,
        bool isExplicitUserWrite = false,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false)
    {
        errorDetail = "";
        if (_suppressAutoSaveDueToCorruptLoad && !isExplicitUserWrite)
            return false;

        if (isExplicitUserWrite)
            _suppressAutoSaveDueToCorruptLoad = false;

        bool ok = ConsoleStateStore.TrySaveAtomic(
            _stateFilePath,
            _state,
            out errorDetail,
            allowEmptyAppBindingsOverwrite: allowEmptyAppBindingsOverwrite,
            allowClearExperimentalConsent: allowClearExperimentalConsent);
        if (ok)
            (_lastStateFileWriteUtc, _lastStateFileLength) = TryGetStateFileMetadata();
        return ok;
    }

    private bool SaveState(
        bool isExplicitUserWrite = false,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false) =>
        SaveState(out _, isExplicitUserWrite, allowEmptyAppBindingsOverwrite, allowClearExperimentalConsent);

    public void Dispose()
    {
        var watcher = Interlocked.Exchange(ref _wmiScanWatcher, null);
        if (watcher is not null)
        {
            // ManagementEventWatcher.Stop() deadlocks if invoked synchronously from a WinUI 3 STA UI thread!
            _ = Task.Run(() =>
            {
                try { watcher.Stop(); } catch { }
                try { watcher.Dispose(); } catch { }
            });
        }
        _rgb.Dispose();
        _telemetry.Dispose();
    }
}

public readonly record struct IpcCallResult(bool PipeConnected, IpcResponse? Response);

public sealed class ConsoleIpcClient
{
    public async Task<IpcResponse?> SendAsync(string command, object? payload = null, int timeoutMs = 1500, CancellationToken ct = default)
    {
        int connectMs = Math.Min(timeoutMs, 600);
        int totalMs = Math.Max(timeoutMs, 1500);
        var res = await SendDetailedAsync(command, payload, connectMs, totalMs, ct);
        return res.Response;
    }

    public async Task<IpcCallResult> SendDetailedAsync(
        string command,
        object? payload = null,
        int connectTimeoutMs = 450,
        int totalTimeoutMs = 6000,
        CancellationToken ct = default)
    {
        bool connected = false;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(Math.Max(totalTimeoutMs, connectTimeoutMs + 500));

            using var pipe = new NamedPipeClientStream(".", IpcConstants.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(connectTimeoutMs, linkedCts.Token).ConfigureAwait(false);
            connected = true;

            var req = new IpcRequest
            {
                Command = command,
                PayloadJson = payload is null ? null : JsonSerializer.Serialize(payload)
            };
            using var writer = new StreamWriter(pipe, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(req).AsMemory(), linkedCts.Token).ConfigureAwait(false);
            string? respLine = await reader.ReadLineAsync(linkedCts.Token).ConfigureAwait(false);
            var parsed = string.IsNullOrWhiteSpace(respLine) ? null : JsonSerializer.Deserialize<IpcResponse>(respLine);
            return new IpcCallResult(true, parsed);
        }
        catch
        {
            return new IpcCallResult(connected, null);
        }
    }
}
