using System.Management;
using System.Runtime.InteropServices;
using Mechrevo.Contracts;

namespace Mechrevo.Hardware.Core;

public interface IEcTransport
{
    bool IsAvailable { get; }
    bool NativeIoctlAvailable => IsAvailable;
    bool BiosWmiAvailable => false;
    bool TryReadByte(ushort address, out byte value);
    bool TryWriteByte(ushort address, byte value);
}

public interface IUefiTransport
{
    bool IsAvailable { get; }
    bool TryReadStruct(out UniwillNvramStruct data, out int rawSize);
    bool TryWriteStruct(in UniwillNvramStruct data, int expectedSize);
    bool TryReadRawBytes(out byte[] rawBytes, out int rawSize)
    {
        rawBytes = Array.Empty<byte>();
        rawSize = 0;
        return false;
    }
}

/// <summary>
/// Byte-exact mirror of OEM NVRAM_STRUCT stored under UEFI variable
/// "UniWillVariable" ({9f33f85c-13ca-4fd1-9c4a-96217722c593}).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct UniwillNvramStruct
{
    public uint OemBoardSsid;
    public ushort SupportByte;
    public byte ProjectID;
    public byte KeyboardType;
    public byte CustomerList;
    public byte RGBLightbarMode;
    public byte RGBLightbarMode_R;
    public byte RGBLightbarMode_G;
    public byte RGBLightbarMode_B;
    public byte ColorCalibrationSupport;
    public byte TDRdata;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] RGBKeyboard1A;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] RGBKeyboard08;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] SmartLightbar1A;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] SmartLightbar08;
    public byte PowerMode;
    public byte BatteryLimitation;
    public byte ChargeMaximumLimit;
    public byte ChargeMinimumLimit;
    public byte MemoryOverClockSwitch;
    public ushort ICpuCoreVoltageValue;
    public ushort ICpuCoreVoltageMaximum;
    public ushort ICpuCoreVoltageMinimum;
    public ushort ICpuCoreVoltageOffsetValue;
    public ushort ICpuCoreVoltageOffsetMaximum;
    public ushort ICpuCoreVoltageOffsetMinimum;
    public ushort ICpuTauValue;
    public byte ACpuOverClockSupport;
    public uint ACpuFreqValue;
    public uint ACpuFreqValueMaximum;
    public uint ACpuFreqValueMinimum;
    public uint ACpuVoltageValue;
    public uint ACpuVoltageValueMaximum;
    public uint ACpuVoltageValueMinimum;
    public byte OverClockRecoveryFlag;
    public byte ApExistFlag;
    public byte ACRecoverySupport;
    public byte ACRecoveryStatus;
    public byte MemoryOverClockSupport;
    public byte ApUseFlag;
    public byte OemDisplayMode;
    public ushort ICpuCoreVoltageOffsetNegativeValue;
    public byte ICpuCoreVoltageOffsetRangeType;
    public byte FnKeyStatus;
    public uint AudioCodecID;
    public byte PowerPhase;
    public byte ICpuCoreVoltageOffsetSupport;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 76)] public byte[] Reserved;
}

public sealed class NativeAcpiEcTransport : IEcTransport
{
    private bool _nativeAvailable;
    private bool _wmiAvailable;
    private readonly object _wmiLock = new();

    public NativeAcpiEcTransport()
    {
        try
        {
            // Verify ACPIDriver actually responds to a real read (not just CreateFile handle open)
            _nativeAvailable = NativeBridge.McAcpiIsAvailable() == 1 && NativeBridge.McAcpiReadEc(EcRegisterMap.ProjectId, out _) == 1;
        }
        catch { _nativeAvailable = false; }
        // Always probe BIOS WMI AcpiTest_MULong as resilient fallback even if ACPIDriver is present
        _wmiAvailable = TryWmiProbe();
    }

    public bool IsAvailable => _nativeAvailable || _wmiAvailable;
    public bool NativeIoctlAvailable => _nativeAvailable;
    public bool BiosWmiAvailable => _wmiAvailable;

