using System.Runtime.InteropServices;
using Mechrevo.Contracts;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Gaming.Input;

namespace Mechrevo.Hardware.Core;

/// <summary>
/// Pure, deterministic short-sleep grace retention policy for Stage 2 USB L2 wireless peripherals (ADR-0012).
/// Prevents transient single-poll HID contention or brief wireless mouse idle sleep from immediately
/// flickering or hiding the taskbar peripheral battery strip, while honestly transitioning to Offline
/// once consecutive misses and minimum grace age are confirmed (or immediately when the USB receiver is unplugged).
/// </summary>
public sealed class WirelessL2GraceTracker
{
    private sealed class DeviceGraceState
    {
        public BluetoothDeviceSnapshot LastGood { get; set; } = null!;
        public int ConsecutiveMisses { get; set; }
        public DateTime FirstMissUtc { get; set; }
    }

    private readonly Dictionary<string, DeviceGraceState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxConsecutiveMisses;
    private readonly TimeSpan _minConfirmWindow;
    private readonly TimeSpan _maxGraceDuration;

    public WirelessL2GraceTracker(
        int maxConsecutiveMisses = 2,
        TimeSpan? minConfirmWindow = null,
        TimeSpan? maxGraceDuration = null)
    {
        _maxConsecutiveMisses = Math.Max(1, maxConsecutiveMisses);
        _minConfirmWindow = minConfirmWindow ?? TimeSpan.FromSeconds(25);
        _maxGraceDuration = maxGraceDuration ?? TimeSpan.FromSeconds(90);
    }

    /// <summary>
    /// Applies grace retention to freshly probed Stage 2 USB wireless snapshots against the set of
    /// physical USB receivers still present in Stage 1.
    /// </summary>
    public List<BluetoothDeviceSnapshot> Apply(
        IReadOnlyList<BluetoothDeviceSnapshot> stage2UsbDevices,
        IReadOnlyCollection<string> presentReceiverIds,
        DateTime? nowUtc = null)
    {
        DateTime now = nowUtc ?? DateTime.UtcNow;

        // Immediately purge any device whose physical USB receiver was unplugged
        var staleKeys = _states.Keys
            .Where(id => !IsReceiverStillPresent(id, presentReceiverIds))
            .ToList();
        foreach (string key in staleKeys)
            _states.Remove(key);

        var output = new List<BluetoothDeviceSnapshot>(stage2UsbDevices.Count);
        foreach (var dev in stage2UsbDevices)
        {
            if (!dev.IsUsbWireless || BluetoothDeviceService.IsLiveXboxWirelessId(dev.Id))
            {
                output.Add(dev);
                continue;
            }

            if (dev.EffectiveConnectionState == WirelessConnectionState.Connected && dev.BatteryPercent.HasValue)
            {
                _states[dev.Id] = new DeviceGraceState
                {
                    LastGood = dev,
                    ConsecutiveMisses = 0,
                    FirstMissUtc = DateTime.MinValue
                };
                output.Add(dev);
                continue;
            }

            if (!IsReceiverStillPresent(dev.Id, presentReceiverIds) || !_states.TryGetValue(dev.Id, out var state))
            {
                output.Add(dev);
                continue;
            }

            if (state.ConsecutiveMisses == 0)
                state.FirstMissUtc = now;

            state.ConsecutiveMisses++;
            TimeSpan elapsed = now - state.FirstMissUtc;
            bool confirmedOffline =
                elapsed >= _maxGraceDuration ||
                (state.ConsecutiveMisses >= _maxConsecutiveMisses && elapsed >= _minConfirmWindow);

            if (confirmedOffline)
            {
                _states.Remove(dev.Id);
                output.Add(dev);
                continue;
            }

            // Within grace window: preserve last confirmed connected snapshot to suppress single-miss flicker
            output.Add(dev.EffectiveConnectionState == WirelessConnectionState.Connected
                ? dev with
                {
                    BatteryPercent = state.LastGood.BatteryPercent,
                    LastKnownBatteryPercent = state.LastGood.LastKnownBatteryPercent,
                    IsCharging = state.LastGood.IsCharging,
                    BatterySource = string.IsNullOrEmpty(dev.BatterySource) ? state.LastGood.BatterySource : dev.BatterySource
                }
                : state.LastGood);
        }

        return output;
    }

    public void Reset() => _states.Clear();

