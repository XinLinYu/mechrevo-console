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
using Microsoft.Win32;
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
        bool isAmd = DetectAmdPlatform(_cachedCpuName);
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

    private static bool DetectAmdPlatform(string wmiCpuName)
    {
        if (wmiCpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            wmiCpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (wmiCpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var itemKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OEM\GamingCenter2\ItemSupport", writable: false);
            if (itemKey?.GetValue("IsAMDPlatform") is int oemAmd)
                return oemAmd != 0;
        }
        catch { }

        try
        {
            using var cpuKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", writable: false);
            string regCpu = cpuKey?.GetValue("ProcessorNameString")?.ToString() ?? "";
            if (regCpu.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                regCpu.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch { }

        return false;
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
    private readonly Func<LivePowerSourceState> _livePowerSourceProvider;
    private readonly Func<(int DefaultTgpWatts, int MaxTgpWatts)> _gpuPowerBoundsProvider;
    private readonly object _gate = new();

    private ConsoleFullState _state;
    private DateTime? _lastBsodRestoredUtc;
    private ManagementEventWatcher? _wmiScanWatcher;
    private bool _suppressAutoSaveDueToCorruptLoad;
    private bool _hasStateFileFingerprint;
    private bool _stateFileExisted;
    private ulong _lastStateFileHash;
    private long _lastStateFileLength = -1;
    private bool _hasConsentFileFingerprint;
    private bool _consentFileExisted;
    private ulong _lastConsentFileHash;
    private long _lastConsentFileLength = -1;
    private TaskbarBluetoothSettings _lastObservedDiskTaskbarBluetooth = new();
    private volatile TakeoverStatus? _cachedTakeover;
    private long _lastTakeoverProbeTickMs;

    // Anti-feedback-loop timestamps: EC emits WMI scan codes (167 / 176) right after our own writes!
    private DateTime _lastSelfFanBoostWriteUtc = DateTime.MinValue;
    private DateTime _lastSelfModeWriteUtc = DateTime.MinValue;
    private volatile bool _handoffWriteLocked;
    private volatile bool _handoffUncertainReadOnly;
    private bool _experimentalConsentUnverified;

    public event Action<HardwareOsdEvent>? OsdEventRaised;

    public bool IsHandoffWriteLocked => _handoffWriteLocked || _handoffUncertainReadOnly;
    public bool IsHandoffUncertainReadOnly => _handoffUncertainReadOnly;

    private SmartApcTableData? ReadLiveSmartApcTable() =>
        _ec.TryReadSmartApcTable(out var table) && table.IsValid ? table : null;

    private bool IsHardwareWriteBlocked =>
        _handoffWriteLocked ||
        _handoffUncertainReadOnly ||
        (_enforceCompatibilityGate &&
         _state.Capabilities.IsCompatibilityEvaluated &&
         !_state.Capabilities.IsHardwareCompatible);

    private bool RequiresCrossProcessHardwareSerializationLocked =>
        _enforceCompatibilityGate &&
        _state.Capabilities.CompatibilityTier != HardwareCompatibilityTier.Verified;

    private bool TryBeginHardwareWriteLocked(
        string domainLabel,
        out CrossProcessLockResult crossLock,
        out string blockMessage,
        int lockTimeoutMs = 3000)
    {
        crossLock = default;
        blockMessage = "";

        if (RequiresCrossProcessHardwareSerializationLocked)
        {
            crossLock = ConsoleStateStore.TryAcquireCrossProcessLock(_stateFilePath, lockTimeoutMs);
            if (!crossLock.Acquired)
            {
                blockMessage = string.IsNullOrWhiteSpace(crossLock.ErrorDetail)
                    ? $"配置或授权正被其他进程占用，{domainLabel}已暂停，请稍后重试"
                    : crossLock.ErrorDetail;
                return false;
            }

            ReconcileExternalDiskStateWithLock(
                crossLock.Handle!,
                forceRead: true,
                requirePrimaryReadableForExperimental: true);

            if (IsHardwareWriteBlocked)
            {
                crossLock.Dispose();
                crossLock = default;
                blockMessage = HardwareWriteBlockedMessage(domainLabel);
                return false;
            }

            return true;
        }

        ReconcileExternalDiskStateLocked(forceRead: true);
        if (IsHardwareWriteBlocked)
        {
            blockMessage = HardwareWriteBlockedMessage(domainLabel);
            return false;
        }

        return true;
    }

    private bool ExecuteRgbBackgroundWrite(Action writeAction)
    {
        lock (_gate)
        {
            if (!TryBeginHardwareWriteLocked("键盘灯效循环", out var crossLock, out _, lockTimeoutMs: 250))
                return false;
            using (crossLock)
            {
                writeAction();
                return true;
            }
        }
    }

    private string HardwareWriteBlockedMessage(string domainLabel)
    {
        if (_handoffUncertainReadOnly)
            return $"上次原厂交接回滚未完全确认，已保持只读保护防止双写 EC（{domainLabel}已暂停）";
        if (_handoffWriteLocked)
            return $"正在执行原厂运行权交接，已锁定本软件硬件写入（{domainLabel}已暂停）";
        if (_experimentalConsentUnverified)
            return $"无法确认试验性兼容授权（配置文件暂时不可读或已被撤回），{domainLabel}已暂停";
        if (_state.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate &&
            _state.Preferences.ExperimentalConsentRevision > 0)
            return $"试验性兼容授权已撤回，{domainLabel}已停用";
        return $"当前电脑暂未适配，{domainLabel}已停用";
    }

    public HardwareOrchestrator(
        IEcTransport? ec = null,
        IUefiTransport? uefi = null,
        string? stateFilePath = null,
        bool? enforceCompatibilityGate = null,
        SmbiosIdentity? smbiosOverride = null,
        Func<LivePowerSourceState>? livePowerSourceProvider = null,
        Func<bool, int, int, bool>? whisperModeDriverOverride = null,
        Func<bool, int, int, WhisperModeDriverResult>? whisperModeResultOverride = null,
        Func<(int DefaultTgpWatts, int MaxTgpWatts)>? gpuPowerBoundsProvider = null)
    {
        _enforceCompatibilityGate = enforceCompatibilityGate ?? (ec is null);
        _livePowerSourceProvider = livePowerSourceProvider ?? BatteryEngine.ReadLivePowerSource;
        _ec = ec ?? new NativeAcpiEcTransport();
        _uefi = uefi ?? new NativeUefiTransport();
        _rgb = new SingleZoneRgbEngine(_ec, ExecuteRgbBackgroundWrite);
        _battery = new BatteryEngine(_ec);
        _display = new DisplayColorEngine();
        _general = new GeneralDevicesEngine(_ec, _uefi);
        _telemetry = new TelemetryEngine(_ec, _battery, smbiosOverride);
        _gpuPowerBoundsProvider = gpuPowerBoundsProvider ?? _telemetry.GetGpuPowerBounds;
        _perf = whisperModeResultOverride is not null
            ? new PerformanceEngine(_ec, _uefi, whisperModeResultOverride, _gpuPowerBoundsProvider)
            : new PerformanceEngine(_ec, _uefi, whisperModeDriverOverride, _gpuPowerBoundsProvider);

        _stateFilePath = stateFilePath ?? ConsolePaths.StateFilePath;
        _state = LoadOrCreateInitialState();
        _lastObservedDiskTaskbarBluetooth = (_state.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
        CaptureStateFileFingerprintLocked();
        if (!IsHardwareWriteBlocked)
        {
            RunBootGuardrails();
            TryStartWmiScanCodeWatcher();
        }
    }

    private ConsoleFullState LoadOrCreateInitialState()
    {
        var (loadRes, consentRes) = ConsoleStateStore.LoadWithExperimentalConsent(_stateFilePath);
        ConsoleFullState? loaded = loadRes.State;
        if (loadRes.Outcome is ConsoleStateLoadOutcome.CorruptPreserved or ConsoleStateLoadOutcome.LockUnavailable)
        {
            _suppressAutoSaveDueToCorruptLoad = true;
        }

        string acceptedExpFp = "";
        long effectiveConsentRev = loaded?.Preferences.ExperimentalConsentRevision ?? 0;
        if (consentRes.Status == ExperimentalConsentReadStatus.Valid && consentRes.Record is { } authRec)
        {
            acceptedExpFp = authRec.Enabled ? (authRec.HardwareFingerprint ?? "") : "";
            effectiveConsentRev = authRec.Revision;
            _experimentalConsentUnverified = false;
        }
        if (consentRes.Status is ExperimentalConsentReadStatus.LockedOrUnreadable
            or ExperimentalConsentReadStatus.LockUnavailable
            or ExperimentalConsentReadStatus.Corrupt)
        {
            _experimentalConsentUnverified = true;
        }

        var prefs = (loaded?.Preferences ?? new AppPreferences()) with
        {
            ExperimentalCompatibilityFingerprint = acceptedExpFp,
            ExperimentalConsentRevision = effectiveConsentRev
        };
        var caps = _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: acceptedExpFp);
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
        var gpuBounds = _gpuPowerBoundsProvider();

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

        bool allowEcRead = !_enforceCompatibilityGate || caps.IsHardwareCompatible || caps.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate;
        var perf = ReadLivePerformanceState(loaded?.Performance, allowEcRead, caps, gpuBounds);

        bool hasBright = _general.TryGetScreenBrightness(out int hwBright, out var brightStatus);
        var (hwCam, camStatus) = _general.ReadWebcamState();
        var muxRead = _general.ReadMuxState(
            caps.IsAmdPlatform,
            caps.IsElevatedBackend,
            topology,
            isMuxWriteChannelVerified: caps.IsHardwareCompatible,
            verifyPayload: true,
            ecProjectId: caps.ProjectId);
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
        var smartApc = allowEcRead ? ReadLiveSmartApcTable() : null;
        var basePerf = fallback ?? PerformanceEngine.CreatePreset(OperatingMode.Balanced);
        basePerf = basePerf with { AppBindings = new List<AppProfileBindingRule>() };

        var (resolvedBase, resolvedMax, resolvedCtgp, resolvedDb) = PerformanceEngine.ComputeGpuPowerProfile(basePerf.Mode, gpuBounds, smartApc);
        bool hasProbedGpuBounds = resolvedBase is >= 35 and <= 200 && resolvedMax >= resolvedBase;
        int gpuBase = hasProbedGpuBounds ? resolvedBase : 0;
        int gpuMax = hasProbedGpuBounds ? resolvedMax : 0;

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
                GpuConfigurableTgpWatts = hasProbedGpuBounds ? resolvedCtgp : 0,
                GpuDynamicBoostWatts = hasProbedGpuBounds ? resolvedDb : 0,
                FanCurve = curveFallback
            };
        }

        var meta = _perf.ReadFactoryPowerMetadata();
        var modePreset = _perf.CreatePresetForHardware(hwMode, gpuBounds, smartApc);

        int pl1 = modePreset.CpuPl1Watts;
        int pl2 = modePreset.CpuPl2Watts;
        int pl4 = modePreset.CpuPl4Watts;
        bool hasActivePl = _perf.TryReadActivePowerLimits(out int activePl1, out int activePl2, out int activePl4);
        if (hasActivePl)
        {
            (pl1, pl2, pl4) = (activePl1, activePl2, activePl4);
        }
        if (!hasActivePl &&
            hwMode == OperatingMode.Custom &&
            fallback is not null &&
            fallback.Mode == OperatingMode.Custom)
        {
            (pl1, pl2, pl4) = SafetyGuardrails.SanitizePowerLimits(
                fallback.CpuPl1Watts,
                fallback.CpuPl2Watts,
                fallback.CpuPl4Watts,
                meta.MaxPl1,
                meta.MaxPl2,
                meta.TurboPl4);
        }

        int tcc = _perf.TryReadCpuTccOffset(out int hwTcc, caps.IsAmdPlatform) ? hwTcc : modePreset.CpuTccOffsetC;
        int ctgp = modePreset.GpuConfigurableTgpWatts;
        int db = modePreset.GpuDynamicBoostWatts;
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

    public static HardwareItemStatus ComputeAggregateEcFlagsStatus(
        HardwareItemStatus winKeyStatus,
        HardwareItemStatus usbSleepChargeStatus,
        HardwareItemStatus fnKeyStatus,
        HardwareItemStatus acRecoveryStatus,
        HardwareItemStatus touchpadStatus) =>
        winKeyStatus == HardwareItemStatus.Available &&
        usbSleepChargeStatus == HardwareItemStatus.Available &&
        fnKeyStatus == HardwareItemStatus.Available &&
        acRecoveryStatus == HardwareItemStatus.Available &&
        touchpadStatus == HardwareItemStatus.Available
            ? HardwareItemStatus.Available
            : HardwareItemStatus.UnavailableRetryable;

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
        if (allowEcRead)
        {
            var flags = _general.ReadEcFlagsDetailed();
            var winStatus = flags.WinKeyLocked.HasValue ? HardwareItemStatus.Available : HardwareItemStatus.UnavailableRetryable;
            var usbStatus = flags.UsbSleepChargeEnabled.HasValue ? HardwareItemStatus.Available : HardwareItemStatus.UnavailableRetryable;
            var fnStatus = flags.FnKeyLocked.HasValue ? HardwareItemStatus.Available : HardwareItemStatus.UnavailableRetryable;
            var acStatus = flags.AcRecoveryEnabled.HasValue ? HardwareItemStatus.Available : HardwareItemStatus.UnavailableRetryable;
            var tpStatus = flags.TouchpadEnabled.HasValue ? HardwareItemStatus.Available : HardwareItemStatus.UnavailableRetryable;
            var aggregateStatus = ComputeAggregateEcFlagsStatus(winStatus, usbStatus, fnStatus, acStatus, tpStatus);

            general = general with
            {
                WinKeyLocked = flags.WinKeyLocked ?? general.WinKeyLocked,
                UsbSleepChargeEnabled = flags.UsbSleepChargeEnabled ?? general.UsbSleepChargeEnabled,
                FnKeyLocked = flags.FnKeyLocked ?? general.FnKeyLocked,
                AcRecoveryEnabled = flags.AcRecoveryEnabled ?? general.AcRecoveryEnabled,
                TouchpadEnabled = flags.TouchpadEnabled ?? general.TouchpadEnabled,
                WinKeyStatus = winStatus,
                UsbSleepChargeStatus = usbStatus,
                FnKeyStatus = fnStatus,
                AcRecoveryStatus = acStatus,
                TouchpadStatus = tpStatus,
                EcFlagsStatus = aggregateStatus
            };
        }

        MuxDisplayMode? nextPendingMux = muxRead.SwitchCapability == MuxSwitchCapability.Available
            ? (muxRead.PendingRebootMode.HasValue && muxRead.PendingRebootMode.Value != muxRead.Mode
                ? muxRead.PendingRebootMode
                : null)
            : null;

        return general with
        {
            ScreenBrightnessPercent = hasBright ? hwBright : general.ScreenBrightnessPercent,
            BrightnessStatus = brightStatus,
            CurrentMuxMode = muxRead.Mode,
            PendingMuxMode = nextPendingMux,
            MuxStatus = muxRead.Status,
            MuxSwitchCapability = muxRead.SwitchCapability,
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
            ReconcileExternalDiskStateLocked(forceRead: true);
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
        var muxRead = _general.ReadMuxState(
            caps.IsAmdPlatform,
            caps.IsElevatedBackend,
            topology,
            isMuxWriteChannelVerified: caps.IsHardwareCompatible,
            verifyPayload: true,
            ecProjectId: caps.ProjectId);
        var (hwCam, camStatus) = _general.ReadWebcamState();
        var gpuBounds = _gpuPowerBoundsProvider();
        var iccList = _display.DiscoverIccProfiles(caps.PanelHardwareId);
        var liveColor = _display.QueryLiveColorState(iccList);
        var takeover = GetTakeoverStatusFast(applyOnBoot, startupMode, forceRefresh: true);

        lock (_gate)
        {
            ReconcileExternalDiskStateLocked(forceRead: true);
            if (!string.Equals(expFp, _state.Preferences.ExperimentalCompatibilityFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                caps = _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: _state.Preferences.ExperimentalCompatibilityFingerprint) with
                {
                    ActiveDisplayTopology = topology.Summary,
                    DGpuName = string.IsNullOrEmpty(caps.DGpuName) ? topology.DGpuName : caps.DGpuName,
                    IGpuName = string.IsNullOrEmpty(caps.IGpuName) ? topology.IGpuName : caps.IGpuName
                };
            }

            bool allowEcRead = !_enforceCompatibilityGate || caps.IsHardwareCompatible || caps.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate;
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

    private void RunBootGuardrails(CrossProcessLockHandle? existingLock = null)
    {
        if (IsHardwareWriteBlocked || !_state.Preferences.AutoRestoreOnCrashEnabled) return;

        var (bsod, lastUtc) = SafetyGuardrails.CheckAbnormalShutdownEvent(_lastBsodRestoredUtc);
        bool biosRecovery = _uefi.TryReadStruct(out var nvram, out int sz) && nvram.OverClockRecoveryFlag == 1;
        if (!bsod && !biosRecovery) return;

        CrossProcessLockResult acquiredLock = default;
        CrossProcessLockHandle? activeLock = existingLock;
        if (activeLock is null && RequiresCrossProcessHardwareSerializationLocked)
        {
            acquiredLock = ConsoleStateStore.TryAcquireCrossProcessLock(_stateFilePath);
            if (!acquiredLock.Acquired) return;
            activeLock = acquiredLock.Handle;
        }

        using (acquiredLock)
        {
            // D02: Holding a config file lock does NOT equal holding hardware write authorization.
            // Always verify the independent authoritative consent record (and primary readability)
            // live under the cross-process lock before executing any boot-recovery hardware write.
            if (RequiresCrossProcessHardwareSerializationLocked &&
                (activeLock is not { IsHeld: true } ||
                 !VerifyAuthoritativeExperimentalConsentWithLock(activeLock, requirePrimaryReadable: true)))
            {
                return;
            }
            if (IsHardwareWriteBlocked) return;

            _lastBsodRestoredUtc = DateTime.UtcNow;
            var safePerf = _perf.CreatePresetForHardware(OperatingMode.Balanced, _gpuPowerBoundsProvider(), ReadLiveSmartApcTable());
            bool bootNotAcConfirmed = _livePowerSourceProvider() != LivePowerSourceState.AcOnline;
            _lastSelfModeWriteUtc = DateTime.UtcNow;
            var (_, _, effectiveBootWm, bootWmOk) = _perf.ApplyModeAndSettingsDetailed(
                safePerf,
                bootNotAcConfirmed,
                _state.Capabilities.SupportsCpuVoltageOffset,
                physicallyOnBattery: bootNotAcConfirmed,
                isAmdPlatform: _state.Capabilities.IsAmdPlatform,
                previousWhisperEnabled: _state.Performance.WhisperModeEnabled);
            safePerf = safePerf with
            {
                WhisperModeEnabled = effectiveBootWm,
                WhisperTargetFps = !bootWmOk && effectiveBootWm ? _state.Performance.WhisperTargetFps : safePerf.WhisperTargetFps
            };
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
            SaveStateWithOptionalLock(activeLock, out _);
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
            if (!_ec.IsAvailable) return;
            if (!TryBeginHardwareWriteLocked("软件接管标志", out var crossLock, out _)) return;
            using (crossLock)
            {
                _perf.EnsureApExistEnabled();
            }
        }
    }

    public void ClearApExistForShutdown()
    {
        lock (_gate)
        {
            if (!_ec.IsAvailable) return;
            if (RequiresCrossProcessHardwareSerializationLocked)
            {
                using var crossLock = ConsoleStateStore.TryAcquireCrossProcessLock(_stateFilePath);
                if (!crossLock.Acquired) return;
                ReconcileExternalDiskStateWithLock(crossLock.Handle!, forceRead: true, requirePrimaryReadableForExperimental: true);
                if (_state.Capabilities.IsCompatibilityEvaluated && !_state.Capabilities.IsHardwareCompatible)
                    return;
                _perf.ClearApExistOnShutdown();
                return;
            }
            if (_enforceCompatibilityGate &&
                _state.Capabilities.IsCompatibilityEvaluated &&
                !_state.Capabilities.IsHardwareCompatible)
            {
                return;
            }
            _perf.ClearApExistOnShutdown();
        }
    }

    /// <summary>
    /// Locks ALL local EC/UEFI writes (including resume ApExist assertion and WMI scan code handlers)
    /// BEFORE handing control to OEM services, then clears ApExist once.
    /// </summary>
    public void BeginOemExitHandoffLock()
    {
        lock (_gate)
        {
            _handoffWriteLocked = true;
            if (_ec.IsAvailable)
            {
                if (RequiresCrossProcessHardwareSerializationLocked)
                {
                    using var crossLock = ConsoleStateStore.TryAcquireCrossProcessLock(_stateFilePath);
                    if (crossLock.Acquired)
                    {
                        ReconcileExternalDiskStateWithLock(crossLock.Handle!, forceRead: true, requirePrimaryReadableForExperimental: true);
                        if (!_state.Capabilities.IsCompatibilityEvaluated || _state.Capabilities.IsHardwareCompatible)
                        {
                            _perf.ClearApExistOnShutdown();
                        }
                    }
                }
                if (!RequiresCrossProcessHardwareSerializationLocked)
                {
                    bool compatBlocked =
                        _enforceCompatibilityGate &&
                        _state.Capabilities.IsCompatibilityEvaluated &&
                        !_state.Capabilities.IsHardwareCompatible;
                    if (!compatBlocked)
                    {
                        _perf.ClearApExistOnShutdown();
                    }
                }
            }
            RuntimeDiagnosticLog.Write("HANDOFF", "BeginOemExitHandoffLock: EC writes locked & ApExist cleared before OEM start");
        }
    }

    /// <summary>
    /// Resolves write-lock state after a failed OEM exit handoff:
    /// restores write ownership + ApExist ONLY when rollback verified every OEM component stopped cleanly;
    /// otherwise keeps permanent read-only lock to prevent dual EC writers.
    /// </summary>
    public void CompleteOemExitHandoffRollback(bool rollbackVerifiedClean)
    {
        lock (_gate)
        {
            if (rollbackVerifiedClean)
            {
                _handoffUncertainReadOnly = false;
                _handoffWriteLocked = false;
                if (_ec.IsAvailable && TryBeginHardwareWriteLocked("软件接管恢复", out var crossLock, out _))
                {
                    using (crossLock)
                    {
                        _perf.EnsureApExistEnabled();
                    }
                }
                RuntimeDiagnosticLog.Write("HANDOFF", "CompleteOemExitHandoffRollback: rollback clean -> EC writes & ApExist restored");
                return;
            }

            _handoffUncertainReadOnly = true;
            _handoffWriteLocked = true;
            RuntimeDiagnosticLog.Write("HANDOFF", "CompleteOemExitHandoffRollback: rollback uncertain -> staying read-only (ApExist NOT restored)");
        }
    }

    /// <summary>
    /// Clears uncertain read-only lock only after an explicit AcquireRuntimeTakeover succeeds cleanly.
    /// </summary>
    public void ReleaseHandoffLockAfterVerifiedTakeover()
    {
        lock (_gate)
        {
            _handoffUncertainReadOnly = false;
            _handoffWriteLocked = false;
            if (_ec.IsAvailable && TryBeginHardwareWriteLocked("软件接管激活", out var crossLock, out _))
            {
                using (crossLock)
                {
                    _perf.EnsureApExistEnabled();
                }
            }
            RuntimeDiagnosticLog.Write("HANDOFF", "ReleaseHandoffLockAfterVerifiedTakeover: EC writes & ApExist re-enabled");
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
            ReconcileExternalDiskStateLocked();

            // Keep FanBoost / Mode synced with real EC if changed externally (unless hardware state is currently unconfirmed)
            var perf = _state.Performance;
            if (perf.ReadStatus != HardwareItemStatus.UnavailableRetryable &&
                _perf.TryReadCurrentModeAndBoost(out var hwMode, out bool hwBoost))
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
        OperatingMode? osdMode = null;
        (bool Success, string Message, ConsoleFullState State) result;
        lock (_gate)
        {
            if (!TryBeginHardwareWriteLocked("性能模式控制", out var crossLock, out string blockMsg))
                return (false, blockMsg, _state);

            using (crossLock)
            {
                var prev = _state.Performance;
                var livePower = _livePowerSourceProvider();
                bool physicallyOnBattery = livePower == LivePowerSourceState.OnBattery;
                bool notAcConfirmed = livePower != LivePowerSourceState.AcOnline;
                bool guardEnabled = _state.Preferences.BatteryAutoSaveEnabled;
                var (allowed, effectiveMode, notice) = guardEnabled
                    ? SafetyGuardrails.EvaluateBatteryModeGuard(mode, livePower)
                    : (true, mode, string.Empty);

                if (!allowed)
                {
                    RuntimeDiagnosticLog.Write(
                        "GUARD",
                        $"Blocked SetOperatingMode req={mode} livePower={livePower} batAutoSave={guardEnabled}");
                    var nextTel = livePower == LivePowerSourceState.Unknown
                        ? _state.Telemetry
                        : _state.Telemetry with { AcOnline = !physicallyOnBattery };
                    _state = _state with
                    {
                        Telemetry = nextTel,
                        Safety = _state.Safety with
                        {
                            OnBatteryPower = notAcConfirmed,
                            BatteryOcLockActive = true,
                            LastGuardrailNotice = notice
                        }
                    };
                    return (false, notice, _state);
                }

                var gpuBounds = _gpuPowerBoundsProvider();
                var nextPerf = _perf.CreatePresetForHardware(effectiveMode, gpuBounds, ReadLiveSmartApcTable()) with
                {
                    ReadStatus = HardwareItemStatus.Available,
                    FanBoostEnabled = prev.FanBoostEnabled,
                    CustomProfileIndex = prev.CustomProfileIndex
                };

                _lastSelfModeWriteUtc = DateTime.UtcNow;
                _lastSelfFanBoostWriteUtc = DateTime.UtcNow;
                bool clampDc = notAcConfirmed && guardEnabled;
                var (verified, warn, effectiveWhisper, wmOk) = _perf.ApplyModeAndSettingsDetailed(
                    nextPerf,
                    clampDc,
                    _state.Capabilities.SupportsCpuVoltageOffset,
                    physicallyOnBattery: notAcConfirmed,
                    isAmdPlatform: _state.Capabilities.IsAmdPlatform,
                    previousWhisperEnabled: prev.WhisperModeEnabled);

                if (!verified)
                {
                    return RollbackOrMarkPerformanceUnconfirmedLocked(prev, warn, clampDc, notAcConfirmed);
                }

                bool whisperOffRejected = prev.WhisperModeEnabled && !nextPerf.WhisperModeEnabled && !wmOk;
                nextPerf = nextPerf with
                {
                    WhisperModeEnabled = effectiveWhisper,
                    WhisperTargetFps = whisperOffRejected ? prev.WhisperTargetFps : nextPerf.WhisperTargetFps
                };
                string whisperNotice = whisperOffRejected
                    ? "NVIDIA 驱动拒绝关闭静音帧率（WhisperMode），仍保持开启。"
                    : string.Empty;

                RuntimeDiagnosticLog.Write(
                    "PERF",
                    $"SetOperatingMode req={mode} eff={effectiveMode} livePower={livePower} batAutoSave={guardEnabled} wmEff={effectiveWhisper} wmOk={wmOk}");
                var syncedTel = livePower == LivePowerSourceState.Unknown
                    ? _state.Telemetry
                    : _state.Telemetry with { AcOnline = !physicallyOnBattery };
                _state = _state with
                {
                    Telemetry = syncedTel,
                    Performance = nextPerf,
                    Safety = _state.Safety with
                    {
                        OnBatteryPower = notAcConfirmed,
                        BatteryOcLockActive = false,
                        LastGuardrailNotice = whisperNotice
                    }
                };
                string saveError = "";
                bool saved = !persistState || SaveStateWithOptionalLock(
                    crossLock.Handle,
                    out saveError,
                    isExplicitUserWrite: true,
                    mergeOntoDisk: disk => disk with { Performance = nextPerf });
                if (raiseOsd) osdMode = effectiveMode;
                result = !saved
                    ? (false,
                        FormatSessionOnlySaveFailure(
                            whisperOffRejected
                                ? $"已切换至 {ModeDisplayName(effectiveMode)}（仅本次已生效，NVIDIA 驱动拒绝关闭静音帧率）"
                                : $"已切换至 {ModeDisplayName(effectiveMode)}（仅本次已生效）",
                            saveError),
                        _state)
                    : (true,
                        whisperOffRejected
                            ? $"已切换至 {ModeDisplayName(effectiveMode)}（NVIDIA 驱动拒绝关闭静音帧率，WhisperMode 仍保持开启）"
                            : $"已切换至 {ModeDisplayName(effectiveMode)}",
                        _state);
            }
        }

        if (osdMode.HasValue) RaiseModeOsd(osdMode.Value);
        return result;
    }

    private (bool Success, string Message, ConsoleFullState State) RollbackOrMarkPerformanceUnconfirmedLocked(
        PerformanceSettings prev,
        string failureReason,
        bool clampOnBattery,
        bool physicallyOnBattery)
    {
        var liveGpuBounds = _gpuPowerBoundsProvider();
        var (probeBase, probeMax, probeCtgp, probeDb) = PerformanceEngine.ComputeGpuPowerProfile(
            OperatingMode.Turbo,
            liveGpuBounds,
            ReadLiveSmartApcTable());
        bool hasProbedGpu = probeBase is >= 35 and <= 200 && probeMax >= probeBase;
        var safePrev = prev with
        {
            GpuBaseTgpWatts = hasProbedGpu ? probeBase : 0,
            GpuMaxTgpWatts = hasProbedGpu ? probeMax : 0,
            GpuConfigurableTgpWatts = hasProbedGpu ? Math.Clamp(prev.GpuConfigurableTgpWatts, probeBase, probeCtgp) : 0,
            GpuDynamicBoostWatts = hasProbedGpu ? Math.Clamp(prev.GpuDynamicBoostWatts, 0, Math.Min(probeDb, Math.Max(0, probeMax - Math.Clamp(prev.GpuConfigurableTgpWatts, probeBase, probeCtgp)))) : 0
        };

        if (prev.ReadStatus == HardwareItemStatus.Available)
        {
            _lastSelfModeWriteUtc = DateTime.UtcNow;
            _lastSelfFanBoostWriteUtc = DateTime.UtcNow;
            var (restored, restoreWarn, _, _) = _perf.ApplyModeAndSettingsDetailed(
                safePrev,
                clampOnBattery,
                _state.Capabilities.SupportsCpuVoltageOffset,
                physicallyOnBattery: physicallyOnBattery,
                isAmdPlatform: _state.Capabilities.IsAmdPlatform,
                previousWhisperEnabled: prev.WhisperModeEnabled);

            if (restored)
            {
                RuntimeDiagnosticLog.Write(
                    "PERF",
                    $"Hardware rollback succeeded -> restored mode={prev.Mode} after failure: {failureReason}");
                _state = _state with
                {
                    Performance = safePrev with { ReadStatus = HardwareItemStatus.Available },
                    Safety = _state.Safety with { LastGuardrailNotice = failureReason }
                };
                return (false, $"{failureReason} 已自动恢复至上一核验状态（{ModeDisplayName(prev.Mode)}）。", _state);
            }

            RuntimeDiagnosticLog.Write(
                "PERF",
                $"Hardware rollback FAILED -> prevMode={prev.Mode} restoreWarn={restoreWarn} origFailure={failureReason}");
        }

        // Rollback also failed or previous state was unconfirmed: read live EC if possible, mark UnavailableRetryable, do NOT save!
        var liveUnconfirmed = ReadLivePerformanceState(
            safePrev,
            allowEcRead: true,
            _state.Capabilities,
            liveGpuBounds) with
        {
            ReadStatus = HardwareItemStatus.UnavailableRetryable
        };
        _state = _state with
        {
            Performance = liveUnconfirmed,
            Safety = _state.Safety with { LastGuardrailNotice = failureReason }
        };
        return (false, $"{failureReason} 尝试撤销部分硬件写入也未能通过回读核验，当前硬件状态未确认，请重新同步硬件。", _state);
    }

    public (bool Success, string Message, ConsoleFullState State) SetFanBoost(bool enabled, bool raiseOsd = false)
    {
        bool shouldRaiseOsd = false;
        (bool Success, string Message, ConsoleFullState State) result;
        lock (_gate)
        {
            if (!TryBeginHardwareWriteLocked("强冷控制", out var crossLock, out string blockMsg))
                return (false, blockMsg, _state);

            using (crossLock)
            {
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
                bool saved = SaveStateWithOptionalLock(
                    crossLock.Handle,
                    out string saveError,
                    isExplicitUserWrite: true,
                    mergeOntoDisk: disk => disk with { Performance = disk.Performance with { FanBoostEnabled = enabled } });

                shouldRaiseOsd = raiseOsd;
                result = saved
                    ? (true, enabled ? "一键强冷已开启" : "一键强冷已关闭", _state)
                    : (false, FormatSessionOnlySaveFailure(enabled ? "一键强冷仅本次已开启" : "一键强冷仅本次已关闭", saveError), _state);
            }
        }

        if (shouldRaiseOsd)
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
        return result;
    }

    public ConsoleFullState UpdatePerformance(PerformanceSettings updated) =>
        UpdatePerformanceDetailed(updated).State;

    public (bool Success, string Message, ConsoleFullState State) UpdatePerformanceDetailed(PerformanceSettings updated)
    {
        lock (_gate)
        {
            if (!TryBeginHardwareWriteLocked("性能参数控制", out var crossLock, out string blockMsg))
                return (false, blockMsg, _state);

            using (crossLock)
            {
                var prev = _state.Performance;
                var livePower = _livePowerSourceProvider();
                bool physicallyOnBattery = livePower == LivePowerSourceState.OnBattery;
                bool notAcConfirmed = livePower != LivePowerSourceState.AcOnline;
                bool batteryProtectionActive = notAcConfirmed && _state.Preferences.BatteryAutoSaveEnabled;
                bool requestedCurveChanged = !AreFanCurvesEqual(prev.FanCurve, updated.FanCurve);

                var (updateAllowed, guardMsg) = SafetyGuardrails.EvaluateBatteryPerformanceUpdateGuard(
                    prev,
                    updated,
                    livePower,
                    _state.Preferences.BatteryAutoSaveEnabled,
                    requestedCurveChanged);
                if (!updateAllowed)
                {
                    RuntimeDiagnosticLog.Write(
                        "GUARD",
                        $"Blocked UpdatePerformance livePower={livePower} reqMode={updated.Mode} prevMode={prev.Mode} fanCurveChanged={requestedCurveChanged}");
                    var nextTel = livePower == LivePowerSourceState.Unknown
                        ? _state.Telemetry
                        : _state.Telemetry with { AcOnline = !physicallyOnBattery };
                    _state = _state with
                    {
                        Telemetry = nextTel,
                        Safety = _state.Safety with
                        {
                            OnBatteryPower = notAcConfirmed,
                            BatteryOcLockActive = true,
                            LastGuardrailNotice = guardMsg
                        }
                    };
                    return (false, guardMsg, _state);
                }

                var factoryMeta = _perf.ReadFactoryPowerMetadata();
                int maxPl1 = Math.Max(140, Math.Max(prev.CpuPl1MaxWatts, Math.Max(updated.CpuPl1MaxWatts, factoryMeta.MaxPl1)));
                int maxPl2 = Math.Max(165, Math.Max(prev.CpuPl2MaxWatts, Math.Max(updated.CpuPl2MaxWatts, factoryMeta.MaxPl2)));
                var (pl1, pl2, pl4) = SafetyGuardrails.SanitizePowerLimits(
                    updated.CpuPl1Watts,
                    updated.CpuPl2Watts,
                    updated.CpuPl4Watts,
                    maxPl1,
                    maxPl2,
                    factoryMeta.TurboPl4);
                var (probeGpuBase, probeGpuMax, probeMaxCtgp, probeMaxDb) = PerformanceEngine.ComputeGpuPowerProfile(
                    OperatingMode.Turbo,
                    _gpuPowerBoundsProvider(),
                    ReadLiveSmartApcTable());
                bool hasProbedGpu = probeGpuBase is >= 35 and <= 200 && probeGpuMax >= probeGpuBase;
                int safeGpuCtgp = hasProbedGpu
                    ? Math.Clamp(updated.GpuConfigurableTgpWatts, probeGpuBase, probeMaxCtgp)
                    : 0;
                int safeGpuDb = hasProbedGpu
                    ? Math.Clamp(updated.GpuDynamicBoostWatts, 0, Math.Min(probeMaxDb, Math.Max(0, probeGpuMax - safeGpuCtgp)))
                    : 0;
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
                    GpuBaseTgpWatts = hasProbedGpu ? probeGpuBase : 0,
                    GpuMaxTgpWatts = hasProbedGpu ? probeGpuMax : 0,
                    GpuConfigurableTgpWatts = safeGpuCtgp,
                    GpuDynamicBoostWatts = safeGpuDb,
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
                bool whisperRejected = false;
                string whisperWarning = "";
                bool effectiveWhisper = clean.WhisperModeEnabled;

                // ADR-0006 safety boundary: ANY mode/boost transition runs full OEM ApplyModeAndSettings;
                // only strictly isolated same-mode sub-operations skip unrelated hardware domains.
                if (modeOrBoostChanged || ((powerOrGpuChanged || whisperChanged) && fanCurveChanged))
                {
                    _lastSelfModeWriteUtc = DateTime.UtcNow;
                    _lastSelfFanBoostWriteUtc = DateTime.UtcNow;
                    bool wmOk;
                    (fanVerified, fanWarning, effectiveWhisper, wmOk) = _perf.ApplyModeAndSettingsDetailed(
                        clean,
                        batteryProtectionActive,
                        _state.Capabilities.SupportsCpuVoltageOffset,
                        physicallyOnBattery: notAcConfirmed,
                        isAmdPlatform: _state.Capabilities.IsAmdPlatform,
                        previousWhisperEnabled: prev.WhisperModeEnabled);
                    if (whisperChanged && !wmOk)
                    {
                        whisperRejected = true;
                        whisperWarning = clean.WhisperModeEnabled
                            ? (effectiveWhisper
                                ? "NVIDIA 驱动已开启静音帧率（WhisperMode），但目标帧率设置失败，当前仍处于开启状态。"
                                : "NVIDIA 驱动拒绝启用静音帧率（WhisperMode），未生效。")
                            : "NVIDIA 驱动拒绝关闭静音帧率（WhisperMode），仍保持开启。";
                    }
                }
                if (!modeOrBoostChanged && whisperChanged && !powerOrGpuChanged && !fanCurveChanged)
                {
                    var (wmOk, effWm, wmWarn) = _perf.ApplyWhisperModeOnly(clean, prev.WhisperModeEnabled, prev.WhisperTargetFps);
                    if (!wmOk)
                    {
                        if (effWm != prev.WhisperModeEnabled)
                        {
                            _state = _state with
                            {
                                Performance = _state.Performance with { WhisperModeEnabled = effWm }
                            };
                        }
                        return (false, wmWarn, _state);
                    }
                    effectiveWhisper = effWm;
                }
                if (!modeOrBoostChanged && fanCurveChanged && !powerOrGpuChanged && !whisperChanged)
                {
                    bool isCustomCurve = clean.Mode == OperatingMode.Custom;
                    byte expected1873 = _perf.ComputeExpectedFanModeByte(clean, batteryProtectionActive || notAcConfirmed);
                    (fanVerified, fanWarning) = _perf.ApplyFanCurveOnly(
                        clean.FanCurve,
                        ensureCustomMode: isCustomCurve,
                        verifyCustomModeActive: isCustomCurve,
                        expectedFanModeBaseByte: expected1873,
                        verifyNonCustomCleared: !isCustomCurve);
                }
                if (!modeOrBoostChanged && (powerOrGpuChanged || whisperChanged) && !fanCurveChanged && !(whisperChanged && !powerOrGpuChanged))
                {
                    var (wmOk, effWm) = _perf.ApplyPowerAndGpuTuningOnly(
                        clean,
                        batteryProtectionActive,
                        voltageChanged,
                        _state.Capabilities.SupportsCpuVoltageOffset,
                        _state.Capabilities.IsAmdPlatform,
                        physicallyOnBattery: notAcConfirmed,
                        previousWhisperEnabled: prev.WhisperModeEnabled);
                    effectiveWhisper = effWm;
                    if (whisperChanged && !wmOk)
                    {
                        whisperRejected = true;
                        whisperWarning = clean.WhisperModeEnabled
                            ? (effectiveWhisper
                                ? "NVIDIA 驱动已开启静音帧率（WhisperMode），但目标帧率设置失败，当前仍处于开启状态。"
                                : "NVIDIA 驱动拒绝启用静音帧率（WhisperMode），未生效。")
                            : "NVIDIA 驱动拒绝关闭静音帧率（WhisperMode），仍保持开启。";
                    }
                }

                if (!fanVerified)
                {
                    return RollbackOrMarkPerformanceUnconfirmedLocked(prev, fanWarning, batteryProtectionActive, notAcConfirmed);
                }

                clean = clean with
                {
                    WhisperModeEnabled = effectiveWhisper,
                    WhisperTargetFps = whisperRejected ? prev.WhisperTargetFps : clean.WhisperTargetFps
                };

                var syncedTel = livePower == LivePowerSourceState.Unknown
                    ? _state.Telemetry
                    : _state.Telemetry with { AcOnline = !physicallyOnBattery };
                _state = _state with
                {
                    Telemetry = syncedTel,
                    Performance = clean,
                    Safety = _state.Safety with
                    {
                        OnBatteryPower = notAcConfirmed,
                        BatteryOcLockActive = false,
                        FanSafetyFloorActive = clean.FanCurve.SafetyFloorEnabled
                    }
                };
                bool saved = SaveStateWithOptionalLock(
                    crossLock.Handle,
                    out string saveError,
                    isExplicitUserWrite: true,
                    mergeOntoDisk: disk => disk with { Performance = clean });
                if (whisperRejected && !saved)
                {
                    return (false, $"{whisperWarning}；{FormatSessionOnlySaveFailure("其余性能设置仅本次已生效", saveError)}", _state);
                }
                if (whisperRejected)
                {
                    return (false, whisperWarning, _state);
                }
                if (!saved)
                {
                    return (false, FormatSessionOnlySaveFailure("性能设置仅本次已生效", saveError), _state);
                }
                return (true, "性能设置已生效", _state);
            }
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

    public (bool Success, string Message, ConsoleFullState State) UpdateGeneral(GeneralSettings updated) =>
        PatchGeneralCore(GeneralSettingsPatch.FromFull(updated), writeExplicitEvenIfSameValue: false);

    public (bool Success, string Message, ConsoleFullState State) PatchGeneral(GeneralSettingsPatch patch) =>
        PatchGeneralCore(patch, writeExplicitEvenIfSameValue: true);

    private (bool Success, string Message, ConsoleFullState State) PatchGeneralCore(
        GeneralSettingsPatch patch,
        bool writeExplicitEvenIfSameValue)
    {
        lock (_gate)
        {
            if (!TryBeginHardwareWriteLocked("硬件开关", out var crossLock, out string blockMsg))
                return (false, blockMsg, _state);

            using (crossLock)
            {
                var effective = _state.General;
                bool allOk = true;
                bool anyApplied = false;
                var errors = new List<string>();
                bool? appliedWinKey = null;
                bool? appliedUsb = null;
                bool? appliedTouchpad = null;
                HardwareItemStatus? appliedTouchpadStatus = null;
                bool? appliedFnKey = null;
                bool? appliedAcRecovery = null;
                int? appliedBrightness = null;
                bool? appliedWebcam = null;
                bool? appliedOsd = null;
                int? appliedKbSleep = null;
                bool? appliedWifi = null;
                bool? appliedBluetooth = null;

                if (patch.WinKeyLocked.HasValue)
                {
                    bool shouldCheckLive = writeExplicitEvenIfSameValue ||
                                           patch.WinKeyLocked.Value != effective.WinKeyLocked ||
                                           effective.WinKeyStatus != HardwareItemStatus.Available;
                    if (shouldCheckLive)
                    {
                        bool winOk = _general.SetWinKeyLock(patch.WinKeyLocked.Value);
                        if (winOk)
                        {
                            effective = effective with { WinKeyLocked = patch.WinKeyLocked.Value, WinKeyStatus = HardwareItemStatus.Available };
                            appliedWinKey = patch.WinKeyLocked.Value;
                            anyApplied = true;
                        }
                        if (!winOk)
                        {
                            allOk = false;
                            effective = effective with { WinKeyStatus = HardwareItemStatus.UnavailableRetryable };
                            errors.Add("Win 键锁定写入失败（EC 未就绪）");
                        }
                    }
                }
                if (patch.UsbSleepChargeEnabled.HasValue)
                {
                    bool shouldCheckLive = writeExplicitEvenIfSameValue ||
                                           patch.UsbSleepChargeEnabled.Value != effective.UsbSleepChargeEnabled ||
                                           effective.UsbSleepChargeStatus != HardwareItemStatus.Available;
                    if (shouldCheckLive)
                    {
                        var usbRes = _general.SetUsbSleepChargeVerified(patch.UsbSleepChargeEnabled.Value);
                        if (usbRes.Succeeded)
                        {
                            effective = effective with
                            {
                                UsbSleepChargeEnabled = patch.UsbSleepChargeEnabled.Value,
                                UsbSleepChargeStatus = HardwareItemStatus.Available
                            };
                            appliedUsb = patch.UsbSleepChargeEnabled.Value;
                            anyApplied = true;
                        }
                        if (!usbRes.Succeeded)
                        {
                            allOk = false;
                            effective = effective with
                            {
                                UsbSleepChargeEnabled = usbRes.ObservedValue ?? effective.UsbSleepChargeEnabled,
                                UsbSleepChargeStatus = HardwareItemStatus.UnavailableRetryable
                            };
                            errors.Add(usbRes.Outcome switch
                            {
                                HardwareSwitchWriteOutcome.ReadFailed => "关机 USB 供电读取失败（无法读取 EC 寄存器）",
                                HardwareSwitchWriteOutcome.ReadbackMismatch => "关机 USB 供电写后回读不一致（未确认生效）",
                                _ => "关机 USB 供电写入失败（EC 拒绝写入）"
                            });
                        }
                    }
                }
                if (patch.TouchpadEnabled.HasValue)
                {
                    bool shouldWrite = writeExplicitEvenIfSameValue ||
                                       patch.TouchpadEnabled.Value != effective.TouchpadEnabled ||
                                       effective.TouchpadStatus != HardwareItemStatus.Available;
                    if (shouldWrite)
                    {
                        // Sync EC touchpad LED/flag; Session-1 Precision TouchPad toggle is executed by ConsoleBackendClient/TrayOsd
                        bool tpEcOk = _general.SetTouchpadEcFlag(patch.TouchpadEnabled.Value);
                        var nextTpStatus = tpEcOk ? HardwareItemStatus.Available : effective.TouchpadStatus;
                        effective = effective with
                        {
                            TouchpadEnabled = patch.TouchpadEnabled.Value,
                            TouchpadStatus = nextTpStatus
                        };
                        appliedTouchpad = patch.TouchpadEnabled.Value;
                        appliedTouchpadStatus = nextTpStatus;
                        anyApplied = true;
                    }
                }
                if (patch.FnKeyLocked.HasValue)
                {
                    bool shouldWrite = writeExplicitEvenIfSameValue ||
                                       patch.FnKeyLocked.Value != effective.FnKeyLocked ||
                                       effective.FnKeyStatus != HardwareItemStatus.Available;
                    if (shouldWrite)
                    {
                        bool fnOk = _general.SetFnKeyLock(patch.FnKeyLocked.Value);
                        if (fnOk)
                        {
                            effective = effective with { FnKeyLocked = patch.FnKeyLocked.Value, FnKeyStatus = HardwareItemStatus.Available };
                            appliedFnKey = patch.FnKeyLocked.Value;
                            anyApplied = true;
                        }
                        if (!fnOk)
                        {
                            allOk = false;
                            effective = effective with { FnKeyStatus = HardwareItemStatus.UnavailableRetryable };
                            errors.Add("Fn 锁定写入失败（EC/UEFI 未就绪）");
                        }
                    }
                }
                if (patch.AcRecoveryEnabled.HasValue)
                {
                    bool shouldWrite = writeExplicitEvenIfSameValue ||
                                       patch.AcRecoveryEnabled.Value != effective.AcRecoveryEnabled ||
                                       effective.AcRecoveryStatus != HardwareItemStatus.Available;
                    if (shouldWrite)
                    {
                        var (acOk, _, acMsg) = _general.SetAcRecoveryDetailed(patch.AcRecoveryEnabled.Value, _state.Capabilities.IsElevatedBackend);
                        if (acOk)
                        {
                            effective = effective with { AcRecoveryEnabled = patch.AcRecoveryEnabled.Value, AcRecoveryStatus = HardwareItemStatus.Available };
                            appliedAcRecovery = patch.AcRecoveryEnabled.Value;
                            anyApplied = true;
                        }
                        if (!acOk)
                        {
                            allOk = false;
                            effective = effective with { AcRecoveryStatus = HardwareItemStatus.UnavailableRetryable };
                            errors.Add(string.IsNullOrWhiteSpace(acMsg) ? "接通电源自启写入失败" : acMsg);
                        }
                    }
                }
                if (patch.ScreenBrightnessPercent.HasValue)
                {
                    bool shouldWrite = writeExplicitEvenIfSameValue ||
                                       patch.ScreenBrightnessPercent.Value != effective.ScreenBrightnessPercent ||
                                       effective.BrightnessStatus != HardwareItemStatus.Available;
                    if (shouldWrite)
                    {
                        bool brightOk = _general.SetScreenBrightness(patch.ScreenBrightnessPercent.Value);
                        if (brightOk)
                        {
                            effective = effective with { ScreenBrightnessPercent = patch.ScreenBrightnessPercent.Value, BrightnessStatus = HardwareItemStatus.Available };
                            appliedBrightness = patch.ScreenBrightnessPercent.Value;
                            anyApplied = true;
                        }
                        if (!brightOk)
                        {
                            allOk = false;
                            effective = effective with { BrightnessStatus = HardwareItemStatus.UnavailableRetryable };
                            errors.Add("屏幕亮度调节失败");
                        }
                    }
                }
                if (patch.WebcamEnabled.HasValue)
                {
                    bool shouldWrite = writeExplicitEvenIfSameValue ||
                                       patch.WebcamEnabled.Value != effective.WebcamEnabled ||
                                       effective.WebcamStatus != HardwareItemStatus.Available;
                    if (shouldWrite)
                    {
                        var (camOk, _, camMsg) = _general.SetWebcamEnabledDetailed(patch.WebcamEnabled.Value, _state.Capabilities.IsElevatedBackend);
                        if (camOk)
                        {
                            effective = effective with { WebcamEnabled = patch.WebcamEnabled.Value, WebcamStatus = HardwareItemStatus.Available };
                            appliedWebcam = patch.WebcamEnabled.Value;
                            anyApplied = true;
                        }
                        if (!camOk)
                        {
                            allOk = false;
                            effective = effective with { WebcamStatus = HardwareItemStatus.UnavailableRetryable };
                            errors.Add(camMsg);
                        }
                    }
                }

                // User-session managed flags (Osd, KeyboardSleepMinutes, Wifi, Bluetooth): apply ONLY patched fields so concurrent/cross-backend updates never clobber each other!
                if (patch.OsdEnabled.HasValue && (writeExplicitEvenIfSameValue || patch.OsdEnabled.Value != effective.OsdEnabled))
                {
                    effective = effective with { OsdEnabled = patch.OsdEnabled.Value };
                    appliedOsd = patch.OsdEnabled.Value;
                    anyApplied = true;
                }
                if (patch.KeyboardSleepMinutes.HasValue && (writeExplicitEvenIfSameValue || patch.KeyboardSleepMinutes.Value != effective.KeyboardSleepMinutes))
                {
                    effective = effective with { KeyboardSleepMinutes = patch.KeyboardSleepMinutes.Value };
                    appliedKbSleep = patch.KeyboardSleepMinutes.Value;
                    anyApplied = true;
                }
                if (patch.WifiEnabled.HasValue && (writeExplicitEvenIfSameValue || patch.WifiEnabled.Value != effective.WifiEnabled))
                {
                    effective = effective with { WifiEnabled = patch.WifiEnabled.Value };
                    appliedWifi = patch.WifiEnabled.Value;
                    anyApplied = true;
                }
                if (patch.BluetoothEnabled.HasValue && (writeExplicitEvenIfSameValue || patch.BluetoothEnabled.Value != effective.BluetoothEnabled))
                {
                    effective = effective with { BluetoothEnabled = patch.BluetoothEnabled.Value };
                    appliedBluetooth = patch.BluetoothEnabled.Value;
                    anyApplied = true;
                }

                effective = effective with
                {
                    EcFlagsStatus = ComputeAggregateEcFlagsStatus(
                        effective.WinKeyStatus,
                        effective.UsbSleepChargeStatus,
                        effective.FnKeyStatus,
                        effective.AcRecoveryStatus,
                        effective.TouchpadStatus)
                };

                _state = _state with { General = effective };

                // D05: If nothing succeeded on hardware or software, NEVER persist unconfirmed values to disk!
                if (!allOk && !anyApplied)
                    return (false, string.Join("；", errors), _state);

                var narrowDiskPatch = new GeneralSettingsPatch
                {
                    WinKeyLocked = appliedWinKey,
                    UsbSleepChargeEnabled = appliedUsb,
                    TouchpadEnabled = appliedTouchpad,
                    FnKeyLocked = appliedFnKey,
                    AcRecoveryEnabled = appliedAcRecovery,
                    ScreenBrightnessPercent = appliedBrightness,
                    WebcamEnabled = appliedWebcam,
                    OsdEnabled = appliedOsd,
                    KeyboardSleepMinutes = appliedKbSleep,
                    WifiEnabled = appliedWifi,
                    BluetoothEnabled = appliedBluetooth
                };

                bool saved = SaveStateWithOptionalLock(
                    crossLock.Handle,
                    out string saveError,
                    isExplicitUserWrite: true,
                    mergeOntoDisk: disk =>
                    {
                        var mergedGen = narrowDiskPatch.ApplyTo(disk.General) with
                        {
                            WinKeyStatus = appliedWinKey.HasValue ? HardwareItemStatus.Available : disk.General.WinKeyStatus,
                            UsbSleepChargeStatus = appliedUsb.HasValue ? HardwareItemStatus.Available : disk.General.UsbSleepChargeStatus,
                            TouchpadStatus = appliedTouchpadStatus ?? disk.General.TouchpadStatus,
                            FnKeyStatus = appliedFnKey.HasValue ? HardwareItemStatus.Available : disk.General.FnKeyStatus,
                            AcRecoveryStatus = appliedAcRecovery.HasValue ? HardwareItemStatus.Available : disk.General.AcRecoveryStatus,
                            BrightnessStatus = appliedBrightness.HasValue ? HardwareItemStatus.Available : disk.General.BrightnessStatus,
                            WebcamStatus = appliedWebcam.HasValue ? HardwareItemStatus.Available : disk.General.WebcamStatus
                        };
                        mergedGen = mergedGen with
                        {
                            EcFlagsStatus = ComputeAggregateEcFlagsStatus(
                                mergedGen.WinKeyStatus,
                                mergedGen.UsbSleepChargeStatus,
                                mergedGen.FnKeyStatus,
                                mergedGen.AcRecoveryStatus,
                                mergedGen.TouchpadStatus)
                        };
                        return disk with { General = mergedGen };
                    });
                if (!allOk && !saved)
                {
                    string detail = string.IsNullOrWhiteSpace(saveError) ? "配置文件无法写入" : saveError;
                    string suffix = $"；其余变更仅本次已生效，但配置未保存（重启后无法保留）：{detail}";
                    return (false, string.Join("；", errors) + suffix, _state);
                }
                if (!allOk)
                    return (false, string.Join("；", errors), _state);
                if (!saved)
                    return (false, FormatSessionOnlySaveFailure("设置仅本次已生效", saveError), _state);
                return (true, "设置已生效", _state);
            }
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
            if (!TryBeginHardwareWriteLocked("显卡切换", out var crossLock, out string blockMsg))
                return new MuxSwitchResponse(false, MuxFailureKind.WriteRejected, blockMsg, _state);

            using (crossLock)
            {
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
                    allowFallback,
                    isMuxWriteChannelVerified: _state.Capabilities.IsHardwareCompatible,
                    enforcePayloadVerification: true,
                    ecProjectId: _state.Capabilities.ProjectId);
                if (res.Success)
                {
                    MuxDisplayMode? nextPending = target == _state.General.CurrentMuxMode ? null : target;
                    _state = _state with
                    {
                        General = _state.General with
                        {
                            PendingMuxMode = nextPending,
                            MuxStatus = HardwareItemStatus.Available,
                            MuxSwitchCapability = MuxSwitchCapability.Available,
                            MuxStatusReason = ""
                        },
                        Preferences = nextPrefs
                    };
                    SaveStateWithOptionalLock(
                        crossLock.Handle,
                        out _,
                        isExplicitUserWrite: true,
                        mergeOntoDisk: disk => disk with
                        {
                            General = disk.General with
                            {
                                PendingMuxMode = nextPending,
                                MuxStatus = HardwareItemStatus.Available,
                                MuxSwitchCapability = MuxSwitchCapability.Available,
                                MuxStatusReason = ""
                            },
                            Preferences = disk.Preferences with
                            {
                                ObservedHybridMuxCode = nextPrefs.ObservedHybridMuxCode != 0 ? nextPrefs.ObservedHybridMuxCode : disk.Preferences.ObservedHybridMuxCode,
                                ObservedHybridMuxFingerprint = !string.IsNullOrWhiteSpace(nextPrefs.ObservedHybridMuxFingerprint) ? nextPrefs.ObservedHybridMuxFingerprint : disk.Preferences.ObservedHybridMuxFingerprint
                            }
                        });
                }
                return new MuxSwitchResponse(res.Success, res.FailureKind, res.Message, _state);
            }
        }
    }

    public void TriggerDisplayOff() => _general.TurnOffDisplayNow();

    public ConsoleFullState UpdateLighting(KeyboardLightingSettings updated) =>
        UpdateLightingDetailed(updated).State;

    public (bool Success, string Message, ConsoleFullState State) UpdateLightingDetailed(KeyboardLightingSettings updated)
    {
        lock (_gate)
        {
            if (!TryBeginHardwareWriteLocked("键盘背光", out var crossLock, out string blockMsg))
                return (false, blockMsg, _state);

            using (crossLock)
            {
                _rgb.Apply(updated, !_state.Telemetry.AcOnline);
                _state = _state with { Lighting = updated };
                if (!SaveStateWithOptionalLock(
                    crossLock.Handle,
                    out string saveError,
                    isExplicitUserWrite: true,
                    mergeOntoDisk: disk => disk with { Lighting = updated }))
                    return (false, FormatSessionOnlySaveFailure("键盘背光仅本次已生效", saveError), _state);
                return (true, "键盘背光已更新", _state);
            }
        }
    }

    public void SetKeyboardTempSleep(bool sleepOff)
    {
        lock (_gate)
        {
            if (!TryBeginHardwareWriteLocked("键盘背光休眠", out var crossLock, out _)) return;
            using (crossLock)
            {
                _rgb.SetTemporarySleepOff(sleepOff);
            }
        }
    }

    public (bool Success, string Message, ConsoleFullState State) UpdateBattery(BatterySettings updated)
    {
        lock (_gate)
        {
            if (!TryBeginHardwareWriteLocked("电池养护", out var crossLock, out string blockMsg))
                return (false, blockMsg, _state);

            using (crossLock)
            {
                bool ok = _battery.Apply(updated);
                if (!ok) return (false, "EC 硬件通道未就绪，电池上限未写入", _state);
                _state = _state with { Battery = updated };
                if (!SaveStateWithOptionalLock(
                    crossLock.Handle,
                    out string saveError,
                    isExplicitUserWrite: true,
                    mergeOntoDisk: disk => disk with { Battery = updated }))
                    return (false, FormatSessionOnlySaveFailure("电池养护策略仅本次已生效", saveError), _state);
                return (true, "电池养护策略已更新", _state);
            }
        }
    }

    public ConsoleFullState UpdateDisplay(DisplaySettings updated) =>
        UpdateDisplayDetailed(updated).State;

    public (bool Success, string Message, ConsoleFullState State) UpdateDisplayDetailed(DisplaySettings updated)
    {
        lock (_gate)
        {
            ReconcileExternalDiskStateLocked(forceRead: true);
            _display.ApplyColorSettings(updated);
            var nextDisplay = updated with { FactoryCalibrationActive = false };
            _state = _state with { Display = nextDisplay };
            if (!SaveState(
                out string saveError,
                isExplicitUserWrite: true,
                mergeOntoDisk: disk => disk with { Display = nextDisplay }))
                return (false, FormatSessionOnlySaveFailure("显示色彩仅本次已生效", saveError), _state);
            return (true, "显示色彩已更新", _state);
        }
    }

    public (bool Success, ConsoleFullState State) ApplyIccProfile(string fileName)
    {
        var (ok, _, st) = ApplyIccProfileDetailed(fileName);
        return (ok, st);
    }

    public (bool Success, string Message, ConsoleFullState State) ApplyIccProfileDetailed(string fileName)
    {
        lock (_gate)
        {
            ReconcileExternalDiskStateLocked(forceRead: true);
            bool ok = _display.ApplyFactoryIccProfile(fileName);
            var nextDisplay = _state.Display with
            {
                ColorFeatureEnabled = !ok && _state.Display.ColorFeatureEnabled,
                FactoryCalibrationActive = ok,
                ActiveIccProfile = ok ? fileName : _state.Display.ActiveIccProfile
            };
            _state = _state with { Display = nextDisplay };
            bool saved = SaveState(
                out string saveError,
                isExplicitUserWrite: true,
                mergeOntoDisk: disk => disk with { Display = nextDisplay });
            if (!ok && !saved)
                return (false, $"出厂校色应用失败；配置未保存（重启后无法保留）：{saveError}", _state);
            if (!ok)
                return (false, "未找到对应的出厂校色文件或系统拒绝写入", _state);
            if (!saved)
                return (false, FormatSessionOnlySaveFailure("出厂校色仅本次已生效", saveError), _state);
            return (true, "出厂校色方案已启用", _state);
        }
    }

    public ConsoleFullState ResetDisplayColor() =>
        ResetDisplayColorDetailed().State;

    public (bool Success, string Message, ConsoleFullState State) ResetDisplayColorDetailed()
    {
        lock (_gate)
        {
            ReconcileExternalDiskStateLocked(forceRead: true);
            _display.ResetToNeutral();
            var neutral = DisplayColorEngine.CreatePreset(DisplayPresetMode.Standard, _state.Display) with { ColorFeatureEnabled = true, FactoryCalibrationActive = false };
            _state = _state with { Display = neutral };
            if (!SaveState(
                out string saveError,
                isExplicitUserWrite: true,
                mergeOntoDisk: disk => disk with { Display = neutral }))
                return (false, FormatSessionOnlySaveFailure("默认色彩仅本次已生效", saveError), _state);
            return (true, "已恢复默认色彩", _state);
        }
    }

    public ConsoleFullState SetStartupMode(OperatingMode startupMode) => SetStartupMode(true, startupMode);

    public ConsoleFullState SetStartupMode(bool applyOnBoot, OperatingMode startupMode) =>
        SetStartupModeDetailed(applyOnBoot, startupMode).State;

    public (bool Success, string Message, ConsoleFullState State) SetStartupModeDetailed(bool applyOnBoot, OperatingMode startupMode)
    {
        lock (_gate)
        {
            ReconcileExternalDiskStateLocked(forceRead: true);
            var prevState = _state;
            _state = _state with
            {
                Takeover = _state.Takeover with
                {
                    ApplyStartupModeOnBoot = applyOnBoot,
                    ConfiguredStartupMode = startupMode
                }
            };
            if (!SaveState(
                out string saveError,
                isExplicitUserWrite: true,
                mergeOntoDisk: disk => disk with
                {
                    Takeover = disk.Takeover with
                    {
                        ApplyStartupModeOnBoot = applyOnBoot,
                        ConfiguredStartupMode = startupMode
                    }
                }))
            {
                _state = prevState;
                string detail = string.IsNullOrWhiteSpace(saveError) ? "配置文件无法写入" : saveError;
                return (false, $"开机默认模式未保存（重启后无法生效）：{detail}", _state);
            }
            return (true, "开机默认性能模式已保存", _state);
        }
    }

    public ConsoleFullState UpdatePreferences(AppPreferences prefs) =>
        UpdatePreferencesDetailed(prefs).State;

    public (bool Success, string Message, ConsoleFullState State) UpdatePreferencesDetailed(AppPreferences prefs)
    {
        lock (_gate)
        {
            using var crossLock = ConsoleStateStore.TryAcquireCrossProcessLock(_stateFilePath);
            if (!crossLock.Acquired)
                return (false, crossLock.ErrorDetail, _state);

            ReconcileExternalDiskStateWithLock(crossLock.Handle!, forceRead: true);

            var currentTaskbar = (_state.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
            var incomingTaskbar = (prefs.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
            bool preserveDiskTaskbar = prefs.TaskbarBluetoothRevision < _state.Preferences.TaskbarBluetoothRevision;
            var effectiveTaskbar = preserveDiskTaskbar ? currentTaskbar : incomingTaskbar;
            long effectiveTaskbarRev = preserveDiskTaskbar
                ? _state.Preferences.TaskbarBluetoothRevision
                : (effectiveTaskbar != currentTaskbar
                    ? _state.Preferences.TaskbarBluetoothRevision + 1
                    : _state.Preferences.TaskbarBluetoothRevision);

            // Single-authority guardrail (ADR-0013 / ADR-0014): ordinary preference updates NEVER alter
            // or revoke experimental compatibility consent, consent revision, observed hybrid MUX code,
            // or supersede a newer taskbar bluetooth revision written by another process.
            var sanitizedPrefs = prefs with
            {
                ExperimentalCompatibilityFingerprint = _state.Preferences.ExperimentalCompatibilityFingerprint,
                ExperimentalConsentRevision = _state.Preferences.ExperimentalConsentRevision,
                ObservedHybridMuxCode = _state.Preferences.ObservedHybridMuxCode,
                ObservedHybridMuxFingerprint = _state.Preferences.ObservedHybridMuxFingerprint,
                TaskbarBluetooth = effectiveTaskbar,
                TaskbarBluetoothRevision = effectiveTaskbarRev,
                WirelessUsbOverrides = (prefs.WirelessUsbOverrides ?? _state.Preferences.WirelessUsbOverrides ?? new WirelessUsbOverrideSettings()).Normalized()
            };

            _state = _state with { Preferences = sanitizedPrefs };
            if (!SaveStateWithLock(
                crossLock.Handle!,
                out string saveError,
                isExplicitUserWrite: true,
                mergeOntoDisk: disk => disk with { Preferences = sanitizedPrefs }))
                return (false, FormatSessionOnlySaveFailure("偏好设置仅本次已生效", saveError), _state);
            return (true, "偏好设置已保存", _state);
        }
    }

    public (bool Success, string Message, ConsoleFullState State) PatchPreferences(AppPreferencesPatch patch)
    {
        lock (_gate)
        {
            using var crossLock = ConsoleStateStore.TryAcquireCrossProcessLock(_stateFilePath);
            if (!crossLock.Acquired)
                return (false, crossLock.ErrorDetail, _state);

            ReconcileExternalDiskStateWithLock(crossLock.Handle!, forceRead: true);

            var currentTaskbar = (_state.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
            long currentTaskbarRev = _state.Preferences.TaskbarBluetoothRevision;
            bool touchesTaskbar = patch.TaskbarBluetooth is not null || patch.TaskbarBluetoothPatch is not null;

            // D06: Validate ExpectedTaskbarBluetoothRevision inside the cross-process lock against the live disk revision.
            if (touchesTaskbar &&
                patch.ExpectedTaskbarBluetoothRevision.HasValue &&
                patch.ExpectedTaskbarBluetoothRevision.Value != currentTaskbarRev)
            {
                return (false, "任务栏外设电量设置已在托盘或其他页面更新，请刷新后再试。", _state);
            }

            // D06: Legacy whole-object TaskbarBluetooth requires a verified matching revision baseline
            // whenever it differs from current disk state; NEVER guess Enabled/Style intent from server cache!
            if (patch.TaskbarBluetoothPatch is null && patch.TaskbarBluetooth is not null)
            {
                var incoming = patch.TaskbarBluetooth.Normalized();
                if (!patch.ExpectedTaskbarBluetoothRevision.HasValue && incoming != currentTaskbar)
                {
                    return (false, "任务栏外设电量设置缺少有效版本基线，无法确认变更意图；请刷新页面或更新客户端后重试。", _state);
                }
            }

            AppPreferences ApplyPatchToPreferences(AppPreferences basePrefs)
            {
                var next = basePrefs;
                if (patch.Theme.HasValue)
                    next = next with { Theme = patch.Theme.Value };
                if (patch.CloseBehavior.HasValue)
                    next = next with { CloseBehavior = patch.CloseBehavior.Value };
                if (patch.AutoStartEnabled.HasValue)
                    next = next with { AutoStartEnabled = patch.AutoStartEnabled.Value };
                if (patch.BatteryAutoSaveEnabled.HasValue)
                    next = next with { BatteryAutoSaveEnabled = patch.BatteryAutoSaveEnabled.Value };
                if (patch.AutoRestoreOnCrashEnabled.HasValue)
                    next = next with { AutoRestoreOnCrashEnabled = patch.AutoRestoreOnCrashEnabled.Value };
                if (patch.SleepAutoOffBacklightEnabled.HasValue)
                    next = next with { SleepAutoOffBacklightEnabled = patch.SleepAutoOffBacklightEnabled.Value };

                if (patch.TaskbarBluetoothPatch is { HasAnyChange: true })
                {
                    var curTb = (next.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
                    var mergedTb = patch.TaskbarBluetoothPatch.ApplyTo(curTb);
                    long nextRev = mergedTb != curTb
                        ? next.TaskbarBluetoothRevision + 1
                        : next.TaskbarBluetoothRevision;
                    next = next with
                    {
                        TaskbarBluetooth = mergedTb,
                        TaskbarBluetoothRevision = nextRev
                    };
                }
                if (patch.TaskbarBluetoothPatch is null && patch.TaskbarBluetooth is not null)
                {
                    var curTb = (next.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
                    var incoming = patch.TaskbarBluetooth.Normalized();
                    long nextRev = incoming != curTb
                        ? next.TaskbarBluetoothRevision + 1
                        : next.TaskbarBluetoothRevision;
                    next = next with
                    {
                        TaskbarBluetooth = incoming,
                        TaskbarBluetoothRevision = nextRev
                    };
                }

                if (patch.WirelessUsbOverrides is not null)
                    next = next with { WirelessUsbOverrides = patch.WirelessUsbOverrides.Normalized() };
                return next;
            }

            _state = _state with { Preferences = ApplyPatchToPreferences(_state.Preferences) };
            if (!SaveStateWithLock(
                crossLock.Handle!,
                out string saveError,
                isExplicitUserWrite: true,
                mergeOntoDisk: disk => disk with { Preferences = ApplyPatchToPreferences(disk.Preferences) }))
            {
                return (false, FormatSessionOnlySaveFailure("偏好设置仅本次已生效", saveError), _state);
            }
            return (true, "偏好设置已保存", _state);
        }
    }

    public (bool Success, string Message, ConsoleFullState State) SetExperimentalCompatibility(bool enable)
    {
        bool shouldSync;
        ConsoleFullState snapshot;
        lock (_gate)
        {
            // D01 & D02: Consent grant/revocation MUST hold the exact same cross-process lock as experimental hardware writes!
            using var crossLock = ConsoleStateStore.TryAcquireCrossProcessLock(_stateFilePath);
            if (!crossLock.Acquired)
            {
                string lockErr = string.IsNullOrWhiteSpace(crossLock.ErrorDetail)
                    ? "其他进程正在执行硬件操作或更新配置，暂无法修改试验性兼容授权，请稍后重试。"
                    : crossLock.ErrorDetail;
                return (false, lockErr, _state);
            }

            ReconcileExternalDiskStateWithLock(crossLock.Handle!, forceRead: true);

            var currentTier = _state.Capabilities.CompatibilityTier;
            if (enable && currentTier == HardwareCompatibilityTier.Blocked)
                return (false, "当前电脑不支持开启试验性兼容模式", _state);

            if (enable && currentTier == HardwareCompatibilityTier.Verified)
                return (true, "当前电脑已通过官方机型验证", _state);

            var existingConsent = ConsoleStateStore.TryReadExperimentalConsentWithLock(crossLock.Handle!);
            long existingAuthRev = existingConsent.Status == ExperimentalConsentReadStatus.Valid && existingConsent.Record is not null
                ? existingConsent.Record.Revision
                : 0;
            var existingPrimary = ConsoleStateStore.TryReadPrimarySnapshotWithLock(crossLock.Handle!, out _);
            long existingPrimaryRev = existingPrimary?.Preferences.ExperimentalConsentRevision ?? 0;

            var prevState = _state;
            bool wasBlocked = IsHardwareWriteBlocked;
            string nextFingerprint = enable ? _state.Capabilities.CompatibilityFingerprint : "";
            long nextRevision = Math.Max(Math.Max(_state.Preferences.ExperimentalConsentRevision, existingAuthRev), existingPrimaryRev) + 1;
            var nextPrefs = _state.Preferences with
            {
                ExperimentalCompatibilityFingerprint = nextFingerprint,
                ExperimentalConsentRevision = nextRevision
            };
            var nextCaps = _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: nextFingerprint);
            var consentRecord = new ExperimentalConsentRecord
            {
                Enabled = enable,
                HardwareFingerprint = nextFingerprint,
                Revision = nextRevision,
                UpdatedAtUtc = DateTime.UtcNow
            };

            _state = _state with
            {
                Capabilities = nextCaps,
                Preferences = nextPrefs
            };

            if (enable)
            {
                if (!SaveStateWithLock(
                    crossLock.Handle!,
                    out string saveError,
                    isExplicitUserWrite: true,
                    allowClearExperimentalConsent: false,
                    syncAuthoritativeRevocation: false,
                    mergeOntoDisk: disk => disk with
                    {
                        Preferences = disk.Preferences with
                        {
                            ExperimentalCompatibilityFingerprint = nextFingerprint,
                            ExperimentalConsentRevision = Math.Max(disk.Preferences.ExperimentalConsentRevision + 1, nextRevision)
                        }
                    }))
                {
                    _state = prevState;
                    string errMsg = string.IsNullOrWhiteSpace(saveError)
                        ? "无法保存试验性兼容模式配置，请检查 %ProgramData%\\MechrevoConsole\\config 目录写入权限。"
                        : saveError;
                    return (false, errMsg, _state);
                }

                var committedRecord = consentRecord with { Revision = _state.Preferences.ExperimentalConsentRevision };
                if (!ConsoleStateStore.TryWriteExperimentalConsentWithLock(crossLock.Handle!, committedRecord, out string consentError))
                {
                    _state = prevState;
                    SaveStateWithLock(
                        crossLock.Handle!,
                        out _,
                        isExplicitUserWrite: true,
                        allowClearExperimentalConsent: true,
                        syncAuthoritativeRevocation: false,
                        mergeOntoDisk: disk => disk with
                        {
                            Preferences = disk.Preferences with
                            {
                                ExperimentalCompatibilityFingerprint = prevState.Preferences.ExperimentalCompatibilityFingerprint,
                                ExperimentalConsentRevision = prevState.Preferences.ExperimentalConsentRevision
                            }
                        });
                    return (false, consentError, _state);
                }
            }

            if (!enable)
            {
                // Persist authoritative revocation FIRST so no process can ever execute a write under old consent!
                if (!ConsoleStateStore.TryWriteExperimentalConsentWithLock(crossLock.Handle!, consentRecord, out string consentError))
                {
                    _state = prevState;
                    return (false, consentError, _state);
                }

                SaveStateWithLock(
                    crossLock.Handle!,
                    out _,
                    isExplicitUserWrite: true,
                    allowClearExperimentalConsent: true,
                    syncAuthoritativeRevocation: false,
                    mergeOntoDisk: disk => disk with
                    {
                        Preferences = disk.Preferences with
                        {
                            ExperimentalCompatibilityFingerprint = "",
                            ExperimentalConsentRevision = Math.Max(disk.Preferences.ExperimentalConsentRevision + 1, nextRevision)
                        }
                    });

                // Keep authoritative consent revision >= mirror revision if disk happened to advance it
                if (_state.Preferences.ExperimentalConsentRevision > consentRecord.Revision)
                {
                    ConsoleStateStore.TryWriteExperimentalConsentWithLock(
                        crossLock.Handle!,
                        consentRecord with { Revision = _state.Preferences.ExperimentalConsentRevision },
                        out _);
                }
            }

            _experimentalConsentUnverified = false;
            CaptureStateFileFingerprintLocked();
            HandleCompatibilityTransitionLocked(wasBlocked, crossLock.Handle);
            shouldSync = enable && nextCaps.IsHardwareCompatible;
            snapshot = _state;
        }

        if (shouldSync)
            return (true, "已开启试验性兼容模式", SyncFromHardware());

        return (true, "已关闭试验性兼容模式并恢复锁定保护", snapshot);
    }

    private bool VerifyAuthoritativeExperimentalConsentWithLock(
        CrossProcessLockHandle lockHandle,
        bool requirePrimaryReadable)
    {
        var consentRead = ConsoleStateStore.TryReadExperimentalConsentWithLock(lockHandle);
        if (consentRead.Status is ExperimentalConsentReadStatus.LockedOrUnreadable
            or ExperimentalConsentReadStatus.LockUnavailable
            or ExperimentalConsentReadStatus.Corrupt)
        {
            InvalidateUnverifiedExperimentalConsentLocked();
            return false;
        }
        if (consentRead.Status == ExperimentalConsentReadStatus.NotFound ||
            consentRead.Record is not { Enabled: true } authRec ||
            string.IsNullOrWhiteSpace(authRec.HardwareFingerprint))
        {
            long revokedRev = consentRead.Record?.Revision ?? _state.Preferences.ExperimentalConsentRevision;
            bool wasBlocked = IsHardwareWriteBlocked;
            _experimentalConsentUnverified = false;
            if (_state.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalUnlocked ||
                !string.IsNullOrWhiteSpace(_state.Preferences.ExperimentalCompatibilityFingerprint) ||
                revokedRev > _state.Preferences.ExperimentalConsentRevision)
            {
                var lockedCaps = _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: "");
                _state = _state with
                {
                    Capabilities = lockedCaps,
                    Preferences = _state.Preferences with
                    {
                        ExperimentalCompatibilityFingerprint = "",
                        ExperimentalConsentRevision = Math.Max(_state.Preferences.ExperimentalConsentRevision, revokedRev)
                    }
                };
                HandleCompatibilityTransitionLocked(wasBlocked);
            }
            return false;
        }
        if (requirePrimaryReadable && File.Exists(_stateFilePath))
        {
            _ = ConsoleStateStore.TryReadPrimarySnapshotWithLock(lockHandle, out bool primaryLocked);
            if (primaryLocked)
            {
                InvalidateUnverifiedExperimentalConsentLocked();
                return false;
            }
        }
        string currentFp = _state.Capabilities.CompatibilityFingerprint;
        if (string.IsNullOrWhiteSpace(currentFp) ||
            !string.Equals(authRec.HardwareFingerprint, currentFp, StringComparison.OrdinalIgnoreCase))
        {
            InvalidateUnverifiedExperimentalConsentLocked();
            return false;
        }
        return !IsHardwareWriteBlocked;
    }

    private void InvalidateUnverifiedExperimentalConsentLocked()
    {
        if (!_enforceCompatibilityGate ||
            _state.Capabilities.CompatibilityTier == HardwareCompatibilityTier.Verified)
        {
            return;
        }

        bool wasBlocked = IsHardwareWriteBlocked;
        _experimentalConsentUnverified = true;
        if (_state.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalUnlocked ||
            !string.IsNullOrWhiteSpace(_state.Preferences.ExperimentalCompatibilityFingerprint))
        {
            var lockedCaps = _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: "");
            _state = _state with
            {
                Capabilities = lockedCaps,
                Preferences = _state.Preferences with
                {
                    ExperimentalCompatibilityFingerprint = ""
                }
            };
        }
        HandleCompatibilityTransitionLocked(wasBlocked);
    }

    private void ReconcileExternalDiskStateLocked(bool forceRead = false, bool requirePrimaryReadableForExperimental = true)
    {
        string consentPath = ConsoleStateStore.GetExperimentalConsentPath(_stateFilePath);
        if (!forceRead && !_experimentalConsentUnverified)
        {
            bool primaryExists = File.Exists(_stateFilePath);
            ulong pHash = 0;
            long pLen = -1;
            bool primaryFpOk = !primaryExists || ConsoleStateStore.TryComputeFileFingerprint(_stateFilePath, out pHash, out pLen);
            ulong curPrimaryHash = primaryExists && primaryFpOk ? pHash : 0;
            long curPrimaryLen = primaryExists && primaryFpOk ? pLen : -1;

            bool consentExists = File.Exists(consentPath);
            ulong cHash = 0;
            long cLen = -1;
            bool consentFpOk = !consentExists || ConsoleStateStore.TryComputeFileFingerprint(consentPath, out cHash, out cLen);
            ulong curConsentHash = consentExists && consentFpOk ? cHash : 0;
            long curConsentLen = consentExists && consentFpOk ? cLen : -1;

            if (primaryFpOk && consentFpOk &&
                _hasStateFileFingerprint &&
                _hasConsentFileFingerprint &&
                primaryExists == _stateFileExisted &&
                curPrimaryHash == _lastStateFileHash &&
                curPrimaryLen == _lastStateFileLength &&
                consentExists == _consentFileExisted &&
                curConsentHash == _lastConsentFileHash &&
                curConsentLen == _lastConsentFileLength)
            {
                return;
            }
        }

        using var crossLock = ConsoleStateStore.TryAcquireCrossProcessLock(_stateFilePath);
        if (!crossLock.Acquired)
        {
            InvalidateUnverifiedExperimentalConsentLocked();
            return;
        }

        ReconcileExternalDiskStateWithLock(
            crossLock.Handle!,
            forceRead: true,
            requirePrimaryReadableForExperimental: requirePrimaryReadableForExperimental);
    }

    private void ReconcileExternalDiskStateWithLock(
        CrossProcessLockHandle lockHandle,
        bool forceRead = true,
        bool requirePrimaryReadableForExperimental = false)
    {
        var consentRead = ConsoleStateStore.TryReadExperimentalConsentWithLock(lockHandle);
        var diskState = ConsoleStateStore.TryReadPrimarySnapshotWithLock(lockHandle, out bool primaryLocked);
        if (forceRead)
            CaptureStateFileFingerprintLocked();

        var nextPrefs = _state.Preferences;
        bool fpChanged = false;
        bool isExperimentalMachine =
            _enforceCompatibilityGate &&
            _state.Capabilities.CompatibilityTier != HardwareCompatibilityTier.Verified;

        if (isExperimentalMachine)
        {
            if (consentRead.Status is ExperimentalConsentReadStatus.LockedOrUnreadable or ExperimentalConsentReadStatus.LockUnavailable)
            {
                InvalidateUnverifiedExperimentalConsentLocked();
                nextPrefs = _state.Preferences;
            }
            if (consentRead.Status is ExperimentalConsentReadStatus.NotFound or ExperimentalConsentReadStatus.Corrupt)
            {
                _experimentalConsentUnverified = consentRead.Status == ExperimentalConsentReadStatus.Corrupt;
                if (!string.IsNullOrWhiteSpace(nextPrefs.ExperimentalCompatibilityFingerprint) ||
                    _state.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalUnlocked)
                {
                    nextPrefs = nextPrefs with { ExperimentalCompatibilityFingerprint = "" };
                    fpChanged = true;
                }
            }
            if (consentRead.Status == ExperimentalConsentReadStatus.Valid && consentRead.Record is { } authRec)
            {
                if (requirePrimaryReadableForExperimental && File.Exists(_stateFilePath) && primaryLocked)
                {
                    InvalidateUnverifiedExperimentalConsentLocked();
                    nextPrefs = _state.Preferences;
                }
                if (!requirePrimaryReadableForExperimental || !File.Exists(_stateFilePath) || !primaryLocked)
                {
                    _experimentalConsentUnverified = false;
                    string authFp = authRec.Enabled ? (authRec.HardwareFingerprint ?? "") : "";
                    if (!string.Equals(authFp, nextPrefs.ExperimentalCompatibilityFingerprint ?? "", StringComparison.OrdinalIgnoreCase))
                    {
                        fpChanged = true;
                    }
                    nextPrefs = nextPrefs with
                    {
                        ExperimentalCompatibilityFingerprint = authFp,
                        ExperimentalConsentRevision = authRec.Revision
                    };
                }
            }
        }

        if (diskState is not null)
        {
            // Reconcile out-of-band TaskbarBluetooth edits (e.g. TrayOsd hiding widget while service was offline).
            var diskTaskbar = (diskState.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
            long diskTaskbarRev = diskState.Preferences.TaskbarBluetoothRevision;
            long memTaskbarRev = nextPrefs.TaskbarBluetoothRevision;
            bool externalRawTaskbarEdit = diskTaskbarRev == memTaskbarRev && diskTaskbar != _lastObservedDiskTaskbarBluetooth;
            if (diskTaskbarRev > memTaskbarRev || externalRawTaskbarEdit)
            {
                long adoptedRev = diskTaskbarRev > memTaskbarRev ? diskTaskbarRev : memTaskbarRev + 1;
                nextPrefs = nextPrefs with
                {
                    TaskbarBluetooth = diskTaskbar,
                    TaskbarBluetoothRevision = adoptedRev
                };
                _lastObservedDiskTaskbarBluetooth = diskTaskbar;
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
        }

        bool needsTierResync =
            isExperimentalMachine &&
            !_experimentalConsentUnverified &&
            !string.IsNullOrWhiteSpace(nextPrefs.ExperimentalCompatibilityFingerprint) &&
            _state.Capabilities.CompatibilityTier != HardwareCompatibilityTier.ExperimentalUnlocked;

        if (nextPrefs == _state.Preferences && !fpChanged && !needsTierResync)
            return;

        bool wasBlocked = IsHardwareWriteBlocked;
        bool reprobeCaps = fpChanged || needsTierResync;
        var nextCaps = reprobeCaps
            ? _telemetry.ProbeCapabilities(_uefi, acceptedExperimentalFingerprint: nextPrefs.ExperimentalCompatibilityFingerprint)
            : _state.Capabilities;
        _state = _state with
        {
            Capabilities = nextCaps,
            Preferences = nextPrefs
        };
        if (reprobeCaps)
            HandleCompatibilityTransitionLocked(wasBlocked, lockHandle);
    }

    private void CaptureStateFileFingerprintLocked()
    {
        bool primaryExists = File.Exists(_stateFilePath);
        if (!primaryExists)
        {
            _hasStateFileFingerprint = true;
            _stateFileExisted = false;
            _lastStateFileHash = 0;
            _lastStateFileLength = -1;
        }
        if (primaryExists && ConsoleStateStore.TryComputeFileFingerprint(_stateFilePath, out ulong hash, out long length))
        {
            _hasStateFileFingerprint = true;
            _stateFileExisted = true;
            _lastStateFileHash = hash;
            _lastStateFileLength = length;
        }
        if (primaryExists && !ConsoleStateStore.TryComputeFileFingerprint(_stateFilePath, out _, out _))
        {
            _hasStateFileFingerprint = false;
            _stateFileExisted = true;
            _lastStateFileHash = 0;
            _lastStateFileLength = -1;
        }

        string consentPath = ConsoleStateStore.GetExperimentalConsentPath(_stateFilePath);
        bool consentExists = File.Exists(consentPath);
        if (!consentExists)
        {
            _hasConsentFileFingerprint = true;
            _consentFileExisted = false;
            _lastConsentFileHash = 0;
            _lastConsentFileLength = -1;
            return;
        }
        if (ConsoleStateStore.TryComputeFileFingerprint(consentPath, out ulong cHash, out long cLen))
        {
            _hasConsentFileFingerprint = true;
            _consentFileExisted = true;
            _lastConsentFileHash = cHash;
            _lastConsentFileLength = cLen;
            return;
        }
        _hasConsentFileFingerprint = false;
        _consentFileExisted = true;
        _lastConsentFileHash = 0;
        _lastConsentFileLength = -1;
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

    private void HandleCompatibilityTransitionLocked(bool wasBlocked, CrossProcessLockHandle? existingLock = null)
    {
        bool nowBlocked = IsHardwareWriteBlocked;
        if (wasBlocked && !nowBlocked)
        {
            RunBootGuardrails(existingLock);
            if (_wmiScanWatcher is null)
                TryStartWmiScanCodeWatcher();
            return;
        }
        if (!wasBlocked && nowBlocked)
        {
            _rgb.StopManualCycle();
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

    public ConsoleFullState UpdateAppBindings(AppBindingConfig config) =>
        UpdateAppBindingsDetailed(config).State;

    public (bool Success, string Message, ConsoleFullState State) UpdateAppBindingsDetailed(AppBindingConfig config)
    {
        lock (_gate)
        {
            ReconcileExternalDiskStateLocked(forceRead: true);
            _state = _state with { AppBinding = config };
            if (!SaveState(
                out string saveError,
                isExplicitUserWrite: true,
                allowEmptyAppBindingsOverwrite: true,
                mergeOntoDisk: disk => disk with { AppBinding = config }))
                return (false, FormatSessionOnlySaveFailure("应用绑定仅本次已生效", saveError), _state);
            return (true, "应用绑定已保存", _state);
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
                    ReconcileExternalDiskStateLocked();
                    _state = _state with { General = _state.General with { WinKeyLocked = code == 64, WinKeyStatus = HardwareItemStatus.Available } };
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
                    ReconcileExternalDiskStateLocked();
                    _state = _state with { General = _state.General with { TouchpadEnabled = code == 4, TouchpadStatus = HardwareItemStatus.Available } };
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
                    ReconcileExternalDiskStateLocked();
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
                    ReconcileExternalDiskStateLocked();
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
                    ReconcileExternalDiskStateLocked();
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
                    if (!TryBeginHardwareWriteLocked("合盖背光休眠", out var crossLock, out _)) break;
                    using (crossLock)
                    {
                        if (_state.Preferences.SleepAutoOffBacklightEnabled)
                            _rgb.SetTemporarySleepOff(code == 195);
                    }
                }
                break;
        }
    }

    private static string FormatSessionOnlySaveFailure(string appliedLabel, string saveError)
    {
        string detail = string.IsNullOrWhiteSpace(saveError) ? "配置文件无法写入" : saveError;
        return $"{appliedLabel}，但配置未保存（重启后无法保留）：{detail}";
    }

    private bool SaveStateWithOptionalLock(
        CrossProcessLockHandle? heldLock,
        out string errorDetail,
        bool isExplicitUserWrite = false,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false,
        Func<ConsoleFullState, ConsoleFullState>? mergeOntoDisk = null)
    {
        if (heldLock is { IsHeld: true })
        {
            return SaveStateWithLock(
                heldLock,
                out errorDetail,
                isExplicitUserWrite,
                allowEmptyAppBindingsOverwrite,
                allowClearExperimentalConsent,
                syncAuthoritativeRevocation: true,
                mergeOntoDisk);
        }
        return SaveState(
            out errorDetail,
            isExplicitUserWrite,
            allowEmptyAppBindingsOverwrite,
            allowClearExperimentalConsent,
            mergeOntoDisk);
    }

    private bool SaveStateWithLock(
        CrossProcessLockHandle heldLock,
        out string errorDetail,
        bool isExplicitUserWrite = false,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false,
        bool syncAuthoritativeRevocation = true,
        Func<ConsoleFullState, ConsoleFullState>? mergeOntoDisk = null)
    {
        errorDetail = "";
        if (_suppressAutoSaveDueToCorruptLoad && !isExplicitUserWrite)
            return false;

        if (isExplicitUserWrite)
            _suppressAutoSaveDueToCorruptLoad = false;

        bool ok = ConsoleStateStore.TrySaveAtomicWithLock(
            heldLock,
            _state,
            out errorDetail,
            out var effectiveState,
            allowEmptyAppBindingsOverwrite: allowEmptyAppBindingsOverwrite,
            allowClearExperimentalConsent: allowClearExperimentalConsent,
            mergeOntoDisk: mergeOntoDisk,
            syncAuthoritativeRevocation: syncAuthoritativeRevocation);
        if (!ok)
            return false;

        ApplySavedEffectiveStateLocked(effectiveState);
        return true;
    }

    private bool SaveState(
        out string errorDetail,
        bool isExplicitUserWrite = false,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false,
        Func<ConsoleFullState, ConsoleFullState>? mergeOntoDisk = null)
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
            out var effectiveState,
            allowEmptyAppBindingsOverwrite: allowEmptyAppBindingsOverwrite,
            allowClearExperimentalConsent: allowClearExperimentalConsent,
            mergeOntoDisk: mergeOntoDisk);
        if (!ok)
            return false;

        ApplySavedEffectiveStateLocked(effectiveState);
        return true;
    }

    private void ApplySavedEffectiveStateLocked(ConsoleFullState effectiveState)
    {
        if (effectiveState != _state)
        {
            var mergedGeneral = _state.General with
            {
                OsdEnabled = effectiveState.General.OsdEnabled,
                KeyboardSleepMinutes = effectiveState.General.KeyboardSleepMinutes,
                WifiEnabled = effectiveState.General.WifiEnabled,
                BluetoothEnabled = effectiveState.General.BluetoothEnabled
            };
            // D02: console-state.json holds only a non-authoritative mirror of experimental consent.
            // Saving ordinary settings MUST NEVER adopt the mirror fingerprint/revision, re-evaluate
            // hardware compatibility capabilities, or enter boot-recovery hardware writes.
            var mergedPrefs = effectiveState.Preferences with
            {
                ExperimentalCompatibilityFingerprint = _state.Preferences.ExperimentalCompatibilityFingerprint,
                ExperimentalConsentRevision = _state.Preferences.ExperimentalConsentRevision
            };
            _state = _state with
            {
                General = mergedGeneral,
                Preferences = mergedPrefs,
                AppBinding = effectiveState.AppBinding
            };
        }

        _lastObservedDiskTaskbarBluetooth = (_state.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
        CaptureStateFileFingerprintLocked();
    }

    private bool SaveState(
        bool isExplicitUserWrite = false,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false,
        Func<ConsoleFullState, ConsoleFullState>? mergeOntoDisk = null) =>
        SaveState(out _, isExplicitUserWrite, allowEmptyAppBindingsOverwrite, allowClearExperimentalConsent, mergeOntoDisk);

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

public enum TaskbarPatchPersistenceOutcome
{
    AppliedByService = 0,
    RejectedByService = 1,
    TimedOutReconciled = 2,
    AppliedOfflineToDisk = 3,
    OfflineWriteFailed = 4
}

public readonly record struct TaskbarPatchPersistenceResult(
    TaskbarPatchPersistenceOutcome Outcome,
    ConsoleFullState? AuthoritativeState,
    string Message = "");

public static class TaskbarBluetoothPersistence
{
    /// <summary>
    /// D06 persistence boundary for TrayOsd / IPC clients:
    /// - Sends narrow field-level TaskbarBluetoothPatch via IPC first when online.
    /// - On service business rejection (e.g. revision conflict), refreshes from service state and NEVER falls back to offline disk write.
    /// - On pipe-connected timeout, reconciles live state instead of blindly retrying or overwriting disk.
    /// - Only writes field-level atomic patch directly to disk when service is confirmed unreachable (!PipeConnected) or offlineOnly is true.
    /// </summary>
    public static async Task<TaskbarPatchPersistenceResult> PersistPatchAsync(
        TaskbarBluetoothSettingsPatch taskbarPatch,
        string stateFilePath,
        bool offlineOnly,
        Func<AppPreferencesPatch, Task<IpcCallResult>> sendPatchAsync,
        Func<Task<IpcCallResult>> queryStateAsync,
        long? expectedRevision = null)
    {
        if (!offlineOnly)
        {
            var patch = new AppPreferencesPatch
            {
                TaskbarBluetoothPatch = taskbarPatch,
                ExpectedTaskbarBluetoothRevision = expectedRevision
            };
            var call = await sendPatchAsync(patch).ConfigureAwait(false);
            if (call.Response is { Success: true })
            {
                var svcState = TryDeserializeState(call.Response.PayloadJson);
                return new TaskbarPatchPersistenceResult(TaskbarPatchPersistenceOutcome.AppliedByService, svcState);
            }
            if (call.Response is { Success: false })
            {
                var svcState = TryDeserializeState(call.Response.PayloadJson)
                               ?? ConsoleStateStore.TryReadPrimarySnapshotLocked(stateFilePath);
                return new TaskbarPatchPersistenceResult(
                    TaskbarPatchPersistenceOutcome.RejectedByService,
                    svcState,
                    call.Response.Error ?? "后台服务拒绝了任务栏外设电量更新。");
            }
            if (call.PipeConnected)
            {
                var probe = await queryStateAsync().ConfigureAwait(false);
                var reconciled = probe.Response is { Success: true }
                    ? TryDeserializeState(probe.Response.PayloadJson)
                    : null;
                reconciled ??= ConsoleStateStore.TryReadPrimarySnapshotLocked(stateFilePath);
                return new TaskbarPatchPersistenceResult(
                    TaskbarPatchPersistenceOutcome.TimedOutReconciled,
                    reconciled,
                    "后台服务响应超时，已核对最新状态。");
            }
        }

        ConsoleFullState? written = null;
        bool updated = await Task.Run(() => ConsoleStateStore.TryUpdateAtomic(
            stateFilePath,
            existing =>
            {
                var curPrefs = existing.Preferences ?? new AppPreferences();
                var curTb = (curPrefs.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
                var mergedTb = taskbarPatch.ApplyTo(curTb);
                long nextRev = mergedTb != curTb
                    ? curPrefs.TaskbarBluetoothRevision + 1
                    : curPrefs.TaskbarBluetoothRevision;
                return existing with
                {
                    Preferences = curPrefs with
                    {
                        TaskbarBluetooth = mergedTb,
                        TaskbarBluetoothRevision = nextRev
                    }
                };
            },
            out written)).ConfigureAwait(false);

        if (updated && written is not null)
            return new TaskbarPatchPersistenceResult(TaskbarPatchPersistenceOutcome.AppliedOfflineToDisk, written);

        return new TaskbarPatchPersistenceResult(
            TaskbarPatchPersistenceOutcome.OfflineWriteFailed,
            ConsoleStateStore.TryReadPrimarySnapshotLocked(stateFilePath),
            "离线写入任务栏外设电量配置失败。");
    }

    private static ConsoleFullState? TryDeserializeState(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try { return JsonSerializer.Deserialize<ConsoleFullState>(payloadJson); }
        catch { return null; }
    }
}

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