    public bool TryReadByte(ushort address, out byte value)
    {
        value = 0;
        if (_nativeAvailable)
        {
            try
            {
                if (NativeBridge.McAcpiReadEc(address, out value) == 1) return true;
            }
            catch { }
        }
        if (!_wmiAvailable) _wmiAvailable = TryWmiProbe();
        return _wmiAvailable && TryWmiRead(address, out value);
    }

    public bool TryWriteByte(ushort address, byte value)
    {
        if (_nativeAvailable)
        {
            try
            {
                if (NativeBridge.McAcpiWriteEc(address, value) == 1) return true;
            }
            catch { }
        }
        if (!_wmiAvailable) _wmiAvailable = TryWmiProbe();
        return _wmiAvailable && TryWmiWrite(address, value);
    }

    private bool TryWmiProbe() => TryWmiRead(EcRegisterMap.ProjectId, out _);

    private bool TryWmiRead(ushort address, out byte value)
    {
        value = 0;
        lock (_wmiLock)
        {
            try
            {
                using var mo = new ManagementObject(@"root\WMI", "AcpiTest_MULong.InstanceName='ACPI\\PNP0C14\\1_1'", null);
                using var inParams = mo.GetMethodParameters("GetSetULong");
                inParams["Data"] = 0x10000000000UL + address;
                using var outParams = mo.InvokeMethod("GetSetULong", inParams, null);
                if (outParams?["Return"] is not null)
                {
                    value = (byte)(Convert.ToUInt64(outParams["Return"]) & 0xFF);
                    return true;
                }
            }
            catch { }
            return false;
        }
    }

    private bool TryWmiWrite(ushort address, byte value)
    {
        lock (_wmiLock)
        {
            try
            {
                using var mo = new ManagementObject(@"root\WMI", "AcpiTest_MULong.InstanceName='ACPI\\PNP0C14\\1_1'", null);
                using var inParams = mo.GetMethodParameters("GetSetULong");
                inParams["Data"] = ((ulong)value << 16) + address;
                mo.InvokeMethod("GetSetULong", inParams, null);
                return true;
            }
            catch { return false; }
        }
    }
}

public sealed class NativeUefiTransport : IUefiTransport
{
    public bool IsAvailable
    {
        get
        {
            try { return TryReadStruct(out _, out var sz) && sz > 0; }
            catch { return false; }
        }
    }

    public bool TryReadRawBytes(out byte[] rawBytes, out int rawSize)
    {
        rawBytes = Array.Empty<byte>();
        rawSize = 0;
        try
        {
            int structSize = Marshal.SizeOf<UniwillNvramStruct>();
            byte[] buf = new byte[Math.Max(512, structSize)];
            if (NativeBridge.McUefiReadUniwillVar(buf, buf.Length, out rawSize) != 1 || rawSize <= 0)
                return false;
            int copyLen = Math.Min(rawSize, buf.Length);
            rawBytes = new byte[copyLen];
            Array.Copy(buf, rawBytes, copyLen);
            return true;
        }
        catch { return false; }
    }

