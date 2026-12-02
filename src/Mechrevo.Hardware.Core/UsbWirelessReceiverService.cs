using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Mechrevo.Contracts;
using Microsoft.Win32.SafeHandles;
using Windows.Gaming.Input;

namespace Mechrevo.Hardware.Core;

/// <summary>
/// Session-1 Non-Blocking USB Wireless Receiver Observer (ADR-0011):
/// - Stage 1 (L1): Fast Win32 CfgMgr32 PnP + SetupAPI/HidD metadata-only enumeration (&lt;25ms, zero writes).
///   Discovers all plugged-in wireless receivers (2.4G / 5.8G / NearLink / Bolt / Generic), reads standard
///   PnP / HID Power Page (0x84/0x85/0x06:0x20) battery when present, and catalogs external USB HID candidates
///   for manual opt-in/ignore overrides.
/// - Stage 2 (L2): Allowlisted, shared-handle, overlapped-timeout protocol enrichment across 12 verified
///   open-source protocol families (Logitech HID++ 2.0, Razer 90B, Compx 17B, ASUS ROG, Corsair Bragi/VOID,
///   SteelSeries, HyperX, Rapoo passive, Glorious passive, Zowie, Endgame Gear, verified keyboards, Xbox/Sony),
///   with automatic circuit-breaker fallback to honest L1 ReceiverPresent on contention or error.
/// </summary>
public sealed partial class UsbWirelessReceiverService
{
    public sealed record XboxBluetoothBatteryHint(
        ushort ProductId,
        int? BatteryPercent,
        bool IsCharging,
        string SourceTag);

    public sealed record UsbDiscoveryResult(
        List<BluetoothDeviceSnapshot> Devices,
        List<ExternalUsbDeviceCandidate> ExternalCandidates,
        int PhysicalReceiverCount,
        BluetoothChannelDiagnostic Diagnostic,
        bool HasPhysicalXboxWirelessAdapter = false,
        bool HasActiveXboxAdapterChildren = false,
        List<XboxBluetoothBatteryHint>? XboxBluetoothBatteryHints = null);

    private sealed record XboxAdapterTopology(
        bool HasAdapter,
        ushort AdapterPid,
        string AdapterName,
        HashSet<ushort> ActiveChildPids,
        ushort PrimaryGamepadChildPid)
    {
        public bool HasActiveChildren => ActiveChildPids.Count > 0;
    }

    private sealed record HidEndpointInfo(
        string DevicePath,
        ushort VendorId,
        ushort ProductId,
        ushort VersionNumber,
        ushort UsagePage,
        ushort Usage,
        ushort InputReportByteLength,
        ushort OutputReportByteLength,
        ushort FeatureReportByteLength,
        string ProductString,
        string ManufacturerString,
        string SerialNumber,
        bool HasStandardBatteryUsage,
        byte StandardBatteryReportId,
        ushort StandardBatteryUsagePage,
        ushort StandardBatteryUsage);

    private sealed class ReceiverBucket
    {
        public string BucketKey { get; init; } = "";
        public string HardwareKey { get; init; } = "";
        public ushort VendorId { get; init; }
        public ushort ProductId { get; init; }
        public string? ContainerId { get; set; }
        public List<string> InstanceIds { get; } = new();
        public List<string> Names { get; } = new();
        public List<string> BusDescs { get; } = new();
        public List<string> Manufacturers { get; } = new();
        public List<string> ServiceHints { get; } = new();
        public int? PnpBatteryPercent { get; set; }
        public bool? PnpIsCharging { get; set; }
        public List<HidEndpointInfo> Endpoints { get; } = new();
    }

    private static readonly WirelessProtocolDecoders.ProtocolCircuitBreaker _circuitBreaker = new(failureThreshold: 3, cooldown: TimeSpan.FromMinutes(5));
    private static readonly Dictionary<string, string> _lastKnownSlotNames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly byte _logitechSwId = ResolveProcessLogitechSoftwareId();

    private static byte ResolveProcessLogitechSoftwareId()
    {
        string processName = "";
        try { processName = Process.GetCurrentProcess().ProcessName; } catch { }
        return WirelessProtocolDecoders.SelectLogitechSoftwareId(Environment.ProcessId, processName);
    }

    /// <summary>
    /// Partitions Stage 1 USB receivers for event-driven incremental refreshes (ADR-0012+):
    /// newly arrived, offline, or battery-missing receivers are probed immediately, while
    /// already-healthy L2 receivers recently confirmed online are carried forward without
    /// redundant HID probing until the regular periodic deep poll or manual refresh.
    /// </summary>
    public static (List<BluetoothDeviceSnapshot> ToProbe, List<BluetoothDeviceSnapshot> CarriedForward)
        PartitionUsbReceiversForIncrementalProbe(
            IReadOnlyList<BluetoothDeviceSnapshot> freshUsbDevices,
            IReadOnlyList<BluetoothDeviceSnapshot>? priorDevices,
            bool forceFullProbe,
            DateTime? nowLocal = null,
            TimeSpan? healthyCarryWindow = null)
    {
        if (forceFullProbe || priorDevices is null || priorDevices.Count == 0)
            return (freshUsbDevices.ToList(), new List<BluetoothDeviceSnapshot>());

        DateTime now = nowLocal ?? DateTime.Now;
        TimeSpan window = healthyCarryWindow ?? TimeSpan.FromSeconds(35);
        var priorUsb = priorDevices.Where(d => d.IsUsbWireless).ToList();
        if (priorUsb.Count == 0)
            return (freshUsbDevices.ToList(), new List<BluetoothDeviceSnapshot>());

        var toProbe = new List<BluetoothDeviceSnapshot>(freshUsbDevices.Count);
        var carriedForward = new List<BluetoothDeviceSnapshot>();

        foreach (var fresh in freshUsbDevices)
        {
            if (BluetoothDeviceService.IsLiveXboxWirelessId(fresh.Id))
            {
                toProbe.Add(fresh);
                continue;
            }

            var priorForReceiver = FindPriorEnrichedForReceiver(fresh.Id, priorUsb);
            bool hasFreshHealthyL2 =
                priorForReceiver.Count > 0 &&
                !priorForReceiver.Any(p => p.EffectiveConnectionState == WirelessConnectionState.Offline) &&
                priorForReceiver.Any(p =>
                    p.EffectiveConnectionState == WirelessConnectionState.Connected &&
                    p.BatteryPercent.HasValue &&
                    p.LastConnectedLocal.HasValue &&
                    (now - p.LastConnectedLocal.Value) <= window &&
                    (now - p.LastConnectedLocal.Value) >= TimeSpan.FromSeconds(-5));

            if (hasFreshHealthyL2)
            {
                carriedForward.AddRange(priorForReceiver);
                continue;
            }

            toProbe.Add(fresh);
        }

        return (toProbe, carriedForward);
    }

