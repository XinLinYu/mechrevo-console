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

public enum UefiFailureKind
{
    None = 0,
    PrivilegeDenied = 1,
    NotFound = 2,
    UnsupportedFirmware = 3,
    InsufficientBuffer = 4,
    TooSmallPayload = 5,
    UnknownError = 6
}

public readonly record struct UefiReadResult(
    bool Success,
    int RawSize,
    uint Win32Error,
    UefiFailureKind FailureKind,
    int BufferSizeUsed = 0);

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

    UefiReadResult TryReadRawBytesDetailed(out byte[] rawBytes)
    {
        if (TryReadRawBytes(out rawBytes, out int rawSize) && rawSize > 0)
        {
            return new UefiReadResult(true, rawSize, 0, UefiFailureKind.None, rawBytes.Length);
        }
        if (TryReadStruct(out _, out int structSize) && structSize > 0)
        {
            return new UefiReadResult(true, structSize, 0, UefiFailureKind.None, structSize);
        }
        return new UefiReadResult(false, rawSize, 0, UefiFailureKind.UnknownError, 0);
    }

    UefiReadResult TryReadVariableByGuid(string name, string guid, out byte[] rawBytes)
    {
        rawBytes = Array.Empty<byte>();
        return new UefiReadResult(false, 0, 0, UefiFailureKind.UnknownError, 0);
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
    public static readonly int MinimumPayloadSize =
        (int)Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.Reserved));

    public static readonly int FullStructSize = Marshal.SizeOf<UniwillNvramStruct>();

    public bool IsAvailable
    {
        get
        {
            try { return TryReadStruct(out _, out var sz) && sz >= MinimumPayloadSize; }
            catch { return false; }
        }
    }

    public static bool TryDecodeStruct(ReadOnlySpan<byte> rawBytes, out UniwillNvramStruct data)
    {
        data = default;
        if (rawBytes.Length < MinimumPayloadSize) return false;

        byte[] padded = new byte[FullStructSize];
        rawBytes[..Math.Min(rawBytes.Length, FullStructSize)].CopyTo(padded);

        IntPtr ptr = Marshal.AllocHGlobal(FullStructSize);
        try
        {
            Marshal.Copy(padded, 0, ptr, FullStructSize);
            data = Marshal.PtrToStructure<UniwillNvramStruct>(ptr);
            return true;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    public static bool TryPatchStructBuffer(in UniwillNvramStruct data, byte[] fullBuf)
    {
        if (fullBuf.Length < MinimumPayloadSize) return false;

        IntPtr ptr = Marshal.AllocHGlobal(FullStructSize);
        try
        {
            Marshal.StructureToPtr(data, ptr, false);
            // Only overwrite documented payload fields [0..MinimumPayloadSize); preserve firmware trailing Reserved bytes untouched.
            Marshal.Copy(ptr, fullBuf, 0, MinimumPayloadSize);
            return true;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    private static readonly int[] AdaptiveBufferSizes = { 512, 1024, 2048, 4096 };

    public static UefiFailureKind ClassifyWin32Error(uint win32Error) => win32Error switch
    {
        0 => UefiFailureKind.None,
        1314 or 5 => UefiFailureKind.PrivilegeDenied,
        203 or 2 => UefiFailureKind.NotFound,
        1 => UefiFailureKind.UnsupportedFirmware,
        122 => UefiFailureKind.InsufficientBuffer,
        _ => UefiFailureKind.UnknownError
    };

    public UefiReadResult TryReadVariableByGuid(string name, string guid, out byte[] rawBytes)
    {
        rawBytes = Array.Empty<byte>();
        uint lastError = 0;
        int lastBufSize = 0;
        foreach (int size in AdaptiveBufferSizes)
        {
            lastBufSize = size;
            byte[] buf = new byte[size];
            int ok;
            int readLen;
            uint err;
            try
            {
                ok = NativeBridge.McUefiReadVariableByGuid(name, guid, buf, buf.Length, out readLen, out err);
            }
            catch (EntryPointNotFoundException)
            {
                return new UefiReadResult(false, 0, 127, UefiFailureKind.UnknownError, size);
            }
            catch
            {
                return new UefiReadResult(false, 0, 0, UefiFailureKind.UnknownError, size);
            }

            if (ok == 1 && readLen > 0)
            {
                int copyLen = Math.Min(readLen, buf.Length);
                rawBytes = new byte[copyLen];
                Array.Copy(buf, rawBytes, copyLen);
                return new UefiReadResult(true, readLen, 0, UefiFailureKind.None, size);
            }

            lastError = err;
            if (err != 122)
            {
                return new UefiReadResult(false, readLen, err, ClassifyWin32Error(err), size);
            }
        }
        return new UefiReadResult(false, 0, lastError, ClassifyWin32Error(lastError), lastBufSize);
    }

    public UefiReadResult TryReadRawBytesDetailed(out byte[] rawBytes)
    {
        rawBytes = Array.Empty<byte>();
        uint lastError = 0;
        int lastBufSize = 0;
        foreach (int size in AdaptiveBufferSizes)
        {
            lastBufSize = size;
            byte[] buf = new byte[size];
            int ok;
            int readLen;
            uint err;
            try
            {
                ok = NativeBridge.McUefiReadUniwillVarEx(buf, buf.Length, out readLen, out err);
            }
            catch (EntryPointNotFoundException)
            {
                return TryReadLegacyRawBytes(out rawBytes);
            }
            catch
            {
                return new UefiReadResult(false, 0, 0, UefiFailureKind.UnknownError, size);
            }

            if (ok == 1 && readLen > 0)
            {
                int copyLen = Math.Min(readLen, buf.Length);
                rawBytes = new byte[copyLen];
                Array.Copy(buf, rawBytes, copyLen);
                return new UefiReadResult(true, readLen, 0, UefiFailureKind.None, size);
            }

            lastError = err;
            if (err != 122)
            {
                return new UefiReadResult(false, readLen, err, ClassifyWin32Error(err), size);
            }
        }
        return new UefiReadResult(false, 0, lastError, ClassifyWin32Error(lastError), lastBufSize);
    }

    private static UefiReadResult TryReadLegacyRawBytes(out byte[] rawBytes)
    {
        rawBytes = Array.Empty<byte>();
        try
        {
            byte[] buf = new byte[Math.Max(512, FullStructSize)];
            if (NativeBridge.McUefiReadUniwillVar(buf, buf.Length, out int readLen) != 1 || readLen <= 0)
            {
                return new UefiReadResult(false, readLen, 0, UefiFailureKind.UnknownError, buf.Length);
            }
            int copyLen = Math.Min(readLen, buf.Length);
            rawBytes = new byte[copyLen];
            Array.Copy(buf, rawBytes, copyLen);
            return new UefiReadResult(true, readLen, 0, UefiFailureKind.None, buf.Length);
        }
        catch
        {
            return new UefiReadResult(false, 0, 0, UefiFailureKind.UnknownError, 0);
        }
    }

    public bool TryReadRawBytes(out byte[] rawBytes, out int rawSize)
    {
        var result = TryReadRawBytesDetailed(out rawBytes);
        rawSize = result.RawSize;
        return result.Success && rawSize > 0;
    }

    public bool TryReadStruct(out UniwillNvramStruct data, out int rawSize)
    {
        data = default;
        var result = TryReadRawBytesDetailed(out byte[] rawBytes);
        rawSize = result.RawSize;
        if (!result.Success || rawSize < MinimumPayloadSize)
        {
            return false;
        }
        return TryDecodeStruct(rawBytes, out data);
    }

    public bool TryWriteStruct(in UniwillNvramStruct data, int expectedSize)
    {
        try
        {
            if (expectedSize < MinimumPayloadSize || expectedSize > 4096) return false;
            var readResult = TryReadRawBytesDetailed(out byte[] fullBuf);
            if (!readResult.Success || fullBuf.Length != expectedSize)
            {
                return false;
            }
            if (!TryPatchStructBuffer(data, fullBuf)) return false;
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

    public static (int Pl1, int Pl2, int Pl4) SanitizePowerLimits(
        int pl1,
        int pl2,
        int pl4,
        int maxPl1 = 200,
        int maxPl2 = 220,
        int maxPl4 = 250)
    {
        int upper1 = Math.Clamp(maxPl1, 45, 200);
        int upper2 = Math.Clamp(Math.Max(maxPl2, upper1), upper1, 220);
        int upper4 = Math.Clamp(Math.Max(maxPl4, upper2), upper2, 250);
        int c1 = Math.Clamp(pl1, 15, upper1);
        int c2 = Math.Clamp(Math.Max(pl2, c1), c1, upper2);
        int c4 = Math.Clamp(Math.Max(pl4, c2), c2, upper4);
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