    public bool TryReadStruct(out UniwillNvramStruct data, out int rawSize)
    {
        data = default;
        rawSize = 0;
        try
        {
            int structSize = Marshal.SizeOf<UniwillNvramStruct>();
            byte[] buf = new byte[Math.Max(512, structSize)];
            if (NativeBridge.McUefiReadUniwillVar(buf, buf.Length, out rawSize) != 1 || rawSize < structSize)
            {
                return false;
            }
            IntPtr ptr = Marshal.AllocHGlobal(structSize);
            try
            {
                Marshal.Copy(buf, 0, ptr, structSize);
                data = Marshal.PtrToStructure<UniwillNvramStruct>(ptr);
                return true;
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        catch { return false; }
    }

    public bool TryWriteStruct(in UniwillNvramStruct data, int expectedSize)
    {
        try
        {
            int structSize = Marshal.SizeOf<UniwillNvramStruct>();
            if (expectedSize <= 0 || expectedSize < structSize) return false;
            // Read current full buffer first so trailing bytes beyond structSize are preserved byte-for-byte
            byte[] fullBuf = new byte[expectedSize];
            if (NativeBridge.McUefiReadUniwillVar(fullBuf, fullBuf.Length, out int readLen) != 1 || readLen != expectedSize)
            {
                return false;
            }
            IntPtr ptr = Marshal.AllocHGlobal(structSize);
            try
            {
                Marshal.StructureToPtr(data, ptr, false);
                Marshal.Copy(ptr, fullBuf, 0, structSize);
            }
            finally { Marshal.FreeHGlobal(ptr); }
            return NativeBridge.McUefiWriteUniwillVar(fullBuf, expectedSize) == 1;
        }
        catch { return false; }
    }
}

/// <summary>
/// Four Hardware Safety Guardrails mandated by the architecture:
/// 1. BSOD / EventID 41 &amp; BIOS OverClockRecoveryFlag automatic rollback
/// 2. On-battery high-power OC / Turbo lock
/// 3. RAM Fan 1.5 monotonic curve &amp; &gt;=85C anti-overheat thermal floor
/// 4. UEFI NVRAM MUX write size-match verification &amp; explicit confirmation
/// </summary>
public static class SafetyGuardrails
{
    public const int MinimumDutyAt85C = 65;
    public const int MinimumDutyAt90C = 80;
    public const int MinimumDutyAt95C = 92;

    public static List<FanCurvePoint> SanitizeFanCurve(IReadOnlyList<FanCurvePoint> input, bool enforceSafetyFloor)
    {
        var list = input.OrderBy(p => p.Index).Select(p => p with { DutyPercent = (byte)Math.Clamp((int)p.DutyPercent, 0, 100) }).ToList();
        if (!enforceSafetyFloor || list.Count == 0) return list;

        for (int i = 0; i < list.Count; i++)
        {
            var pt = list[i];
            byte duty = pt.DutyPercent;
            if (pt.UpTempC >= 95) duty = Math.Max(duty, (byte)MinimumDutyAt95C);
            else if (pt.UpTempC >= 90) duty = Math.Max(duty, (byte)MinimumDutyAt90C);
            else if (pt.UpTempC >= 85) duty = Math.Max(duty, (byte)MinimumDutyAt85C);
            if (i > 0 && duty < list[i - 1].DutyPercent) duty = list[i - 1].DutyPercent;
            list[i] = pt with { DutyPercent = duty };
        }
        return list;
    }

    public static (int Pl1, int Pl2, int Pl4) SanitizePowerLimits(int pl1, int pl2, int pl4)
    {
        int c1 = Math.Clamp(pl1, 15, 140);
        int c2 = Math.Clamp(Math.Max(pl2, c1), c1, 165);
        int c4 = Math.Clamp(Math.Max(pl4, c2), c2, 250);
        return (c1, c2, c4);
    }

    public static (bool Allowed, OperatingMode EffectiveMode, string Notice) EvaluateBatteryModeGuard(
        OperatingMode requestedMode, bool onBattery)
    {
        if (onBattery && (requestedMode == OperatingMode.Turbo || requestedMode == OperatingMode.Custom))
        {
            return (false, OperatingMode.Balanced, "离电保护护栏已生效：电池模式下禁用狂暴/自定义超频，已自动保持均衡模式。");
        }
        return (true, requestedMode, string.Empty);
    }

    public static (bool ShouldRollback, DateTime? LastBsodUtc) CheckAbnormalShutdownEvent(DateTime? lastRestoredUtc)
    {
        try
        {
            var query = new System.Diagnostics.Eventing.Reader.EventLogQuery(
                "System",
                System.Diagnostics.Eventing.Reader.PathType.LogName,
                "*[System[EventID=41]]")
            {
                ReverseDirection = true
            };
            using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(query);
            using var record = reader.ReadEvent();
            if (record?.TimeCreated is DateTime created)
            {
                var utc = created.ToUniversalTime();
                bool newer = lastRestoredUtc is null ? (DateTime.UtcNow - utc) < TimeSpan.FromMinutes(15) : utc > lastRestoredUtc.Value;
                return (newer, utc);
            }
        }
        catch { }
        return (false, null);
    }
}