    private static bool IsReceiverStillPresent(string deviceId, IReadOnlyCollection<string> presentReceiverIds)
    {
        foreach (string rxId in presentReceiverIds)
        {
            if (deviceId.Equals(rxId, StringComparison.OrdinalIgnoreCase) ||
                deviceId.StartsWith(rxId + ":slot", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

/// <summary>
/// Unified Session-1 event monitor for wireless peripheral topology changes (ADR-0012):
/// combines kernel PnP CM_Register_Notification (HID / USB / XUSB / Bluetooth radio &amp; BLE interfaces),
/// Windows.Gaming.Input.Gamepad arrival/removal, WinRT Classic &amp; BLE AEP watchers (with initial-enumeration
/// gating and Stopped auto-recovery), and system resume notification.
/// </summary>
public sealed class WirelessDeviceEventMonitor : IDisposable
{
    private const uint CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE = 0;
    private const uint CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL = 0;
    private const uint CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL = 1;
    private const uint CR_SUCCESS = 0;
    private const uint DEVICE_NOTIFY_CALLBACK = 2;
    private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const uint PBT_APMRESUMESUSPEND = 0x0007;

    private static readonly Guid[] WatchedInterfaceGuids =
    {
        new("4D1E55B2-F16F-11CF-88CB-001111000030"), // GUID_DEVINTERFACE_HID
        new("A5DCBF10-6530-11D2-901F-00C04FB951ED"), // GUID_DEVINTERFACE_USB_DEVICE
        new("EC87F1E3-C13B-4100-B5F7-8B84D54260CB"), // GUID_DEVINTERFACE_XUSB (Xbox wireless/wired)
        new("0850302A-B344-4FDA-9BE9-90576B8D46F0"), // GUID_BTHPORT_DEVICE_INTERFACE
        new("781AEE18-7733-4CE4-ADD0-91F41C67B592")  // GUID_BLUETOOTHLE_DEVICE_INTERFACE
    };

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint CmNotifyCallback(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential, Size = 416)]
    private struct CM_NOTIFY_FILTER
    {
        public uint cbSize;
        public uint Flags;
        public uint FilterType;
        public uint Reserved;
        public Guid ClassGuid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("CfgMgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Register_Notification(
        ref CM_NOTIFY_FILTER pFilter,
        IntPtr pContext,
        CmNotifyCallback pCallback,
        out IntPtr pNotifyContext);

    [DllImport("CfgMgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Unregister_Notification(IntPtr NotifyContext);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint Flags,
        ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS Recipient,
        out IntPtr RegistrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr RegistrationHandle);

    private readonly Action<bool> _onChanged;
    private readonly CmNotifyCallback _cmCallback;
    private readonly DeviceNotifyCallbackRoutine _powerCallback;
    private readonly List<IntPtr> _cmHandles = new();

    private IntPtr _powerNotifyHandle;
    private DeviceWatcher? _classicWatcher;
    private DeviceWatcher? _bleWatcher;
    private volatile bool _classicEnumerated;
    private volatile bool _bleEnumerated;
    private volatile bool _disposed;

    public WirelessDeviceEventMonitor(Action<bool> onChanged)
    {
        _onChanged = onChanged;
        _cmCallback = OnCmNotify;
        _powerCallback = OnPowerNotify;
    }

    public void Start()
    {
        if (_disposed) return;

        StartKernelInterfaceNotifications();
        StartPowerResumeNotification();
        StartGamepadEvents();
        StartBluetoothAepWatchers();
    }

    private void StartKernelInterfaceNotifications()
    {
        foreach (var guid in WatchedInterfaceGuids)
        {
            try
            {
                var filter = new CM_NOTIFY_FILTER
                {
                    cbSize = 416,
                    Flags = 0,
                    FilterType = CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE,
                    Reserved = 0,
                    ClassGuid = guid
                };
                if (CM_Register_Notification(ref filter, IntPtr.Zero, _cmCallback, out IntPtr handle) == CR_SUCCESS && handle != IntPtr.Zero)
                    _cmHandles.Add(handle);
            }
            catch { }
        }
    }

    private void StartPowerResumeNotification()
    {
        try
        {
            var param = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_powerCallback),
                Context = IntPtr.Zero
            };
            PowerRegisterSuspendResumeNotification(DEVICE_NOTIFY_CALLBACK, ref param, out _powerNotifyHandle);
        }
        catch { }
    }

    private void StartGamepadEvents()
    {
        try
        {
            Gamepad.GamepadAdded += OnGamepadAdded;
            Gamepad.GamepadRemoved += OnGamepadRemoved;
            RawGameController.RawGameControllerAdded += OnRawGameControllerAdded;
            RawGameController.RawGameControllerRemoved += OnRawGameControllerRemoved;
            // Warm up WinRT WGI enumeration (~100ms async init) so the first wireless snapshot reads Xbox telemetry immediately.
            _ = RawGameController.RawGameControllers.Count;
        }
        catch { }
    }

    private void StartBluetoothAepWatchers()
    {
        StartSingleAepWatcher(isBle: false);
        StartSingleAepWatcher(isBle: true);
    }

    private void StartSingleAepWatcher(bool isBle)
    {
        if (_disposed) return;
        try
        {
            string selector = isBle
                ? BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)
                : BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var watcher = DeviceInformation.CreateWatcher(
                selector,
                new[] { "System.Devices.Aep.IsConnected" },
                DeviceInformationKind.AssociationEndpoint);

            if (isBle)
            {
                _bleEnumerated = false;
                _bleWatcher = watcher;
            }
            else
            {
                _classicEnumerated = false;
                _classicWatcher = watcher;
            }

            watcher.EnumerationCompleted += (_, _) =>
            {
                if (isBle) _bleEnumerated = true;
                else _classicEnumerated = true;
            };
            watcher.Added += (_, _) =>
            {
                bool ready = isBle ? _bleEnumerated : _classicEnumerated;
                if (ready) Notify(needsSettleRetry: true);
            };
            watcher.Updated += (_, _) => Notify(needsSettleRetry: true);
            watcher.Removed += (_, _) => Notify(needsSettleRetry: false);
            watcher.Stopped += (_, _) => ScheduleWatcherRestart(isBle);
            watcher.Start();
        }
        catch { }
    }

    private void ScheduleWatcherRestart(bool isBle)
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500).ConfigureAwait(false);
            if (_disposed) return;
            var current = isBle ? _bleWatcher : _classicWatcher;
            if (current is not null && current.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                return;
            StartSingleAepWatcher(isBle);
        });
    }