    private static List<BluetoothDeviceSnapshot> FindPriorEnrichedForReceiver(
        string receiverId,
        IReadOnlyList<BluetoothDeviceSnapshot>? priorUsbDevices)
    {
        if (priorUsbDevices is null || priorUsbDevices.Count == 0)
            return new List<BluetoothDeviceSnapshot>();

        string slotPrefix = receiverId + ":slot";
        return priorUsbDevices
            .Where(p =>
                p.IsUsbWireless &&
                (p.Id.Equals(receiverId, StringComparison.OrdinalIgnoreCase) ||
                 p.Id.StartsWith(slotPrefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static bool RequiresCrossProcessHidLock(UsbWirelessProtocolKind protocol) =>
        protocol is not (UsbWirelessProtocolKind.NoneL1Only or
            UsbWirelessProtocolKind.XboxXInput or
            UsbWirelessProtocolKind.RapooPassive07 or
            UsbWirelessProtocolKind.GloriousPassive06 or
            UsbWirelessProtocolKind.SonyDualShock4 or
            UsbWirelessProtocolKind.SonyDualSense);

    private static bool TryEnterCrossProcessReceiverMutex(string hardwareKey, int timeoutMs, out Mutex? mutex)
    {
        mutex = null;
        string safeKey = hardwareKey.Replace('\\', '_').Replace('/', '_');
        var m = new Mutex(false, $@"Local\MechrevoConsole.UsbHidL2.{safeKey}");
        try
        {
            bool acquired = m.WaitOne(timeoutMs);
            if (!acquired)
            {
                m.Dispose();
                return false;
            }
            mutex = m;
            return true;
        }
        catch (AbandonedMutexException)
        {
            // Previous owner terminated unexpectedly; current thread now owns the mutex safely.
            mutex = m;
            return true;
        }
        catch
        {
            m.Dispose();
            return false;
        }
    }

    public UsbDiscoveryResult CaptureFastL1Snapshot(
        WirelessUsbOverrideSettings? overrides = null,
        CancellationToken ct = default)
    {
        const string channel = "Win32-USB-Wireless-L1";
        var sw = Stopwatch.StartNew();
        var normOverrides = (overrides ?? new WirelessUsbOverrideSettings()).Normalized();
        var includedSet = new HashSet<string>(normOverrides.IncludedHardwareKeys, StringComparer.OrdinalIgnoreCase);
        var ignoredSet = new HashSet<string>(normOverrides.IgnoredHardwareKeys, StringComparer.OrdinalIgnoreCase);

        var devices = new List<BluetoothDeviceSnapshot>();
        var candidates = new List<ExternalUsbDeviceCandidate>();
        var xboxBtHints = new List<XboxBluetoothBatteryHint>();
        int receiverCount = 0;
        var xboxTopology = new XboxAdapterTopology(false, 0, "Xbox Wireless Adapter", new HashSet<ushort>(), 0);

        try
        {
            // Trigger WinRT WGI enumeration before HID/PnP traversal (~200ms) so cold-start initialization completes in parallel.
            WarmUpWgiRawGameControllersSafe();

            var hidEndpoints = EnumerateHidEndpointsSafe(ct);
            var buckets = DiscoverExternalUsbBuckets(hidEndpoints, out xboxTopology, ct);

            foreach (var bucket in buckets)
            {
                if (ct.IsCancellationRequested) break;

                string primaryName = PickBestUsbName(bucket);
                string busDesc = bucket.BusDescs.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
                string manufacturer = PickBestManufacturer(bucket);

                if (WirelessProtocolDecoders.IsExcludedBuiltInOrVirtualDevice(bucket.HardwareKey, primaryName, manufacturer))
                    continue;

                bool hasStdHidBat = bucket.Endpoints.Any(e => e.HasStandardBatteryUsage);
                bool has17ByteCompx = bucket.Endpoints.Any(e =>
                    e.UsagePage >= 0xFF00 &&
                    e.InputReportByteLength == 17 &&
                    (e.OutputReportByteLength == 17 || e.FeatureReportByteLength == 17));
                bool has64ByteVendor = bucket.Endpoints.Any(e =>
                    e.UsagePage >= 0xFF00 &&
                    (e.OutputReportByteLength is 64 or 65 || e.FeatureReportByteLength is 64 or 65 || e.InputReportByteLength is 64 or 65));

                var category = ClassifyUsbPeripheralCategory(bucket, primaryName);
                bool isExternalPeripheral =
                    WirelessProtocolDecoders.TryGetExactProfile(bucket.VendorId, bucket.ProductId, out var exactProfile) ||
                    category is BluetoothDeviceCategory.Mouse or BluetoothDeviceCategory.Keyboard or BluetoothDeviceCategory.Gamepad or BluetoothDeviceCategory.Headphones or BluetoothDeviceCategory.Earbuds ||
                    WirelessProtocolDecoders.HasWirelessReceiverKeyword($"{primaryName} {busDesc}");

                if (!isExternalPeripheral)
                    continue;

                bool autoWireless = WirelessProtocolDecoders.IsAutoDetectedWirelessReceiver(
                    bucket.VendorId,
                    bucket.ProductId,
                    primaryName,
                    busDesc,
                    hasStdHidBat,
                    has17ByteCompx);

                bool manInc = includedSet.Contains(bucket.HardwareKey);
                bool manIgn = ignoredSet.Contains(bucket.HardwareKey);
                string diagDesc = BuildDiagnosticDescriptor(bucket);

                candidates.Add(new ExternalUsbDeviceCandidate
                {
                    HardwareKey = bucket.HardwareKey,
                    VendorId = bucket.VendorId,
                    ProductId = bucket.ProductId,
                    Name = primaryName,
                    Manufacturer = manufacturer,
                    Category = category,
                    CategoryLabel = BluetoothDeviceClassifier.GetCategoryLabel(category),
                    AutoDetectedAsWireless = autoWireless,
                    IsManuallyIncluded = manInc,
                    IsManuallyIgnored = manIgn,
                    DiagnosticSummary = diagDesc
                });

                bool includeAsWireless = (autoWireless && !manIgn) || manInc;
                if (!includeAsWireless)
                    continue;

                receiverCount++;

                var transport = WirelessProtocolDecoders.ClassifyUsbWirelessBand(bucket.VendorId, bucket.ProductId, primaryName, busDesc);
                var protocol = WirelessProtocolDecoders.ResolveProtocol(
                    bucket.VendorId,
                    bucket.ProductId,
                    primaryName,
                    category,
                    has17ByteCompx,
                    has64ByteVendor,
                    out _);

                int? l1Battery = bucket.PnpBatteryPercent;
                bool l1Charging = bucket.PnpIsCharging == true;
                string batSource = l1Battery.HasValue ? "USB-PnP" : "";

                if (!l1Battery.HasValue && hasStdHidBat)
                {
                    var stdBat = TryReadStandardHidBattery(bucket.Endpoints);
                    if (stdBat is { BatteryPercent: not null })
                    {
                        l1Battery = stdBat.BatteryPercent;
                        l1Charging = stdBat.IsCharging;
                        batSource = "HID-PowerPage";
                    }
                }

                // L1 honest state (ADR-0011): USB receiver present, remote peripheral RF state unverified until L2 confirms
                string displayName = exactProfile is not null && IsGenericUsbReceiverName(primaryName)
                    ? exactProfile.DefaultModelName
                    : primaryName;
                string modelName = !string.IsNullOrWhiteSpace(busDesc) && !IsGenericUsbReceiverName(busDesc)
                    ? busDesc
                    : displayName;
                if (string.IsNullOrWhiteSpace(manufacturer) && exactProfile is not null)
                    manufacturer = exactProfile.Brand;

                var caps = BuildUsbCapabilities(category, l1Battery.HasValue, transport);
                string stableId = !string.IsNullOrWhiteSpace(bucket.ContainerId)
                    ? $"usb:{bucket.HardwareKey}:{bucket.ContainerId}"
                    : $"usb:{bucket.HardwareKey}:{bucket.BucketKey}";

                devices.Add(new BluetoothDeviceSnapshot
                {
                    Id = stableId,
                    Name = displayName,
                    Category = category,
                    CategoryLabel = BluetoothDeviceClassifier.GetCategoryLabel(category),
                    Manufacturer = manufacturer,
                    ModelName = modelName,
                    Transport = transport,
                    TransportLabel = BluetoothDeviceClassifier.GetTransportLabel(transport),
                    IsConnected = false,
                    ConnectionState = WirelessConnectionState.ReceiverPresent,
                    IsPaired = true,
                    BatteryPercent = l1Battery,
                    LastKnownBatteryPercent = l1Battery,
                    IsCharging = l1Charging,
                    BatterySource = batSource,
                    DiscoverySources = new List<string> { channel },
                    FriendlyCapabilities = caps,
                    VendorId = bucket.VendorId,
                    ProductId = bucket.ProductId,
                    UsbHardwareKey = bucket.HardwareKey,
                    ReceiverName = displayName,
                    ProtocolFamily = WirelessProtocolDecoders.GetProtocolFamilyDisplayName(protocol),
                    DiagnosticDescriptor = diagDesc
                });
            }

            // Surface active Xbox Wireless Adapter controllers via modern WGI primary + XInput fallback (ADR-0012)
            EnrichOrAppendXboxWirelessControllers(devices, ref receiverCount, xboxTopology, xboxBtHints, ct);

            var sortedCandidates = candidates
                .GroupBy(c => c.HardwareKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(c => c.AutoDetectedAsWireless || c.IsManuallyIncluded)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new UsbDiscoveryResult(
                devices,
                sortedCandidates,
                receiverCount,
                new BluetoothChannelDiagnostic(channel, true, sw.ElapsedMilliseconds, devices.Count),
                xboxTopology.HasAdapter,
                xboxTopology.HasActiveChildren,
                xboxBtHints);
        }
        catch (Exception ex)
        {
            return new UsbDiscoveryResult(
                devices,
                candidates,
                receiverCount,
                new BluetoothChannelDiagnostic(channel, false, sw.ElapsedMilliseconds, devices.Count, $"{ex.GetType().Name}: {ex.Message}"),
                xboxTopology.HasAdapter,
                xboxTopology.HasActiveChildren,
                xboxBtHints);
        }
    }

    /// <summary>
    /// Stage 2 (L2): Safe, shared-handle, bounded-timeout vendor protocol enrichment for detected USB wireless receivers.
    /// Serializes active-write HID probes across Mechrevo.Console and Mechrevo.TrayOsd via per-receiver Named Mutex,
    /// supports event-driven incremental skipping of recently healthy receivers, and may replace 1 multi-slot receiver
    /// snapshot with N independent logical peripheral snapshots (ADR-0011 Q8).
    /// </summary>
    public async Task<List<BluetoothDeviceSnapshot>> EnrichUsbWirelessDevicesAsync(
        IReadOnlyList<BluetoothDeviceSnapshot> l1UsbDevices,
        CancellationToken ct = default,
        IReadOnlyList<BluetoothDeviceSnapshot>? priorDevices = null,
        bool forceFullProbe = true)
    {
        if (l1UsbDevices.Count == 0)
            return new List<BluetoothDeviceSnapshot>();

        return await Task.Run(() =>
        {
            var (devicesToProbe, carriedForward) = PartitionUsbReceiversForIncrementalProbe(
                l1UsbDevices,
                priorDevices,
                forceFullProbe);

            var results = new List<BluetoothDeviceSnapshot>(l1UsbDevices.Count);
            results.AddRange(carriedForward);

            if (devicesToProbe.Count == 0)
                return results;

            var hidEndpoints = EnumerateHidEndpointsSafe(ct);

            foreach (var dev in devicesToProbe)
            {
                if (ct.IsCancellationRequested)
                {
                    results.Add(dev);
                    continue;
                }

                if (BluetoothDeviceService.IsLiveXboxWirelessId(dev.Id))
                {
                    results.Add(dev);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(dev.UsbHardwareKey) || dev.VendorId == 0)
                {
                    results.Add(dev);
                    continue;
                }

                // Honor safety circuit breaker on repeated sharing violations / timeouts
                if (_circuitBreaker.IsTripped(dev.UsbHardwareKey))
                {
                    results.Add(dev with { ProtocolFamily = $"{dev.ProtocolFamily}（冲突退避 L1）" });
                    continue;
                }

                var matchingEndpoints = hidEndpoints
                    .Where(e => e.VendorId == dev.VendorId && e.ProductId == dev.ProductId)
                    .ToList();

                bool has17ByteCompx = matchingEndpoints.Any(e =>
                    e.UsagePage >= 0xFF00 &&
                    e.InputReportByteLength == 17 &&
                    (e.OutputReportByteLength == 17 || e.FeatureReportByteLength == 17));
                bool has64ByteVendor = matchingEndpoints.Any(e =>
                    e.UsagePage >= 0xFF00 &&
                    (e.OutputReportByteLength is 64 or 65 || e.FeatureReportByteLength is 64 or 65 || e.InputReportByteLength is 64 or 65));

                var protocol = WirelessProtocolDecoders.ResolveProtocol(
                    dev.VendorId,
                    dev.ProductId,
                    dev.Name,
                    dev.Category,
                    has17ByteCompx,
                    has64ByteVendor,
                    out byte protoHint);

                if (protocol == UsbWirelessProtocolKind.NoneL1Only || protocol == UsbWirelessProtocolKind.XboxXInput)
                {
                    results.Add(dev);
                    continue;
                }

                Mutex? crossProcLock = null;
                if (RequiresCrossProcessHidLock(protocol) &&
                    !TryEnterCrossProcessReceiverMutex(dev.UsbHardwareKey, timeoutMs: 900, out crossProcLock))
                {
                    // Another local Mechrevo process is actively probing this exact receiver:
                    // preserve prior Stage-2 snapshot cleanly without tripping the hardware circuit breaker.
                    var priorHeld = FindPriorEnrichedForReceiver(dev.Id, priorDevices);
                    if (priorHeld.Count > 0)
                        results.AddRange(priorHeld);
                    if (priorHeld.Count == 0)
                        results.Add(dev);
                    continue;
                }

                try
                {
                    if (protocol == UsbWirelessProtocolKind.LogitechHidpp20)
                    {
                        var logiDevices = ProbeLogitechHidpp20(dev, matchingEndpoints, protoHint, ct);
                        if (logiDevices is { Count: > 0 })
                        {
                            _circuitBreaker.RecordSuccess(dev.UsbHardwareKey);
                            results.AddRange(logiDevices);
                            continue;
                        }
                    }

                    if (protocol != UsbWirelessProtocolKind.LogitechHidpp20)
                    {
                        var enriched = ProbeSingleDeviceProtocol(dev, protocol, protoHint, matchingEndpoints, ct);
                        if (enriched is not null)
                        {
                            _circuitBreaker.RecordSuccess(dev.UsbHardwareKey);
                            results.Add(enriched);
                            continue;
                        }
                    }

                    results.Add(dev);
                }
                catch (UnauthorizedAccessException)
                {
                    _circuitBreaker.RecordFailure(dev.UsbHardwareKey);
                    results.Add(dev);
                }
                catch (IOException)
                {
                    _circuitBreaker.RecordFailure(dev.UsbHardwareKey);
                    results.Add(dev);
                }
                catch
                {
                    results.Add(dev);
                }
                finally
                {
                    if (crossProcLock is not null)
                    {
                        try { crossProcLock.ReleaseMutex(); } catch { }
                        crossProcLock.Dispose();
                    }
                }
            }

            return results;
        }, ct).ConfigureAwait(false);
    }

    // ==================== Logitech HID++ 2.0 Full Multi-Slot Implementation (Dual U:0001 Short + U:0002 Long) ====================

    private static List<BluetoothDeviceSnapshot>? ProbeLogitechHidpp20(
        BluetoothDeviceSnapshot receiverDev,
        List<HidEndpointInfo> endpoints,
        byte protoHint,
        CancellationToken ct)
    {
        // On Windows, Logitech receivers route 7-byte Short (0x10) replies to U:0001 and 20-byte Long (0x11)
        // replies to U:0002. Opening BOTH simultaneously guarantees zero dropped replies across all generations!
        var longEp = endpoints.FirstOrDefault(e => e.UsagePage == 0xFF00 && e.OutputReportByteLength >= 20 && e.InputReportByteLength >= 20);
        var shortEp = endpoints.FirstOrDefault(e => e.UsagePage == 0xFF00 && e.OutputReportByteLength >= 7 && e.InputReportByteLength >= 7 && e.DevicePath != longEp?.DevicePath);
        if (longEp is null && shortEp is null) return null;

        using var dual = LogitechHidppDualSession.TryOpen(shortEp, longEp);
        if (dual is null)
            throw new IOException("Logitech HID++ endpoints busy or inaccessible");

        byte swId = _logitechSwId; // Process-isolated software ID so Console / TrayOsd / G HUB never collide!
        bool useLong = dual.HasLong;

        // Step 1: Query receiver HID++ 1.0 pairing registers (0x83 0xB5) to discover paired slots, exact names & categories
        // even when a paired mouse/keyboard is currently powered off or in deep sleep!
        var pairedMeta = new Dictionary<byte, (string Name, BluetoothDeviceCategory Category)>();
        bool receiverSupportsB5 = false;
        if (protoHint != 0xFF && dual.HasShort)
        {
            for (byte slot = 0; slot < 6 && !ct.IsCancellationRequested; slot++)
            {
                var infoResp = Hidpp10RegRead(dual, 0x83, 0xB5, (byte)(0x20 + slot), timeoutMs: 140, out byte regErr);
                if (infoResp is not null && infoResp.Length >= 12)
                {
                    receiverSupportsB5 = true;
                    var slotCat = WirelessProtocolDecoders.MapLogitechPairingDeviceType(infoResp[11]);
                    string slotName = "";
                    var nameResp = Hidpp10RegRead(dual, 0x83, 0xB5, (byte)(0x40 + slot), timeoutMs: 140, out _);
                    if (nameResp is not null)
                        slotName = WirelessProtocolDecoders.ParseLogitechPairingName0xB5(nameResp) ?? "";

                    pairedMeta[(byte)(slot + 1)] = (slotName, slotCat);
                }
                else if (regErr == 0x09)
                {
                    // ERR_UNKNOWN_DEVICE -> receiver supports 0xB5 and this slot is empty!
                    receiverSupportsB5 = true;
                }
                else if (slot == 0 && regErr is 0x01 or 0x02 or 0x03)
                {
                    // Receiver does not support Unifying/LIGHTSPEED 0xB5 register (e.g. direct USB headset)
                    break;
                }
            }
        }

        byte[] indicesToProbe;
        if (protoHint == 0xFF)
            indicesToProbe = new byte[] { 0xFF, 0x01 };
        else if (receiverSupportsB5 && pairedMeta.Count > 0)
            indicesToProbe = pairedMeta.Keys.OrderBy(k => k).ToArray();
        else if (WirelessProtocolDecoders.TryGetExactProfile(receiverDev.VendorId, receiverDev.ProductId, out var prof) && prof.SupportsMultiSlot)
            indicesToProbe = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 };
        else
            indicesToProbe = new byte[] { 0x01, 0xFF };

        var found = new List<BluetoothDeviceSnapshot>();

        foreach (byte devIdx in indicesToProbe)
        {
            if (ct.IsCancellationRequested) break;

            pairedMeta.TryGetValue(devIdx, out var pMeta);
            string fallbackSlotName = !string.IsNullOrWhiteSpace(pMeta.Name) ? pMeta.Name : receiverDev.Name;
            var fallbackSlotCat = pMeta.Category != BluetoothDeviceCategory.Generic ? pMeta.Category : receiverDev.Category;

            // IRoot (FeatureIdx 0x00) Function 0x01 = GetProtocolVersion (pingByte = 0xAA)
            var pingReq = useLong
                ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, 0x00, 0x01, swId, 0x00, 0x00, 0xAA)
                : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, 0x00, 0x01, swId, 0x00, 0x00, 0xAA);

            var pingResp = HidppTransact(dual, pingReq, devIdx, expectedFeatureIdx: 0x00, expectedFuncId: 0x01, swId, timeoutMs: 220, out byte hidppErr);
            if (pingResp is null)
            {
                // Error 0x08 (ERR_RESOURCE_ERROR) or 0x09 on a confirmed paired slot -> peripheral is paired but OFF / deep sleep!
                if (pairedMeta.ContainsKey(devIdx) && hidppErr is 0x08 or 0x09 or 0x00)
                {
                    string slotKey = $"{receiverDev.Id}:slot{devIdx}";
                    string offlineName = !string.IsNullOrWhiteSpace(pMeta.Name)
                        ? pMeta.Name
                        : (_lastKnownSlotNames.TryGetValue(slotKey, out var cached) ? cached : fallbackSlotName);
                    _lastKnownSlotNames[slotKey] = offlineName;

                    var offCat = fallbackSlotCat != BluetoothDeviceCategory.Generic
                        ? fallbackSlotCat
                        : BluetoothDeviceClassifier.Classify(offlineName, null, null, null);
                    found.Add(receiverDev with
                    {
                        Id = slotKey,
                        Name = offlineName,
                        ModelName = offlineName,
                        Manufacturer = string.IsNullOrWhiteSpace(receiverDev.Manufacturer) ? "Logitech" : receiverDev.Manufacturer,
                        Category = offCat,
                        CategoryLabel = BluetoothDeviceClassifier.GetCategoryLabel(offCat),
                        IsConnected = false,
                        ConnectionState = WirelessConnectionState.Offline,
                        BatteryPercent = null,
                        IsCharging = false,
                        ReceiverName = receiverDev.Name,
                        ReceiverSlotIndex = devIdx == 0xFF ? null : devIdx,
                        ProtocolFamily = "Logitech HID++ 2.0",
                        DiscoverySources = AppendSource(receiverDev.DiscoverySources, "Logitech-HID++2.0")
                    });
                }
                continue;
            }

            // Resolve HID++ 2.0 feature indices dynamically via IRoot (0x0000) Function 0x00,
            // verifying uniqueness so cross-talked IRoot replies can never alias DeviceFwVersion (0x0003) as battery!
            byte idxName = HidppGetFeatureIndex(dual, useLong, devIdx, 0x0005, swId);
            byte idxFw = HidppGetFeatureIndex(dual, useLong, devIdx, 0x0003, swId);
            if (idxFw != 0 && idxFw == idxName)
            {
                dual.FlushQueues();
                idxFw = HidppGetFeatureIndex(dual, useLong, devIdx, 0x0003, swId);
                if (idxFw == idxName) idxFw = 0;
            }

            byte idxUnifiedBat = HidppGetFeatureIndex(dual, useLong, devIdx, 0x1004, swId);
            if (idxUnifiedBat != 0 && (idxUnifiedBat == idxName || idxUnifiedBat == idxFw))
            {
                dual.FlushQueues();
                idxUnifiedBat = HidppGetFeatureIndex(dual, useLong, devIdx, 0x1004, swId);
                if (idxUnifiedBat == idxName || idxUnifiedBat == idxFw) idxUnifiedBat = 0;
            }

            byte idxLegacyBat = idxUnifiedBat == 0 ? HidppGetFeatureIndex(dual, useLong, devIdx, 0x1000, swId) : (byte)0;
            if (idxLegacyBat != 0 && (idxLegacyBat == idxName || idxLegacyBat == idxFw))
            {
                dual.FlushQueues();
                idxLegacyBat = HidppGetFeatureIndex(dual, useLong, devIdx, 0x1000, swId);
                if (idxLegacyBat == idxName || idxLegacyBat == idxFw) idxLegacyBat = 0;
            }

            byte idxVoltBat = (idxUnifiedBat == 0 && idxLegacyBat == 0) ? HidppGetFeatureIndex(dual, useLong, devIdx, 0x1001, swId) : (byte)0;
            if (idxVoltBat != 0 && (idxVoltBat == idxName || idxVoltBat == idxFw))
            {
                dual.FlushQueues();
                idxVoltBat = HidppGetFeatureIndex(dual, useLong, devIdx, 0x1001, swId);
                if (idxVoltBat == idxName || idxVoltBat == idxFw) idxVoltBat = 0;
            }

            string realName = fallbackSlotName;
            var realCategory = fallbackSlotCat;
            if (idxName != 0)
            {
                var (queriedName, queriedType) = HidppReadDeviceNameAndType(dual, useLong, devIdx, idxName, swId);
                if (!string.IsNullOrWhiteSpace(queriedName))
                    realName = queriedName;
                if (queriedType.HasValue)
                {
                    var mappedCat = WirelessProtocolDecoders.MapLogitechDeviceType(queriedType.Value);
                    if (mappedCat != BluetoothDeviceCategory.Generic)
                        realCategory = mappedCat;
                }
            }

            if (realCategory == BluetoothDeviceCategory.Generic)
                realCategory = BluetoothDeviceClassifier.Classify(realName, null, null, null);

            string fwVersion = idxFw != 0 ? HidppReadFirmwareVersion(dual, useLong, devIdx, idxFw, swId) : "";

            DecodedBatteryTelemetry? bat = null;
            if (idxUnifiedBat != 0)
            {
                var req = useLong
                    ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, idxUnifiedBat, 0x01, swId)
                    : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, idxUnifiedBat, 0x01, swId);
                var resp = HidppTransact(dual, req, devIdx, idxUnifiedBat, 0x01, swId, 260, out _);
                if (resp is not null)
                    bat = WirelessProtocolDecoders.ParseLogitechUnifiedBattery0x1004(resp);
            }
            else if (idxLegacyBat != 0)
            {
                var req = useLong
                    ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, idxLegacyBat, 0x00, swId)
                    : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, idxLegacyBat, 0x00, swId);
                var resp = HidppTransact(dual, req, devIdx, idxLegacyBat, 0x00, swId, 260, out _);
                if (resp is not null)
                    bat = WirelessProtocolDecoders.ParseLogitechBatteryStatus0x1000(resp);
            }
            else if (idxVoltBat != 0)
            {
                var req = useLong
                    ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, idxVoltBat, 0x00, swId)
                    : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, idxVoltBat, 0x00, swId);
                var resp = HidppTransact(dual, req, devIdx, idxVoltBat, 0x00, swId, 260, out _);
                if (resp is not null)
                    bat = WirelessProtocolDecoders.ParseLogitechBatteryVoltage0x1001(resp);
            }

            string slotId = devIdx == 0xFF ? receiverDev.Id : $"{receiverDev.Id}:slot{devIdx}";
            _lastKnownSlotNames[slotId] = realName;

            var caps = BuildUsbCapabilities(realCategory, bat?.BatteryPercent.HasValue == true, receiverDev.Transport);
            found.Add(receiverDev with
            {
                Id = slotId,
                Name = realName,
                ModelName = realName,
                Manufacturer = string.IsNullOrWhiteSpace(receiverDev.Manufacturer) ? "Logitech" : receiverDev.Manufacturer,
                Category = realCategory,
                CategoryLabel = BluetoothDeviceClassifier.GetCategoryLabel(realCategory),
                FirmwareVersion = fwVersion,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = bat?.BatteryPercent,
                LastKnownBatteryPercent = bat?.BatteryPercent ?? receiverDev.LastKnownBatteryPercent,
                IsCharging = bat?.IsCharging == true,
                BatteryVoltageMv = bat?.VoltageMv,
                BatterySource = bat?.SourceTag ?? "",
                LastConnectedLocal = DateTime.Now,
                ReceiverName = receiverDev.Name,
                ReceiverSlotIndex = devIdx == 0xFF ? null : devIdx,
                ProtocolFamily = "Logitech HID++ 2.0",
                FriendlyCapabilities = caps,
                DiscoverySources = AppendSource(receiverDev.DiscoverySources, "Logitech-HID++2.0")
            });

            if (protoHint == 0xFF) break;
        }

        return found.Count > 0 ? found : null;
    }

    private static byte[]? Hidpp10RegRead(LogitechHidppDualSession dual, byte subId, byte regAddr, byte param0, int timeoutMs, out byte errCode)
    {
        errCode = 0;
        var req = new byte[] { 0x10, 0xFF, subId, regAddr, param0, 0x00, 0x00 };
        dual.FlushQueues();
        if (!dual.WriteReport(req, Math.Min(timeoutMs, 120)))
            return null;

        var sw = Stopwatch.StartNew();
        for (int tries = 0; tries < 10 && sw.ElapsedMilliseconds < timeoutMs; tries++)
        {
            int rem = Math.Max(25, timeoutMs - (int)sw.ElapsedMilliseconds);
            var frame = dual.ReadAnyReport(rem);
            if (frame is null || frame.Length < 7) break;
            if (frame[1] != 0xFF) continue;
            if (frame[2] == 0x8F && frame[3] == subId && frame[4] == regAddr)
            {
                errCode = frame[5];
                return null;
            }
            if (frame[2] == subId && frame[3] == regAddr && frame[4] == param0)
                return frame;
        }
        return null;
    }

    private static byte HidppGetFeatureIndex(LogitechHidppDualSession dual, bool useLong, byte devIdx, ushort featureId, byte swId)
    {
        byte hi = (byte)(featureId >> 8);
        byte lo = (byte)(featureId & 0xFF);
        var req = useLong
            ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, 0x00, 0x00, swId, hi, lo, 0x00)
            : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, 0x00, 0x00, swId, hi, lo, 0x00);
        var resp = HidppTransact(dual, req, devIdx, 0x00, 0x00, swId, 200, out _);
        return resp is { Length: >= 5 } ? resp[4] : (byte)0;
    }

    private static (string Name, byte? DeviceType) HidppReadDeviceNameAndType(LogitechHidppDualSession dual, bool useLong, byte devIdx, byte featureIdx, byte swId)
    {
        string name = "";
        byte? devType = null;

        var lenReq = useLong
            ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, featureIdx, 0x00, swId)
            : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, featureIdx, 0x00, swId);
        var lenResp = HidppTransact(dual, lenReq, devIdx, featureIdx, 0x00, swId, 200, out _);
        if (lenResp is { Length: >= 5 })
        {
            int totalLen = Math.Clamp((int)lenResp[4], 0, 64);
            if (totalLen > 0)
            {
                var sb = new StringBuilder(totalLen);
                int chunkSize = useLong ? 16 : 3;
                for (int offset = 0; offset < totalLen; offset += chunkSize)
                {
                    var chunkReq = useLong
                        ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, featureIdx, 0x01, swId, (byte)offset)
                        : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, featureIdx, 0x01, swId, (byte)offset);
                    var chunkResp = HidppTransact(dual, chunkReq, devIdx, featureIdx, 0x01, swId, 200, out _);
                    if (chunkResp is null || chunkResp.Length <= 4) break;
                    int take = Math.Min(totalLen - offset, chunkResp.Length - 4);
                    sb.Append(Encoding.UTF8.GetString(chunkResp, 4, take).TrimEnd('\0'));
                }
                name = sb.ToString().Trim();
            }
        }

        var typeReq = useLong
            ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, featureIdx, 0x02, swId)
            : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, featureIdx, 0x02, swId);
        var typeResp = HidppTransact(dual, typeReq, devIdx, featureIdx, 0x02, swId, 180, out _);
        if (typeResp is { Length: >= 5 })
            devType = typeResp[4];

        return (name, devType);
    }

    private static string HidppReadFirmwareVersion(LogitechHidppDualSession dual, bool useLong, byte devIdx, byte featureIdx, byte swId)
    {
        var cntReq = useLong
            ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, featureIdx, 0x00, swId)
            : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, featureIdx, 0x00, swId);
        var cntResp = HidppTransact(dual, cntReq, devIdx, featureIdx, 0x00, swId, 180, out _);
        if (cntResp is null || cntResp.Length < 5) return "";

        int count = Math.Clamp((int)cntResp[4], 0, 4);
        for (int entity = 0; entity < count; entity++)
        {
            var infoReq = useLong
                ? WirelessProtocolDecoders.BuildHidpp20LongRequest(devIdx, featureIdx, 0x01, swId, (byte)entity)
                : WirelessProtocolDecoders.BuildHidpp20ShortRequest(devIdx, featureIdx, 0x01, swId, (byte)entity);
            var infoResp = HidppTransact(dual, infoReq, devIdx, featureIdx, 0x01, swId, 180, out _);
            if (infoResp is null || infoResp.Length < 12) continue;

            byte entityType = (byte)(infoResp[4] & 0x0F); // 0 = Main Application Firmware
            if (entityType != 0 && entity < count - 1) continue;

            string prefix = Encoding.ASCII.GetString(infoResp, 5, 3).Trim('\0', ' ');
            int rev = infoResp[8];
            int ver = infoResp[9];
            int build = (infoResp[10] << 8) | infoResp[11];
            if (rev == 0 && ver == 0 && build == 0) continue;
            return string.IsNullOrEmpty(prefix)
                ? $"{rev:X2}.{ver:X2}.{build:X4}"
                : $"{prefix} {rev:X2}.{ver:X2}.{build:X4}";
        }
        return "";
    }

    private static byte[]? HidppTransact(
        LogitechHidppDualSession dual,
        byte[] request,
        byte devIdx,
        byte expectedFeatureIdx,
        byte expectedFuncId,
        byte swId,
        int timeoutMs,
        out byte hidppErrorCode)
    {
        hidppErrorCode = 0;
        dual.FlushQueues();
        if (!dual.WriteReport(request, Math.Min(timeoutMs, 160)))
            return null;

        var sw = Stopwatch.StartNew();
        for (int tries = 0; tries < 14 && sw.ElapsedMilliseconds < timeoutMs; tries++)
        {
            int rem = Math.Max(30, timeoutMs - (int)sw.ElapsedMilliseconds);
            var frame = dual.ReadAnyReport(rem);
            if (frame is null || frame.Length < 7) break;
            if (frame[0] != 0x10 && frame[0] != 0x11) continue;
            if (frame[1] != devIdx) continue;

            // HID++ 2.0 Error frame (FeatureIdx == 0xFF) or HID++ 1.0 Error (SubId == 0x8F)
            if (frame[2] == 0xFF && frame[3] == expectedFeatureIdx && ((frame[4] >> 4) & 0x0F) == expectedFuncId && (frame[4] & 0x0F) == swId)
            {
                hidppErrorCode = frame[5];
                return null;
            }
            if (frame[2] == 0x8F && frame[3] == expectedFeatureIdx && ((frame[4] >> 4) & 0x0F) == expectedFuncId && (frame[4] & 0x0F) == swId)
            {
                hidppErrorCode = frame[5];
                return null;
            }

            if (frame[2] == expectedFeatureIdx &&
                ((frame[3] >> 4) & 0x0F) == expectedFuncId &&
                (frame[3] & 0x0F) == swId)
            {
                return frame;
            }
        }
        return null;
    }

    private sealed class LogitechHidppDualSession : IDisposable
    {
        private readonly SafeFileHandle? _shortHandle;
        private readonly SafeFileHandle? _longHandle;
        private readonly int _shortInLen;
        private readonly int _longInLen;

        public bool HasShort => _shortHandle is not null && !_shortHandle.IsInvalid;
        public bool HasLong => _longHandle is not null && !_longHandle.IsInvalid;

        private LogitechHidppDualSession(SafeFileHandle? shortHandle, int shortInLen, SafeFileHandle? longHandle, int longInLen)
        {
            _shortHandle = shortHandle;
            _shortInLen = shortInLen;
            _longHandle = longHandle;
            _longInLen = longInLen;
        }

        public static LogitechHidppDualSession? TryOpen(HidEndpointInfo? shortEp, HidEndpointInfo? longEp)
        {
            SafeFileHandle? hShort = null;
            SafeFileHandle? hLong = null;
            if (shortEp is not null)
            {
                var h = UsbNative.CreateFileW(shortEp.DevicePath, UsbNative.GENERIC_READ | UsbNative.GENERIC_WRITE,
                    UsbNative.FILE_SHARE_READ | UsbNative.FILE_SHARE_WRITE, IntPtr.Zero, UsbNative.OPEN_EXISTING, UsbNative.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                if (!h.IsInvalid) hShort = h; else h.Dispose();
            }
            if (longEp is not null)
            {
                var h = UsbNative.CreateFileW(longEp.DevicePath, UsbNative.GENERIC_READ | UsbNative.GENERIC_WRITE,
                    UsbNative.FILE_SHARE_READ | UsbNative.FILE_SHARE_WRITE, IntPtr.Zero, UsbNative.OPEN_EXISTING, UsbNative.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                if (!h.IsInvalid) hLong = h; else h.Dispose();
            }
            if (hShort is null && hLong is null) return null;
            return new LogitechHidppDualSession(hShort, shortEp?.InputReportByteLength ?? 7, hLong, longEp?.InputReportByteLength ?? 20);
        }

        public void FlushQueues()
        {
            try { if (HasShort) UsbNative.HidD_FlushQueue(_shortHandle!); } catch { }
            try { if (HasLong) UsbNative.HidD_FlushQueue(_longHandle!); } catch { }
        }

        public unsafe bool WriteReport(byte[] report, int timeoutMs)
        {
            var target = (report.Length >= 20 && HasLong) ? _longHandle : (HasShort ? _shortHandle : _longHandle);
            if (target is null) return false;

            using var ev = new ManualResetEvent(false);
            var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
            fixed (byte* pBuf = report)
            {
                if (UsbNative.WriteFile(target, pBuf, (uint)report.Length, out _, &ov)) return true;
                if (Marshal.GetLastWin32Error() != UsbNative.ERROR_IO_PENDING) return false;
                if (!ev.WaitOne(timeoutMs)) { UsbNative.CancelIoEx(target, &ov); ev.WaitOne(50); return false; }
                return UsbNative.GetOverlappedResult(target, &ov, out uint wr, false) && wr > 0;
            }
        }

        public unsafe byte[]? ReadAnyReport(int timeoutMs)
        {
            if (HasShort && HasLong)
            {
                var b1 = new byte[Math.Max(7, _shortInLen)];
                var b2 = new byte[Math.Max(20, _longInLen)];
                using var ev1 = new ManualResetEvent(false);
                using var ev2 = new ManualResetEvent(false);
                var ov1 = new NativeOverlapped { EventHandle = ev1.SafeWaitHandle.DangerousGetHandle() };
                var ov2 = new NativeOverlapped { EventHandle = ev2.SafeWaitHandle.DangerousGetHandle() };

                fixed (byte* p1 = b1)
                fixed (byte* p2 = b2)
                {
                    bool d1 = UsbNative.ReadFile(_shortHandle!, p1, (uint)b1.Length, out uint r1, &ov1);
                    int e1 = d1 ? 0 : Marshal.GetLastWin32Error();
                    if (d1 && r1 > 0) return b1[..(int)r1];

                    bool d2 = UsbNative.ReadFile(_longHandle!, p2, (uint)b2.Length, out uint r2, &ov2);
                    int e2 = d2 ? 0 : Marshal.GetLastWin32Error();
                    if (d2 && r2 > 0)
                    {
                        if (e1 == UsbNative.ERROR_IO_PENDING) { UsbNative.CancelIoEx(_shortHandle!, &ov1); ev1.WaitOne(50); }
                        return b2[..(int)r2];
                    }

                    if (e1 != UsbNative.ERROR_IO_PENDING && e2 != UsbNative.ERROR_IO_PENDING)
                        return null;

                    int idx = WaitHandle.WaitAny(new WaitHandle[] { ev1, ev2 }, timeoutMs);
                    if (idx == 0)
                    {
                        if (e2 == UsbNative.ERROR_IO_PENDING) { UsbNative.CancelIoEx(_longHandle!, &ov2); ev2.WaitOne(50); }
                        return UsbNative.GetOverlappedResult(_shortHandle!, &ov1, out uint a1, false) && a1 > 0 ? b1[..(int)a1] : null;
                    }
                    if (idx == 1)
                    {
                        if (e1 == UsbNative.ERROR_IO_PENDING) { UsbNative.CancelIoEx(_shortHandle!, &ov1); ev1.WaitOne(50); }
                        return UsbNative.GetOverlappedResult(_longHandle!, &ov2, out uint a2, false) && a2 > 0 ? b2[..(int)a2] : null;
                    }
                    if (e1 == UsbNative.ERROR_IO_PENDING) { UsbNative.CancelIoEx(_shortHandle!, &ov1); ev1.WaitOne(50); }
                    if (e2 == UsbNative.ERROR_IO_PENDING) { UsbNative.CancelIoEx(_longHandle!, &ov2); ev2.WaitOne(50); }
                    return null;
                }
            }

            var only = HasLong ? _longHandle! : _shortHandle!;
            int len = HasLong ? Math.Max(20, _longInLen) : Math.Max(7, _shortInLen);
            var buf = new byte[len];
            using var ev = new ManualResetEvent(false);
            var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
            fixed (byte* pBuf = buf)
            {
                if (UsbNative.ReadFile(only, pBuf, (uint)buf.Length, out uint rdNow, &ov) && rdNow > 0)
                    return buf[..(int)rdNow];
                if (Marshal.GetLastWin32Error() != UsbNative.ERROR_IO_PENDING) return null;
                if (!ev.WaitOne(timeoutMs)) { UsbNative.CancelIoEx(only, &ov); ev.WaitOne(50); return null; }
                return UsbNative.GetOverlappedResult(only, &ov, out uint rdAsync, false) && rdAsync > 0 ? buf[..(int)rdAsync] : null;
            }
        }

        public void Dispose()
        {
            _shortHandle?.Dispose();
            _longHandle?.Dispose();
        }
    }

    // ==================== Other 11 L2 Protocol Family Handlers ====================

    private static BluetoothDeviceSnapshot? ProbeSingleDeviceProtocol(
        BluetoothDeviceSnapshot dev,
        UsbWirelessProtocolKind protocol,
        byte protoHint,
        List<HidEndpointInfo> endpoints,
        CancellationToken ct)
    {
        DecodedBatteryTelemetry? decoded = protocol switch
        {
            UsbWirelessProtocolKind.RazerPower90 => ProbeRazerPower90(endpoints, protoHint),
            UsbWirelessProtocolKind.Compx17Byte => ProbeCompx17Byte(endpoints),
            UsbWirelessProtocolKind.AsusRog64 => ProbeAsusRog64(endpoints),
            UsbWirelessProtocolKind.CorsairBragi64 => ProbeCorsairBragi(endpoints),
            UsbWirelessProtocolKind.CorsairVoid => ProbeCorsairVoid(endpoints),
            UsbWirelessProtocolKind.SteelSeriesMouseKb => ProbeSteelSeriesMouseKb(endpoints, protoHint),
            UsbWirelessProtocolKind.SteelSeriesHeadset => ProbeSteelSeriesHeadset(endpoints, protoHint),
            UsbWirelessProtocolKind.HyperXHaste2 => ProbeHyperXHaste2(endpoints),
            UsbWirelessProtocolKind.HyperXAlpha => ProbeHyperXAlpha(endpoints),
            UsbWirelessProtocolKind.HyperXCloud3 => ProbeHyperXCloud3(endpoints),
            UsbWirelessProtocolKind.RapooPassive07 => ProbePassiveListener(endpoints, 0xFF00, 19, 450, WirelessProtocolDecoders.ParseRapooPassiveHeartbeat0x07),
            UsbWirelessProtocolKind.GloriousPassive06 => ProbePassiveListener(endpoints, 0xFF00, 8, 450, WirelessProtocolDecoders.ParseGloriousPassiveReport0x06),
            UsbWirelessProtocolKind.ZowieDwCw => ProbeZowie(endpoints),
            UsbWirelessProtocolKind.EndgameGear => ProbeEndgameGear(endpoints),
            UsbWirelessProtocolKind.MchoseKeyboard83 => ProbeKeyboardFeature64(endpoints, 0x83, "MCHOSE Keyboard HID"),
            UsbWirelessProtocolKind.KeychronQmkA4 => ProbeKeyboardFeature64(endpoints, 0xA4, "Keychron QMK HID"),
            UsbWirelessProtocolKind.GenericKeyboardFeature64 => ProbeKeyboardFeature64(endpoints, 0x83, "三模机械键盘 HID"),
            UsbWirelessProtocolKind.SonyDualShock4 => ProbePassiveListener(endpoints, 0x0001, 64, 220, WirelessProtocolDecoders.ParseDualShock4UsbInputReport),
            UsbWirelessProtocolKind.SonyDualSense => ProbePassiveListener(endpoints, 0x0001, 64, 220, WirelessProtocolDecoders.ParseDualSenseUsbInputReport),
            _ => null
        };

        if (ct.IsCancellationRequested || decoded is null)
            return null;

        if (decoded.IsOnline == false)
        {
            return dev with
            {
                IsConnected = false,
                ConnectionState = WirelessConnectionState.Offline,
                BatteryPercent = null,
                IsCharging = false,
                ProtocolFamily = WirelessProtocolDecoders.GetProtocolFamilyDisplayName(protocol),
                DiscoverySources = AppendSource(dev.DiscoverySources, decoded.SourceTag)
            };
        }

        var caps = BuildUsbCapabilities(dev.Category, decoded.BatteryPercent.HasValue, dev.Transport);
        return dev with
        {
            IsConnected = true,
            ConnectionState = WirelessConnectionState.Connected,
            BatteryPercent = decoded.BatteryPercent ?? dev.BatteryPercent,
            LastKnownBatteryPercent = decoded.BatteryPercent ?? dev.LastKnownBatteryPercent,
            IsCharging = decoded.IsCharging,
            BatteryVoltageMv = decoded.VoltageMv ?? dev.BatteryVoltageMv,
            SignalStrengthDbm = decoded.SignalDbm ?? dev.SignalStrengthDbm,
            SignalLabel = decoded.SignalDbm.HasValue ? BluetoothDeviceClassifier.FormatSignalLabel(decoded.SignalDbm) : dev.SignalLabel,
            BatterySource = string.IsNullOrEmpty(decoded.SourceTag) ? dev.BatterySource : decoded.SourceTag,
            LastConnectedLocal = DateTime.Now,
            ProtocolFamily = WirelessProtocolDecoders.GetProtocolFamilyDisplayName(protocol),
            FriendlyCapabilities = caps,
            DiscoverySources = AppendSource(dev.DiscoverySources, decoded.SourceTag)
        };
    }

    private static DecodedBatteryTelemetry? ProbeRazerPower90(List<HidEndpointInfo> endpoints, byte preferredTxId)
    {
        var ep = endpoints.FirstOrDefault(e => e.FeatureReportByteLength is 90 or 91)
              ?? endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        bool withZero = ep.FeatureReportByteLength != 90;
        byte[] txCandidates = preferredTxId != 0 ? new[] { preferredTxId, (byte)0x1F, (byte)0xFF } : new byte[] { 0x1F, 0x3F, 0x9F, 0xFF };
        foreach (byte tx in txCandidates.Distinct())
        {
            var req = WirelessProtocolDecoders.BuildRazerPowerFeatureReport(tx, 0x80, includeReportIdZero: withZero);
            if (!session.SetFeature(req)) continue;
            Thread.Sleep(35);

            var resp = new byte[req.Length];
            if (!session.GetFeature(resp)) continue;
            var (pct, online) = WirelessProtocolDecoders.ParseRazerBatteryResponse(resp);
            if (online == false)
                return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "Razer Power HID");
            if (!pct.HasValue) continue;

            bool charging = false;
            var chgReq = WirelessProtocolDecoders.BuildRazerPowerFeatureReport(tx, 0x84, includeReportIdZero: withZero);
            if (session.SetFeature(chgReq))
            {
                Thread.Sleep(30);
                var chgResp = new byte[chgReq.Length];
                if (session.GetFeature(chgResp))
                    charging = WirelessProtocolDecoders.ParseRazerChargingResponse(chgResp) == true;
            }
            return new DecodedBatteryTelemetry(pct.Value, charging, IsOnline: true, SourceTag: "Razer Power HID");
        }
        return null;
    }

    private static DecodedBatteryTelemetry? ProbeCompx17Byte(List<HidEndpointInfo> endpoints)
    {
        var ep = endpoints.FirstOrDefault(e =>
            e.UsagePage >= 0xFF00 &&
            e.InputReportByteLength == 17 &&
            (e.OutputReportByteLength == 17 || e.FeatureReportByteLength == 17));
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        var req = WirelessProtocolDecoders.BuildCompxBatteryQuery();
        if (ep.OutputReportByteLength == 17)
        {
            session.FlushInputQueue();
            if (!session.WriteReport(req, 180)) return null;
            for (int i = 0; i < 6; i++)
            {
                var resp = session.ReadReport(17, 150);
                if (resp is null) break;
                var parsed = WirelessProtocolDecoders.ParseCompxBatteryResponse(resp);
                if (parsed is not null) return parsed;
            }
        }
        else if (ep.FeatureReportByteLength == 17)
        {
            if (session.SetFeature(req))
            {
                Thread.Sleep(25);
                var resp = new byte[17];
                resp[0] = 0x08;
                if (session.GetFeature(resp))
                    return WirelessProtocolDecoders.ParseCompxBatteryResponse(resp);
            }
        }
        return null;
    }

    private static DecodedBatteryTelemetry? ProbeAsusRog64(List<HidEndpointInfo> endpoints)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage is 0xFF02 or 0xFF00 && e.OutputReportByteLength is 64 or 65 && e.InputReportByteLength is 64 or 65)
              ?? endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00 && e.OutputReportByteLength is 64 or 65);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        int len = ep.OutputReportByteLength;
        var req = new byte[len];
        if (len == 65) { req[0] = 0x00; req[1] = 0x12; req[2] = 0x07; }
        else { req[0] = 0x12; req[1] = 0x07; }

        session.FlushInputQueue();
        if (!session.WriteReport(req, 180)) return null;
        for (int i = 0; i < 6; i++)
        {
            var resp = session.ReadReport(ep.InputReportByteLength, 160);
            if (resp is null) break;
            var parsed = WirelessProtocolDecoders.ParseAsusRogBatteryResponse(resp);
            if (parsed is not null) return parsed;
        }
        return null;
    }

    private static DecodedBatteryTelemetry? ProbeCorsairBragi(List<HidEndpointInfo> endpoints)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00 && e.OutputReportByteLength is 64 or 65 && e.InputReportByteLength is 64 or 65);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        foreach (byte childId in new byte[] { 0x08, 0x09 })
        {
            var req = WirelessProtocolDecoders.BuildCorsairBragiGetProperty(childId, 0x0F, ep.OutputReportByteLength);
            if (ep.OutputReportByteLength == 64)
                req = req[1..65];
            session.FlushInputQueue();
            if (!session.WriteReport(req, 180)) continue;

            var resp = session.ReadReport(ep.InputReportByteLength, 200);
            if (resp is null) continue;
            var parsed = WirelessProtocolDecoders.ParseCorsairBragiBatteryResponse(resp);
            if (parsed is null) continue;

            if (parsed.IsOnline == true)
            {
                var chgReq = WirelessProtocolDecoders.BuildCorsairBragiGetProperty(childId, 0x10, ep.OutputReportByteLength);
                if (ep.OutputReportByteLength == 64) chgReq = chgReq[1..65];
                if (session.WriteReport(chgReq, 150))
                {
                    var chgResp = session.ReadReport(ep.InputReportByteLength, 160);
                    if (chgResp is not null && WirelessProtocolDecoders.ParseCorsairBragiChargingResponse(chgResp) == true)
                        return parsed with { IsCharging = true };
                }
            }
            return parsed;
        }
        return null;
    }

    private static DecodedBatteryTelemetry? ProbeCorsairVoid(List<HidEndpointInfo> endpoints)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00 && e.OutputReportByteLength >= 2 && e.InputReportByteLength >= 5);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        var req = new byte[Math.Max(2, (int)ep.OutputReportByteLength)];
        req[0] = 0xC9;
        req[1] = 0x64;
        session.FlushInputQueue();
        if (!session.WriteReport(req, 180)) return null;
        var resp = session.ReadReport(ep.InputReportByteLength, 220);
        return resp is not null ? WirelessProtocolDecoders.ParseCorsairVoidBatteryResponse(resp) : null;
    }

    private static DecodedBatteryTelemetry? ProbeSteelSeriesMouseKb(List<HidEndpointInfo> endpoints, byte preferredCmd)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00 && e.OutputReportByteLength >= 2 && e.InputReportByteLength >= 2);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        byte[] cmds = preferredCmd != 0 ? new[] { preferredCmd, (byte)(preferredCmd == 0xD2 ? 0x92 : 0xD2) } : new byte[] { 0xD2, 0x92 };
        foreach (byte cmd in cmds)
        {
            var req = new byte[ep.OutputReportByteLength];
            if (req.Length == 65) { req[0] = 0x00; req[1] = cmd; }
            else { req[0] = cmd; }

            session.FlushInputQueue();
            if (!session.WriteReport(req, 180)) continue;
            var resp = session.ReadReport(ep.InputReportByteLength, 200);
            if (resp is null) continue;
            var parsed = WirelessProtocolDecoders.ParseSteelSeriesMouseKbBattery(resp, cmd);
            if (parsed is not null) return parsed;
        }
        return null;
    }

    private static DecodedBatteryTelemetry? ProbeSteelSeriesHeadset(List<HidEndpointInfo> endpoints, byte subCmd)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00 && e.OutputReportByteLength >= 2 && e.InputReportByteLength >= 4);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        byte cmd = subCmd == 0 ? (byte)0x18 : subCmd;
        var req = new byte[ep.OutputReportByteLength];
        req[0] = 0x06;
        req[1] = cmd;
        session.FlushInputQueue();
        if (!session.WriteReport(req, 180)) return null;
        var resp = session.ReadReport(ep.InputReportByteLength, 220);
        return resp is not null ? WirelessProtocolDecoders.ParseSteelSeriesHeadsetBattery(resp, cmd) : null;
    }

    private static DecodedBatteryTelemetry? ProbeHyperXHaste2(List<HidEndpointInfo> endpoints)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage == 0xFF00 && e.OutputReportByteLength is 64 or 65 && e.InputReportByteLength is 64 or 65);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        var req = new byte[ep.OutputReportByteLength];
        req[0] = 0x50;
        req[1] = 0x02;
        session.FlushInputQueue();
        if (!session.WriteReport(req, 180)) return null;
        var resp = session.ReadReport(ep.InputReportByteLength, 220);
        return resp is not null ? WirelessProtocolDecoders.ParseHyperXHaste2Battery(resp) : null;
    }

    private static DecodedBatteryTelemetry? ProbeHyperXAlpha(List<HidEndpointInfo> endpoints)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage == 0xFF43 && e.OutputReportByteLength >= 4 && e.InputReportByteLength >= 4)
              ?? endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00 && e.OutputReportByteLength >= 20 && e.InputReportByteLength >= 20);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        var req = new byte[ep.OutputReportByteLength];
        req[0] = 0x21;
        req[1] = 0xBB;
        req[2] = 0x0B;
        session.FlushInputQueue();
        if (!session.WriteReport(req, 180)) return null;
        var resp = session.ReadReport(ep.InputReportByteLength, 220);
        return resp is not null ? WirelessProtocolDecoders.ParseHyperXAlphaBattery(resp) : null;
    }

    private static DecodedBatteryTelemetry? ProbeHyperXCloud3(List<HidEndpointInfo> endpoints)
    {
        var ep = endpoints.FirstOrDefault(e => (e.UsagePage == 0x01C0 || e.UsagePage >= 0xFF00) && e.OutputReportByteLength >= 10 && e.InputReportByteLength >= 10);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        var req = new byte[ep.OutputReportByteLength];
        req[0] = 0x0C; req[1] = 0x02; req[2] = 0x03; req[3] = 0x01; req[4] = 0x00; req[5] = 0x06;
        session.FlushInputQueue();
        if (!session.WriteReport(req, 180)) return null;
        var resp = session.ReadReport(ep.InputReportByteLength, 220);
        return resp is not null ? WirelessProtocolDecoders.ParseHyperXCloud3Battery(resp) : null;
    }

    private delegate DecodedBatteryTelemetry? PassiveReportParser(ReadOnlySpan<byte> report);

    private static DecodedBatteryTelemetry? ProbePassiveListener(
        List<HidEndpointInfo> endpoints,
        ushort minUsagePage,
        int minInputLen,
        int listenTimeoutMs,
        PassiveReportParser parser)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage >= minUsagePage && e.InputReportByteLength >= minInputLen);
        if (ep is null) return null;

        // Pure read-only passive open (zero writes!)
        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: false);
        if (session is null) return null;

        var sw = Stopwatch.StartNew();
        for (int tries = 0; tries < 5 && sw.ElapsedMilliseconds < listenTimeoutMs; tries++)
        {
            int rem = Math.Max(40, listenTimeoutMs - (int)sw.ElapsedMilliseconds);
            var report = session.ReadReport(ep.InputReportByteLength, rem);
            if (report is null) break;
            var parsed = parser(report);
            if (parsed is not null) return parsed;
        }
        return null;
    }

    private static DecodedBatteryTelemetry? ProbeZowie(List<HidEndpointInfo> endpoints)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00 && e.OutputReportByteLength >= 8 && e.InputReportByteLength >= 8);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        var req = new byte[ep.OutputReportByteLength];
        req[0] = 0x08; req[1] = 0xB4; req[2] = 0x15;
        session.FlushInputQueue();
        if (!session.WriteReport(req, 180)) return null;
        var resp = session.ReadReport(ep.InputReportByteLength, 220);
        return resp is not null ? WirelessProtocolDecoders.ParseZowieBatteryResponse(resp) : null;
    }

    private static DecodedBatteryTelemetry? ProbeEndgameGear(List<HidEndpointInfo> endpoints)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00 && e.FeatureReportByteLength >= 6);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: false);
        if (session is null) return null;

        foreach (byte reportId in new byte[] { 0xA1, 0xB4 })
        {
            var buf = new byte[ep.FeatureReportByteLength];
            buf[0] = reportId;
            if (!session.GetFeature(buf)) continue;
            var parsed = WirelessProtocolDecoders.ParseEndgameGearBatteryResponse(buf);
            if (parsed is not null) return parsed;
        }
        return null;
    }

    private static DecodedBatteryTelemetry? ProbeKeyboardFeature64(List<HidEndpointInfo> endpoints, byte cmd, string sourceTag)
    {
        var ep = endpoints.FirstOrDefault(e => e.UsagePage >= 0xFF00 && e.FeatureReportByteLength is 64 or 65);
        if (ep is null) return null;

        using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: true);
        if (session is null) return null;

        var req = new byte[ep.FeatureReportByteLength];
        if (req.Length == 65) { req[0] = 0x00; req[1] = cmd; }
        else { req[0] = cmd; }

        if (!session.SetFeature(req)) return null;
        Thread.Sleep(30);
        var resp = new byte[ep.FeatureReportByteLength];
        if (!session.GetFeature(resp)) return null;
        return WirelessProtocolDecoders.ParseKeyboardFeatureBatteryResponse(resp, cmd, sourceTag);
    }

    private static DecodedBatteryTelemetry? TryReadStandardHidBattery(List<HidEndpointInfo> endpoints)
    {
        foreach (var ep in endpoints.Where(e => e.HasStandardBatteryUsage))
        {
            if (ep.FeatureReportByteLength < 2) continue;
            using var session = HidOverlappedSession.TryOpen(ep.DevicePath, writeAccess: false);
            if (session is null) continue;

            var buf = new byte[ep.FeatureReportByteLength];
            buf[0] = ep.StandardBatteryReportId;
            if (!session.GetFeature(buf)) continue;

            int val = buf[1];
            if (val is >= 0 and <= 100)
                return new DecodedBatteryTelemetry(val, false, IsOnline: true, SourceTag: "HID-PowerPage");
        }
        return null;
    }

    private static void WarmUpWgiRawGameControllersSafe()
    {
        try { _ = RawGameController.RawGameControllers.Count; } catch { }
    }

    private static void EnrichOrAppendXboxWirelessControllers(
        List<BluetoothDeviceSnapshot> devices,
        ref int receiverCount,
        XboxAdapterTopology topology,
        List<XboxBluetoothBatteryHint> xboxBtHints,
        CancellationToken ct)
    {
        var existingXbox = devices.FirstOrDefault(d => d.VendorId == WirelessProtocolDecoders.VidMicrosoft && d.Category == BluetoothDeviceCategory.Gamepad);
        int wgi24gCount = 0;

        try
        {
            // If an Xbox Wireless Adapter child gamepad is physically present on a cold process before WGI finishes ~100ms init,
            // wait briefly so the first snapshot already includes exact WGI battery telemetry.
            if (topology.HasActiveChildren && RawGameController.RawGameControllers.Count == 0)
            {
                for (int attempt = 0; attempt < 3 && !ct.IsCancellationRequested; attempt++)
                {
                    Thread.Sleep(55);
                    if (RawGameController.RawGameControllers.Count > 0)
                        break;
                }
            }

            var controllers = RawGameController.RawGameControllers.ToList();
            var modelTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var matched24g = new List<(RawGameController Controller, ushort Pid, string ModelName, DecodedBatteryTelemetry? Battery)>();

            foreach (var rc in controllers)
            {
                if (!rc.IsWireless || rc.HardwareVendorId != WirelessProtocolDecoders.VidMicrosoft)
                    continue;

                ushort pid = rc.HardwareProductId;
                DecodedBatteryTelemetry? battery = null;
                try
                {
                    var report = rc.TryGetBatteryReport();
                    if (report is not null)
                    {
                        battery = WirelessProtocolDecoders.MapWgiBatteryReport(
                            report.Status,
                            report.RemainingCapacityInMilliwattHours,
                            report.FullChargeCapacityInMilliwattHours);
                    }
                }
                catch { }

                bool isBluetoothPid = WirelessProtocolDecoders.IsXboxBluetoothOnlyPid(pid);
                bool belongsToXboxAdapter = !isBluetoothPid && topology.HasAdapter &&
                    (!topology.HasActiveChildren || topology.ActiveChildPids.Contains(pid));

                if (!belongsToXboxAdapter)
                {
                    if (battery is not null)
                        xboxBtHints.Add(new XboxBluetoothBatteryHint(pid, battery.BatteryPercent, battery.IsCharging, battery.SourceTag));
                    continue;
                }

                string modelName = WirelessProtocolDecoders.ResolveXboxControllerModelName(pid, rc.DisplayName);
                modelTotals[modelName] = modelTotals.TryGetValue(modelName, out int prev) ? prev + 1 : 1;
                matched24g.Add((rc, pid, modelName, battery));
            }

            var modelSeen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in matched24g)
            {
                int ordinal = modelSeen.TryGetValue(item.ModelName, out int cur) ? cur + 1 : 1;
                modelSeen[item.ModelName] = ordinal;
                string displayName = modelTotals[item.ModelName] > 1 ? $"{item.ModelName} #{ordinal}" : item.ModelName;
                string receiverName = string.IsNullOrWhiteSpace(topology.AdapterName) ? "Xbox Wireless Adapter" : topology.AdapterName;
                ushort adapterPid = topology.AdapterPid != 0 ? topology.AdapterPid : (ushort)0x02FE;

                var caps = item.Battery?.BatteryPercent is not null
                    ? new List<string> { "游戏输入", "2.4G 无线", "电量显示" }
                    : new List<string> { "游戏输入", "2.4G 无线" };

                var snap = new BluetoothDeviceSnapshot
                {
                    Id = $"xbox:24g:{item.Pid:X4}:{wgi24gCount}",
                    Name = displayName,
                    Category = BluetoothDeviceCategory.Gamepad,
                    CategoryLabel = "游戏手柄",
                    Manufacturer = "Microsoft",
                    ModelName = item.ModelName,
                    Transport = BluetoothTransportKind.UsbWireless24G,
                    TransportLabel = BluetoothDeviceClassifier.GetTransportLabel(BluetoothTransportKind.UsbWireless24G),
                    IsConnected = true,
                    ConnectionState = WirelessConnectionState.Connected,
                    IsPaired = true,
                    BatteryPercent = item.Battery?.BatteryPercent,
                    LastKnownBatteryPercent = item.Battery?.BatteryPercent,
                    IsCharging = item.Battery?.IsCharging ?? false,
                    BatterySource = item.Battery is not null ? item.Battery.SourceTag : "",
                    LastConnectedLocal = DateTime.Now,
                    FriendlyCapabilities = caps,
                    VendorId = WirelessProtocolDecoders.VidMicrosoft,
                    ProductId = item.Pid,
                    UsbHardwareKey = $"VID_045E&PID_{item.Pid:X4}",
                    ReceiverName = receiverName,
                    ReceiverSlotIndex = wgi24gCount + 1,
                    ProtocolFamily = "Xbox 无线协议 (WGI)",
                    DiagnosticDescriptor = $"VID_045E&PID_{item.Pid:X4} | Adapter: VID_045E&PID_{adapterPid:X4} | WGI Wireless",
                    DiscoverySources = new List<string> { "WinRT-WGI" }
                };

                bool replacedExisting = existingXbox is not null;
                if (replacedExisting)
                {
                    devices.Remove(existingXbox!);
                    existingXbox = null;
                }
                if (!replacedExisting && wgi24gCount == 0)
                    receiverCount++;

                devices.Add(snap);
                wgi24gCount++;
            }
        }
        catch { }

        // WGI already enumerated all active wireless Xbox controllers (2.4G or Bluetooth) -> skip legacy XInput fallback.
        if (wgi24gCount > 0 || xboxBtHints.Count > 0)
            return;

        // XInput fallback (only if WGI returned nothing, e.g. early cold boot or driver quirk):
        // Never skip an active controller on Win11 24H2 xinputhid where BatteryType==0x00 despite XInputGetState==0
        // when a physical Xbox Wireless Adapter child gamepad is confirmed present.
        try
        {
            bool countedAdapterForFallback = false;
            for (uint userIdx = 0; userIdx < 4; userIdx++)
            {
                bool stateActive = XInputNative.XInputGetState(userIdx, out _) == 0;
                bool hasBatCall = XInputNative.XInputGetBatteryInformation(userIdx, 0x00, out var info) == 0;
                if (!stateActive && !hasBatCall)
                    continue;

                // Explicitly exclude wired USB controllers (BATTERY_TYPE_WIRED = 0x01)
                if (hasBatCall && info.BatteryType == 0x01)
                    continue;

                if (hasBatCall && info.BatteryType == 0x00 && (!stateActive || !topology.HasActiveChildren))
                    continue;

                bool hasWirelessXInputBat = hasBatCall && info.BatteryType is 0x02 or 0x03;
                if (!hasWirelessXInputBat && !stateActive)
                    continue;

                DecodedBatteryTelemetry? mapped = hasWirelessXInputBat
                    ? WirelessProtocolDecoders.MapXInputBatteryInfo(info.BatteryType, info.BatteryLevel)
                    : null;

                ushort resolvedPid = topology.PrimaryGamepadChildPid != 0
                    ? topology.PrimaryGamepadChildPid
                    : (existingXbox?.ProductId ?? (topology.AdapterPid != 0 ? topology.AdapterPid : (ushort)0x02FE));
                string modelName = WirelessProtocolDecoders.ResolveXboxControllerModelName(resolvedPid);
                string displayName = userIdx == 0 ? modelName : $"{modelName} #{userIdx + 1}";
                string receiverName = existingXbox?.Name ?? (topology.HasAdapter ? topology.AdapterName : "Xbox 无线连接");

                var caps = mapped?.BatteryPercent is not null
                    ? new List<string> { "游戏输入", "2.4G 无线", "电量显示" }
                    : new List<string> { "游戏输入", "2.4G 无线" };
                var snap = new BluetoothDeviceSnapshot
                {
                    Id = $"xinput:wireless:{userIdx}",
                    Name = displayName,
                    Category = BluetoothDeviceCategory.Gamepad,
                    CategoryLabel = "游戏手柄",
                    Manufacturer = "Microsoft",
                    ModelName = modelName,
                    Transport = BluetoothTransportKind.UsbWireless24G,
                    TransportLabel = BluetoothDeviceClassifier.GetTransportLabel(BluetoothTransportKind.UsbWireless24G),
                    IsConnected = true,
                    ConnectionState = WirelessConnectionState.Connected,
                    IsPaired = true,
                    BatteryPercent = mapped?.BatteryPercent,
                    LastKnownBatteryPercent = mapped?.BatteryPercent,
                    IsCharging = mapped?.IsCharging ?? false,
                    BatterySource = mapped is not null ? "Xbox XInput" : "",
                    LastConnectedLocal = DateTime.Now,
                    FriendlyCapabilities = caps,
                    VendorId = WirelessProtocolDecoders.VidMicrosoft,
                    ProductId = resolvedPid,
                    UsbHardwareKey = $"VID_045E&PID_{resolvedPid:X4}",
                    ReceiverName = receiverName,
                    ReceiverSlotIndex = (int)userIdx + 1,
                    ProtocolFamily = "Xbox XInput",
                    DiscoverySources = new List<string> { "Win32-XInput" }
                };

                bool replacedExisting = existingXbox is not null;
                if (replacedExisting)
                {
                    devices.Remove(existingXbox!);
                    existingXbox = null;
                    countedAdapterForFallback = true;
                }
                if (!countedAdapterForFallback)
                {
                    receiverCount++;
                    countedAdapterForFallback = true;
                }
                devices.Add(snap);
            }
        }
        catch { }
    }

    // ==================== L1 Windows PnP + SetupAPI/HidD Discovery Helpers ====================

    private static List<ReceiverBucket> DiscoverExternalUsbBuckets(List<HidEndpointInfo> hidEndpoints, out XboxAdapterTopology xboxTopology, CancellationToken ct)
    {
        var buckets = new Dictionary<string, ReceiverBucket>(StringComparer.OrdinalIgnoreCase);
        bool hasXboxAdapter = false;
        ushort xboxAdapterPid = 0;
        string xboxAdapterName = "Xbox Wireless Adapter";
        var xboxAdapterInstanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeXboxChildPids = new HashSet<ushort>();
        ushort primaryXboxGamepadPid = 0;

        foreach (string enumerator in new[] { "USB", "HID" })
        {
            if (ct.IsCancellationRequested) break;
            var instanceIds = UsbNative.GetPresentDeviceInstanceIds(enumerator);
            foreach (string instId in instanceIds)
            {
                if (ct.IsCancellationRequested) break;

                // Skip Bluetooth HID children (owned by BluetoothDeviceService)
                if (instId.Contains("{00001812-0000-1000-8000-00805f9b34fb}", StringComparison.OrdinalIgnoreCase) ||
                    instId.Contains("{00001124-0000-1000-8000-00805f9b34fb}", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!TryParseVidPid(instId, out ushort vid, out ushort pid))
                    continue;

                if (!UsbNative.TryLocatePresentDevNode(instId, out uint devInst))
                    continue;

                string friendly = UsbNative.ReadStringProperty(devInst, UsbNative.DevPKeyFriendlyName)
                    ?? UsbNative.ReadStringProperty(devInst, UsbNative.DevPKeyName)
                    ?? UsbNative.ReadStringProperty(devInst, UsbNative.DevPKeyDeviceDesc)
                    ?? "";
                string busDesc = UsbNative.ReadStringProperty(devInst, UsbNative.DevPKeyBusReportedDeviceDesc) ?? "";
                string mfg = UsbNative.ReadStringProperty(devInst, UsbNative.DevPKeyManufacturer) ?? "";
                string devClass = UsbNative.ReadStringProperty(devInst, UsbNative.DevPKeyClass) ?? "";

                // Xbox Wireless Adapter (VID 0x045E, PID 0x02E6 / 0x02FE / 0x02F9) registers under Device Class "Net" (mt7612us).
                // Record its physical presence without emitting an idle placeholder when no gamepad is powered on (ADR-0012).
                if (vid == WirelessProtocolDecoders.VidMicrosoft &&
                    (WirelessProtocolDecoders.IsXboxWirelessAdapterPid(pid) ||
                     friendly.Contains("Xbox Wireless Adapter", StringComparison.OrdinalIgnoreCase) ||
                     busDesc.Contains("Xbox Wireless Adapter", StringComparison.OrdinalIgnoreCase)))
                {
                    hasXboxAdapter = true;
                    xboxAdapterPid = pid;
                    if (!string.IsNullOrWhiteSpace(friendly))
                        xboxAdapterName = friendly;
                    xboxAdapterInstanceIds.Add(instId);
                    continue;
                }

                // Isolate child USB/HID nodes spawned underneath Xbox Wireless Adapter (e.g. PID_0B00 gamepad + PID_0B02 auxiliary HID)
                // so they are owned exclusively by the dedicated Xbox WGI/XInput observer and never pollute manual USB candidates.
                if (vid == WirelessProtocolDecoders.VidMicrosoft &&
                    IsDescendantOfXboxWirelessAdapter(devInst, xboxAdapterInstanceIds))
                {
                    hasXboxAdapter = true;
                    activeXboxChildPids.Add(pid);
                    if (primaryXboxGamepadPid == 0 && !WirelessProtocolDecoders.IsXboxAdapterAuxiliaryPid(pid))
                        primaryXboxGamepadPid = pid;
                    continue;
                }

                if (WirelessProtocolDecoders.IsExcludedBuiltInOrVirtualDevice(instId, friendly, mfg))
                    continue;
                if (devClass.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                    devClass.Equals("Camera", StringComparison.OrdinalIgnoreCase) ||
                    devClass.Equals("Image", StringComparison.OrdinalIgnoreCase) ||
                    devClass.Equals("DiskDrive", StringComparison.OrdinalIgnoreCase) ||
                    devClass.Equals("Net", StringComparison.OrdinalIgnoreCase) ||
                    devClass.Equals("WPD", StringComparison.OrdinalIgnoreCase))
                    continue;

                string? rawCid = UsbNative.ReadGuidProperty(devInst, UsbNative.DevPKeyContainerId);
                string? normCid = BluetoothDeviceClassifier.NormalizePeripheralContainerId(rawCid);
                string hwKey = $"VID_{vid:X4}&PID_{pid:X4}";
                string bucketKey = !string.IsNullOrWhiteSpace(normCid) ? $"{hwKey}|{normCid}" : hwKey;

                if (!buckets.TryGetValue(bucketKey, out var bucket))
                {
                    bucket = new ReceiverBucket
                    {
                        BucketKey = bucketKey,
                        HardwareKey = hwKey,
                        VendorId = vid,
                        ProductId = pid,
                        ContainerId = normCid
                    };
                    buckets[bucketKey] = bucket;
                }

                bucket.InstanceIds.Add(instId);
                if (!string.IsNullOrWhiteSpace(friendly) && !bucket.Names.Contains(friendly, StringComparer.OrdinalIgnoreCase))
                    bucket.Names.Add(friendly);
                if (!string.IsNullOrWhiteSpace(busDesc) && !bucket.BusDescs.Contains(busDesc, StringComparer.OrdinalIgnoreCase))
                    bucket.BusDescs.Add(busDesc);
                if (!string.IsNullOrWhiteSpace(mfg) && !bucket.Manufacturers.Contains(mfg, StringComparer.OrdinalIgnoreCase))
                    bucket.Manufacturers.Add(mfg);
                if (!string.IsNullOrWhiteSpace(devClass))
                    bucket.ServiceHints.Add(devClass);
                if (!string.IsNullOrWhiteSpace(friendly))
                    bucket.ServiceHints.Add(friendly);

                int? bat = UsbNative.ReadBatteryPercentProperty(devInst, UsbNative.DevPKeyBatteryLevel);
                if (bat.HasValue && !bucket.PnpBatteryPercent.HasValue)
                    bucket.PnpBatteryPercent = bat;
                bool? chg = UsbNative.ReadBoolProperty(devInst, UsbNative.DevPKeyBatteryPlusCharging);
                if (chg.HasValue && !bucket.PnpIsCharging.HasValue)
                    bucket.PnpIsCharging = chg;
            }
        }

        // Attach discovered HID endpoints by (Vid, Pid)
        foreach (var bucket in buckets.Values)
        {
            foreach (var ep in hidEndpoints)
            {
                if (ep.VendorId == bucket.VendorId && ep.ProductId == bucket.ProductId)
                {
                    bucket.Endpoints.Add(ep);
                    if (!string.IsNullOrWhiteSpace(ep.ProductString) && !bucket.Names.Contains(ep.ProductString, StringComparer.OrdinalIgnoreCase))
                        bucket.Names.Add(ep.ProductString);
                    if (!string.IsNullOrWhiteSpace(ep.ManufacturerString) && !bucket.Manufacturers.Contains(ep.ManufacturerString, StringComparer.OrdinalIgnoreCase))
                        bucket.Manufacturers.Add(ep.ManufacturerString);
                }
            }
        }

        xboxTopology = new XboxAdapterTopology(
            hasXboxAdapter,
            xboxAdapterPid,
            xboxAdapterName,
            activeXboxChildPids,
            primaryXboxGamepadPid);

        // Keep only USB buckets that actually expose HID or match our exact wireless catalog
        return buckets.Values
            .Where(b => b.Endpoints.Count > 0 ||
                        b.InstanceIds.Any(id => id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase)) ||
                        WirelessProtocolDecoders.TryGetExactProfile(b.VendorId, b.ProductId, out _))
            .ToList();
    }

    private static bool IsDescendantOfXboxWirelessAdapter(uint devInst, HashSet<string> knownAdapterIds)
    {
        uint current = devInst;
        for (int depth = 0; depth < 3; depth++)
        {
            string? parentId = UsbNative.ReadStringProperty(current, UsbNative.DevPKeyParent);
            if (string.IsNullOrWhiteSpace(parentId))
                return false;

            if (knownAdapterIds.Contains(parentId))
                return true;

            if (TryParseVidPid(parentId, out ushort pVid, out ushort pPid) &&
                pVid == WirelessProtocolDecoders.VidMicrosoft &&
                WirelessProtocolDecoders.IsXboxWirelessAdapterPid(pPid))
                return true;

            if (!UsbNative.TryLocatePresentDevNode(parentId, out uint parentDevInst))
                return false;

            current = parentDevInst;
        }
        return false;
    }

    private static List<HidEndpointInfo> EnumerateHidEndpointsSafe(CancellationToken ct)
    {
        var list = new List<HidEndpointInfo>();
        UsbNative.HidD_GetHidGuid(out Guid hidGuid);

        IntPtr devInfoSet = UsbNative.SetupDiGetClassDevsW(
            ref hidGuid,
            null,
            IntPtr.Zero,
            UsbNative.DIGCF_PRESENT | UsbNative.DIGCF_DEVICEINTERFACE);

        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
            return list;

        try
        {
            var ifaceData = new UsbNative.SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<UsbNative.SP_DEVICE_INTERFACE_DATA>()
            };

            for (uint index = 0; !ct.IsCancellationRequested; index++)
            {
                if (!UsbNative.SetupDiEnumDeviceInterfaces(devInfoSet, IntPtr.Zero, ref hidGuid, index, ref ifaceData))
                    break;

                UsbNative.SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                if (reqSize <= 4 || reqSize > 4096) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W is 8 on x64, 6 on x86
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!UsbNative.SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, detailBuf, reqSize, out _, IntPtr.Zero))
                        continue;

                    string? path = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrWhiteSpace(path)) continue;

                    // Skip Bluetooth HID paths
                    if (path.Contains("00001812", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains("00001124", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var ep = InspectHidEndpointMetadataOnly(path);
                    if (ep is not null)
                        list.Add(ep);
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            UsbNative.SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return list;
    }

    /// <summary>
    /// Opens HID interface with desiredAccess = 0 (metadata-only, never conflicts with exclusive drivers or OS mouse/kb locks).
    /// </summary>
    private static HidEndpointInfo? InspectHidEndpointMetadataOnly(string path)
    {
        using var handle = UsbNative.CreateFileW(
            path,
            0, // Metadata-only query!
            UsbNative.FILE_SHARE_READ | UsbNative.FILE_SHARE_WRITE,
            IntPtr.Zero,
            UsbNative.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid) return null;

        var attrs = new UsbNative.HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<UsbNative.HIDD_ATTRIBUTES>() };
        if (!UsbNative.HidD_GetAttributes(handle, ref attrs) || attrs.VendorID == 0)
            return null;

        ushort usagePage = 0, usage = 0, inLen = 0, outLen = 0, featLen = 0;
        bool hasStdBat = false;
        byte stdBatRepId = 0;
        ushort stdBatUp = 0, stdBatU = 0;

        if (UsbNative.HidD_GetPreparsedData(handle, out IntPtr preparsed) && preparsed != IntPtr.Zero)
        {
            try
            {
                if (UsbNative.HidP_GetCaps(preparsed, out var caps) == UsbNative.HIDP_STATUS_SUCCESS)
                {
                    usagePage = caps.UsagePage;
                    usage = caps.Usage;
                    inLen = caps.InputReportByteLength;
                    outLen = caps.OutputReportByteLength;
                    featLen = caps.FeatureReportByteLength;

                    if (usagePage is 0x0084 or 0x0085)
                    {
                        hasStdBat = true;
                        stdBatUp = usagePage;
                        stdBatU = usage;
                    }
                    else if (caps.NumberFeatureValueCaps > 0 && caps.NumberFeatureValueCaps <= 64)
                    {
                        ushort cnt = caps.NumberFeatureValueCaps;
                        var valCaps = new UsbNative.HIDP_VALUE_CAPS[cnt];
                        if (UsbNative.HidP_GetValueCaps(UsbNative.HidP_Feature, valCaps, ref cnt, preparsed) == UsbNative.HIDP_STATUS_SUCCESS)
                        {
                            for (int i = 0; i < cnt; i++)
                            {
                                var vc = valCaps[i];
                                bool matchesBattery =
                                    (vc.UsagePage == 0x0085 && (vc.IsRange != 0 ? (vc.UsageMin <= 0x0066 && vc.UsageMax >= 0x0066) : vc.UsageMin == 0x0066)) ||
                                    (vc.UsagePage == 0x0006 && (vc.IsRange != 0 ? (vc.UsageMin <= 0x0020 && vc.UsageMax >= 0x0020) : vc.UsageMin == 0x0020));
                                if (matchesBattery)
                                {
                                    hasStdBat = true;
                                    stdBatRepId = vc.ReportID;
                                    stdBatUp = vc.UsagePage;
                                    stdBatU = vc.UsagePage == 0x0085 ? (ushort)0x0066 : (ushort)0x0020;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                UsbNative.HidD_FreePreparsedData(preparsed);
            }
        }

        string prod = ReadHidString(handle, UsbNative.HidD_GetProductString);
        string mfg = ReadHidString(handle, UsbNative.HidD_GetManufacturerString);
        string serial = ReadHidString(handle, UsbNative.HidD_GetSerialNumberString);

        return new HidEndpointInfo(
            path,
            attrs.VendorID,
            attrs.ProductID,
            attrs.VersionNumber,
            usagePage,
            usage,
            inLen,
            outLen,
            featLen,
            prod,
            mfg,
            serial,
            hasStdBat,
            stdBatRepId,
            stdBatUp,
            stdBatU);
    }

    private static string ReadHidString(SafeFileHandle handle, Func<SafeFileHandle, byte[], uint, bool> getter)
    {
        var buf = new byte[256];
        try
        {
            if (!getter(handle, buf, (uint)buf.Length)) return "";
            int nullPair = -1;
            for (int i = 0; i < buf.Length - 1; i += 2)
            {
                if (buf[i] == 0 && buf[i + 1] == 0) { nullPair = i; break; }
            }
            int len = nullPair >= 0 ? nullPair : buf.Length;
            return len > 0 ? Encoding.Unicode.GetString(buf, 0, len).Trim() : "";
        }
        catch { return ""; }
    }

    private static BluetoothDeviceCategory ClassifyUsbPeripheralCategory(ReceiverBucket bucket, string name)
    {
        if (WirelessProtocolDecoders.TryGetExactProfile(bucket.VendorId, bucket.ProductId, out var exact) &&
            exact.DefaultCategory != BluetoothDeviceCategory.Generic)
            return exact.DefaultCategory;

        bool hasMouseEp = bucket.Endpoints.Any(e => e.UsagePage == 0x0001 && e.Usage == 0x0002) ||
                          bucket.ServiceHints.Any(h => h.Equals("Mouse", StringComparison.OrdinalIgnoreCase));
        bool hasKbEp = bucket.Endpoints.Any(e => e.UsagePage == 0x0001 && e.Usage == 0x0006) ||
                       bucket.ServiceHints.Any(h => h.Equals("Keyboard", StringComparison.OrdinalIgnoreCase));
        bool hasGamepadEp = bucket.Endpoints.Any(e => e.UsagePage == 0x0001 && e.Usage is 0x0004 or 0x0005);
        bool hasAudioEp = bucket.Endpoints.Any(e => e.UsagePage == 0x000B) ||
                          bucket.ServiceHints.Any(h => h.Contains("Audio", StringComparison.OrdinalIgnoreCase) || h.Contains("Headset", StringComparison.OrdinalIgnoreCase));

        if (hasGamepadEp) return BluetoothDeviceCategory.Gamepad;
        var byName = BluetoothDeviceClassifier.Classify(name, null, null, null, bucket.ServiceHints);
        if (byName != BluetoothDeviceCategory.Generic) return byName;

        if (hasMouseEp && !hasKbEp) return BluetoothDeviceCategory.Mouse;
        if (hasKbEp && !hasMouseEp) return BluetoothDeviceCategory.Keyboard;
        if (hasMouseEp && hasKbEp) return BluetoothDeviceCategory.Mouse; // Gaming mice often expose a macro keyboard interface!
        if (hasAudioEp) return BluetoothDeviceCategory.Headphones;
        return BluetoothDeviceCategory.Generic;
    }

    private static string PickBestUsbName(ReceiverBucket bucket)
    {
        string? clean = bucket.Names
            .Concat(bucket.BusDescs)
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s) && !IsGenericUsbReceiverName(s))
            .OrderByDescending(s => s.Length)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(clean))
            return clean;

        if (WirelessProtocolDecoders.TryGetExactProfile(bucket.VendorId, bucket.ProductId, out var exact))
            return exact.DefaultModelName;

        return bucket.BusDescs.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
            ?? bucket.Names.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
            ?? $"USB 无线接收器 ({bucket.HardwareKey})";
    }

    private static string PickBestManufacturer(ReceiverBucket bucket)
    {
        string? clean = bucket.Manufacturers
            .Select(s => s.Trim())
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s) &&
                !s.StartsWith("(Standard", StringComparison.OrdinalIgnoreCase) &&
                !s.StartsWith("(标准", StringComparison.OrdinalIgnoreCase) &&
                !s.Equals("Microsoft", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(clean))
            return clean;

        if (WirelessProtocolDecoders.TryGetExactProfile(bucket.VendorId, bucket.ProductId, out var exact))
            return exact.Brand;

        string? inferredThirdParty = WirelessProtocolDecoders.InferThirdPartyBrandFromMetadata(
            string.Join(" ", bucket.Names.Concat(bucket.BusDescs).Concat(bucket.InstanceIds)));
        if (!string.IsNullOrWhiteSpace(inferredThirdParty))
            return inferredThirdParty;

        return bucket.VendorId switch
        {
            WirelessProtocolDecoders.VidLogitech => "Logitech",
            WirelessProtocolDecoders.VidRazer => "Razer",
            WirelessProtocolDecoders.VidAsus => "ASUS ROG",
            WirelessProtocolDecoders.VidCorsair => "Corsair",
            WirelessProtocolDecoders.VidSteelSeries => "SteelSeries",
            WirelessProtocolDecoders.VidHpHyperX or WirelessProtocolDecoders.VidKingstonHyperX => "HyperX",
            WirelessProtocolDecoders.VidRapoo => "Rapoo",
            WirelessProtocolDecoders.VidKeychron => "Keychron",
            WirelessProtocolDecoders.VidBenqZowie => "BenQ ZOWIE",
            WirelessProtocolDecoders.VidEndgameGear => "Endgame Gear",
            WirelessProtocolDecoders.VidSony => "Sony",
            WirelessProtocolDecoders.VidMicrosoft => "Microsoft",
            _ => ""
        };
    }

    private static bool IsGenericUsbReceiverName(string s) =>
        s.Equals("USB Input Device", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("USB 输入设备", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("USB Composite Device", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("USB 复合设备", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("HID-compliant mouse", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("符合 HID 标准的鼠标", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("HID Keyboard Device", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("HID 键盘设备", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("HID-compliant vendor-defined device", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("符合 HID 标准的供应商定义设备", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("HID-compliant consumer control device", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("符合 HID 标准的用户控制设备", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("HID-compliant system controller", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("符合 HID 标准的系统控制器", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("HID-compliant device", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("符合 HID 标准的设备", StringComparison.OrdinalIgnoreCase);

    private static string BuildDiagnosticDescriptor(ReceiverBucket bucket)
    {
        var epSummaries = bucket.Endpoints
            .Select(e => $"UP:{e.UsagePage:X4}/U:{e.Usage:X4}(In:{e.InputReportByteLength}/Out:{e.OutputReportByteLength}/Feat:{e.FeatureReportByteLength})")
            .Distinct()
            .Take(8);
        return $"{bucket.HardwareKey} | Endpoints: {string.Join(", ", epSummaries)}";
    }

    private static List<string> BuildUsbCapabilities(BluetoothDeviceCategory category, bool hasBattery, BluetoothTransportKind transport)
    {
        var list = new List<string>();
        if (category == BluetoothDeviceCategory.Gamepad) list.Add("游戏输入");
        else if (category is BluetoothDeviceCategory.Headphones or BluetoothDeviceCategory.Earbuds) list.Add("无线音频");
        else if (category is BluetoothDeviceCategory.Mouse or BluetoothDeviceCategory.Keyboard) list.Add("键鼠输入");

        string bandTag = transport switch
        {
            BluetoothTransportKind.UsbWireless24G => "2.4G 无线",
            BluetoothTransportKind.UsbWireless58G => "5.8G 无线",
            BluetoothTransportKind.UsbWirelessNearLink => "星闪无线",
            BluetoothTransportKind.UsbWirelessBolt => "Bolt 无线",
            _ => "USB 接收器"
        };
        list.Add(bandTag);
        if (hasBattery) list.Add("电量显示");
        return list;
    }

    private static List<string> AppendSource(List<string> existing, string src)
    {
        if (string.IsNullOrWhiteSpace(src)) return existing;
        var next = existing.ToList();
        if (!next.Contains(src, StringComparer.OrdinalIgnoreCase))
            next.Add(src);
        return next;
    }

    public static bool TryParseVidPid(string instanceId, out ushort vid, out ushort pid)
    {
        vid = 0;
        pid = 0;
        var m = VidPidRegex().Match(instanceId ?? "");
        if (!m.Success) return false;
        return ushort.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vid) &&
               ushort.TryParse(m.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out pid);
    }

    [GeneratedRegex(@"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VidPidRegex();

    // ==================== Overlapped Non-Blocking HID I/O Session ====================

    private sealed class HidOverlappedSession : IDisposable
    {
        private readonly SafeFileHandle _handle;
        private readonly bool _canWrite;

        private HidOverlappedSession(SafeFileHandle handle, bool canWrite)
        {
            _handle = handle;
            _canWrite = canWrite;
        }

        public static HidOverlappedSession? TryOpen(string devicePath, bool writeAccess)
        {
            uint access = UsbNative.GENERIC_READ | (writeAccess ? UsbNative.GENERIC_WRITE : 0);
            var h = UsbNative.CreateFileW(
                devicePath,
                access,
                UsbNative.FILE_SHARE_READ | UsbNative.FILE_SHARE_WRITE,
                IntPtr.Zero,
                UsbNative.OPEN_EXISTING,
                UsbNative.FILE_FLAG_OVERLAPPED,
                IntPtr.Zero);

            if (h.IsInvalid)
            {
                h.Dispose();
                return null;
            }
            return new HidOverlappedSession(h, writeAccess);
        }

        public void FlushInputQueue()
        {
            try { UsbNative.HidD_FlushQueue(_handle); } catch { }
        }

        public bool SetFeature(byte[] report)
        {
            if (!_canWrite) return false;
            return UsbNative.HidD_SetFeature(_handle, report, (uint)report.Length);
        }

        public bool GetFeature(byte[] buffer)
        {
            return UsbNative.HidD_GetFeature(_handle, buffer, (uint)buffer.Length);
        }

        public unsafe bool WriteReport(byte[] report, int timeoutMs)
        {
            if (!_canWrite) return false;
            using var ev = new ManualResetEvent(false);
            var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
            fixed (byte* pBuf = report)
            {
                bool ok = UsbNative.WriteFile(_handle, pBuf, (uint)report.Length, out _, &ov);
                if (ok) return true;
                int err = Marshal.GetLastWin32Error();
                if (err != UsbNative.ERROR_IO_PENDING) return false;

                if (!ev.WaitOne(timeoutMs))
                {
                    UsbNative.CancelIoEx(_handle, &ov);
                    ev.WaitOne(50);
                    return false;
                }
                return UsbNative.GetOverlappedResult(_handle, &ov, out uint written, false) && written > 0;
            }
        }

        public unsafe byte[]? ReadReport(int bufferLength, int timeoutMs)
        {
            var buf = new byte[Math.Max(1, bufferLength)];
            using var ev = new ManualResetEvent(false);
            var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
            fixed (byte* pBuf = buf)
            {
                bool ok = UsbNative.ReadFile(_handle, pBuf, (uint)buf.Length, out uint readNow, &ov);
                if (ok && readNow > 0)
                    return readNow == buf.Length ? buf : buf[..(int)readNow];

                int err = Marshal.GetLastWin32Error();
                if (err != UsbNative.ERROR_IO_PENDING) return null;

                if (!ev.WaitOne(timeoutMs))
                {
                    UsbNative.CancelIoEx(_handle, &ov);
                    ev.WaitOne(50);
                    return null;
                }
                if (!UsbNative.GetOverlappedResult(_handle, &ov, out uint readAsync, false) || readAsync == 0)
                    return null;
                return readAsync == buf.Length ? buf : buf[..(int)readAsync];
            }
        }

        public void Dispose() => _handle.Dispose();
    }

    // ==================== Native Win32 Interop (CfgMgr32 / SetupAPI / Hid / Kernel32 / XInput) ====================

    private static class XInputNative
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct XINPUT_GAMEPAD
        {
            public ushort wButtons;
            public byte bLeftTrigger;
            public byte bRightTrigger;
            public short sThumbLX;
            public short sThumbLY;
            public short sThumbRX;
            public short sThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XINPUT_STATE
        {
            public uint dwPacketNumber;
            public XINPUT_GAMEPAD Gamepad;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XINPUT_BATTERY_INFORMATION
        {
            public byte BatteryType;
            public byte BatteryLevel;
        }

        [DllImport("xinput1_4.dll", ExactSpelling = true)]
        public static extern uint XInputGetState(uint dwUserIndex, out XINPUT_STATE pState);

        [DllImport("xinput1_4.dll", ExactSpelling = true)]
        public static extern uint XInputGetBatteryInformation(uint dwUserIndex, byte devType, out XINPUT_BATTERY_INFORMATION pBatteryInformation);
    }

    private static class UsbNative
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 0x00000001;
        public const uint FILE_SHARE_WRITE = 0x00000002;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        public const int ERROR_IO_PENDING = 997;

        public const uint DIGCF_PRESENT = 0x00000002;
        public const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        public const int HIDP_STATUS_SUCCESS = 0x00110000;
        public const int HidP_Feature = 2;

        private const uint CR_SUCCESS = 0x00000000;
        private const uint CR_BUFFER_SMALL = 0x0000001A;
        private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x00000001;
        private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
        private const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;

        private const uint DEVPROP_TYPE_BYTE = 0x00000003;
        private const uint DEVPROP_TYPE_UINT32 = 0x00000007;
        private const uint DEVPROP_TYPE_GUID = 0x0000000D;
        private const uint DEVPROP_TYPE_BOOLEAN = 0x00000011;
        private const uint DEVPROP_TYPE_STRING = 0x00000012;

        [StructLayout(LayoutKind.Sequential)]
        public readonly struct DEVPROPKEY
        {
            public readonly Guid FmtId;
            public readonly uint Pid;
            public DEVPROPKEY(string guid, uint pid) { FmtId = new Guid(guid); Pid = pid; }
        }

        public static readonly DEVPROPKEY DevPKeyDeviceDesc = new("{A45C254E-DF1C-4EFD-8020-67D146A850E0}", 2);
        public static readonly DEVPROPKEY DevPKeyClass = new("{A45C254E-DF1C-4EFD-8020-67D146A850E0}", 9);
        public static readonly DEVPROPKEY DevPKeyManufacturer = new("{A45C254E-DF1C-4EFD-8020-67D146A850E0}", 13);
        public static readonly DEVPROPKEY DevPKeyFriendlyName = new("{A45C254E-DF1C-4EFD-8020-67D146A850E0}", 14);
        public static readonly DEVPROPKEY DevPKeyBusReportedDeviceDesc = new("{540B947E-8B40-45BC-A8A2-6A0B894CBDA2}", 4);
        public static readonly DEVPROPKEY DevPKeyName = new("{B725F130-47EF-101A-A5F1-02608C9EEBAC}", 10);
        public static readonly DEVPROPKEY DevPKeyContainerId = new("{8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C}", 2);
        public static readonly DEVPROPKEY DevPKeyParent = new("{4340A6C5-93FA-4706-972C-7B648008A5A7}", 8);
        public static readonly DEVPROPKEY DevPKeyBatteryLevel = new("{104EA319-6EE2-4701-BD47-8DDBF425BBE5}", 2);
        public static readonly DEVPROPKEY DevPKeyBatteryPlusCharging = new("{104EA319-6EE2-4701-BD47-8DDBF425BBE5}", 3);

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDD_ATTRIBUTES
        {
            public uint Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Explicit, Size = 72)]
        public struct HIDP_VALUE_CAPS
        {
            [FieldOffset(0)] public ushort UsagePage;
            [FieldOffset(2)] public byte ReportID;
            [FieldOffset(12)] public byte IsRange;
            [FieldOffset(56)] public ushort UsageMin;
            [FieldOffset(58)] public ushort UsageMax;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_DevNode_PropertyW(
            uint dnDevInst, in DEVPROPKEY propertyKey, out uint propertyType,
            [Out] byte[]? propertyBuffer, ref uint propertyBufferSize, uint ulFlags);

        [DllImport("hid.dll")]
        public static extern void HidD_GetHidGuid(out Guid hidGuid);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("hid.dll")]
        public static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

        [DllImport("hid.dll")]
        public static extern int HidP_GetValueCaps(int reportType, [Out] HIDP_VALUE_CAPS[] valueCaps, ref ushort valueCapsLength, IntPtr preparsedData);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_GetProductString(SafeFileHandle hidDeviceObject, [Out] byte[] buffer, uint bufferLength);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_GetManufacturerString(SafeFileHandle hidDeviceObject, [Out] byte[] buffer, uint bufferLength);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_GetSerialNumberString(SafeFileHandle hidDeviceObject, [Out] byte[] buffer, uint bufferLength);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_GetFeature(SafeFileHandle hidDeviceObject, [Out] byte[] reportBuffer, uint reportBufferLength);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_FlushQueue(SafeFileHandle hidDeviceObject);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid,
            uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceInterfaceDetailW(
            IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
            IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
            out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern unsafe bool WriteFile(
            SafeFileHandle hFile, byte* lpBuffer, uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten, NativeOverlapped* lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern unsafe bool ReadFile(
            SafeFileHandle hFile, byte* lpBuffer, uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead, NativeOverlapped* lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern unsafe bool GetOverlappedResult(
            SafeFileHandle hFile, NativeOverlapped* lpOverlapped, out uint lpNumberOfBytesTransferred,
            [MarshalAs(UnmanagedType.Bool)] bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern unsafe bool CancelIoEx(SafeFileHandle hFile, NativeOverlapped* lpOverlapped);

        public static List<string> GetPresentDeviceInstanceIds(string enumerator)
        {
            var list = new List<string>();
            uint flags = CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT;
            if (CM_Get_Device_ID_List_SizeW(out uint len, enumerator, flags) != CR_SUCCESS || len <= 1)
                return list;
            var buf = new char[len];
            if (CM_Get_Device_ID_ListW(enumerator, buf, len, flags) != CR_SUCCESS)
                return list;
            int start = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i] == '\0')
                {
                    if (i > start) list.Add(new string(buf, start, i - start));
                    else break;
                    start = i + 1;
                }
            }
            return list;
        }

        public static bool TryLocatePresentDevNode(string instanceId, out uint devInst) =>
            CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS;

        private static bool TryReadRawProperty(uint devInst, in DEVPROPKEY key, out uint propType, out byte[] data)
        {
            propType = 0;
            data = Array.Empty<byte>();
            uint size = 0;
            uint cr = CM_Get_DevNode_PropertyW(devInst, in key, out propType, null, ref size, 0);
            if ((cr != CR_BUFFER_SMALL && cr != CR_SUCCESS) || size == 0 || size > 65536)
                return false;
            var buf = new byte[size];
            cr = CM_Get_DevNode_PropertyW(devInst, in key, out propType, buf, ref size, 0);
            if (cr != CR_SUCCESS || size == 0) return false;
            data = size == buf.Length ? buf : buf[..(int)size];
            return true;
        }

        public static string? ReadStringProperty(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data) || type != DEVPROP_TYPE_STRING)
                return null;
            string s = Encoding.Unicode.GetString(data).TrimEnd('\0').Trim();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        public static string? ReadGuidProperty(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data) || type != DEVPROP_TYPE_GUID || data.Length < 16)
                return null;
            return new Guid(data.AsSpan(0, 16)).ToString("B");
        }

        public static bool? ReadBoolProperty(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data) || type != DEVPROP_TYPE_BOOLEAN || data.Length < 1)
                return null;
            return data[0] != 0;
        }

        public static int? ReadBatteryPercentProperty(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data)) return null;
            int val = type switch
            {
                DEVPROP_TYPE_BYTE when data.Length >= 1 => data[0],
                DEVPROP_TYPE_UINT32 when data.Length >= 4 => unchecked((int)BitConverter.ToUInt32(data, 0)),
                _ => -1
            };
            return val is >= 0 and <= 100 ? val : null;
        }
    }
}