    private uint OnCmNotify(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize)
    {
        if (_disposed) return 0;
        if (action == CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL)
            Notify(needsSettleRetry: true);
        else if (action == CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL)
            Notify(needsSettleRetry: false);
        return 0;
    }

    private uint OnPowerNotify(IntPtr context, uint type, IntPtr setting)
    {
        if (_disposed) return 0;
        if (type is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND)
        {
            ScheduleWatcherRestart(isBle: false);
            ScheduleWatcherRestart(isBle: true);
            Notify(needsSettleRetry: true);
        }
        return 0;
    }

    private void OnGamepadAdded(object? sender, Gamepad e) => Notify(needsSettleRetry: true);
    private void OnGamepadRemoved(object? sender, Gamepad e) => Notify(needsSettleRetry: false);
    private void OnRawGameControllerAdded(object? sender, RawGameController e) => Notify(needsSettleRetry: true);
    private void OnRawGameControllerRemoved(object? sender, RawGameController e) => Notify(needsSettleRetry: false);

    private void Notify(bool needsSettleRetry)
    {
        if (_disposed) return;
        try { _onChanged(needsSettleRetry); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            Gamepad.GamepadAdded -= OnGamepadAdded;
            Gamepad.GamepadRemoved -= OnGamepadRemoved;
            RawGameController.RawGameControllerAdded -= OnRawGameControllerAdded;
            RawGameController.RawGameControllerRemoved -= OnRawGameControllerRemoved;
        }
        catch { }

        foreach (IntPtr handle in _cmHandles)
        {
            try { CM_Unregister_Notification(handle); } catch { }
        }
        _cmHandles.Clear();

        if (_powerNotifyHandle != IntPtr.Zero)
        {
            try { PowerUnregisterSuspendResumeNotification(_powerNotifyHandle); } catch { }
            _powerNotifyHandle = IntPtr.Zero;
        }

        StopWatcher(ref _classicWatcher);
        StopWatcher(ref _bleWatcher);
    }

    private static void StopWatcher(ref DeviceWatcher? watcher)
    {
        if (watcher is null) return;
        try
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                watcher.Stop();
        }
        catch { }
        watcher = null;
    }
}
