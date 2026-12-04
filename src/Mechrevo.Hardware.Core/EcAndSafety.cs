using System.Management;
using System.Runtime.InteropServices;
using Mechrevo.Contracts;

namespace Mechrevo.Hardware.Core;

public readonly record struct SmartApcTableData(
    byte Pl1,
    byte Pl2,
    byte Pl4,
    byte TccOffset,
    byte ConfigurableTgpRange,
    byte DynamicBoost,
    byte TargetTemperature,
    byte DefaultTgp,
    byte DynamicBoostCpuTdp)
{
    public bool IsValid =>
        Pl4 is > 0 and < 0xFF &&
        !(Pl1 == 0xFF && Pl2 == 0xFF && Pl4 == 0xFF && DefaultTgp == 0xFF) &&
        DefaultTgp is >= 35 and <= 200;
}

public interface IEcTransport
{
    bool IsAvailable { get; }
    bool NativeIoctlAvailable => IsAvailable;
    bool BiosWmiAvailable => false;
    bool TryReadByte(ushort address, out byte value);
    bool TryWriteByte(ushort address, byte value);
    bool TryReadSmartApcTable(out SmartApcTableData table)
    {
        table = default;
        return false;
    }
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
    int BufferSizeUsed = 0,
    string VariableName = "");

public interface IUefiTransport
{
    bool IsAvailable { get; }
    string ActiveVariableName => "";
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
            return new UefiReadResult(true, rawSize, 0, UefiFailureKind.None, rawBytes.Length, ActiveVariableName);
        }
        if (TryReadStruct(out _, out int structSize) && structSize > 0)
        {
            return new UefiReadResult(true, structSize, 0, UefiFailureKind.None, structSize, ActiveVariableName);
        }
        return new UefiReadResult(false, rawSize, 0, UefiFailureKind.UnknownError, 0, ActiveVariableName);
    }

    UefiReadResult TryReadVariableByGuid(string name, string guid, out byte[] rawBytes)
    {
        rawBytes = Array.Empty<byte>();
        return new UefiReadResult(false, 0, 0, UefiFailureKind.UnknownError, 0, name);
    }

    bool TryWriteByteField(int offset, byte value, int expectedSize, out byte readBackValue)
    {
        readBackValue = 0xFF;
        if (offset < 0 || offset >= NativeUefiTransport.MinimumPayloadSize || expectedSize < NativeUefiTransport.MinimumPayloadSize)
        {
            return false;
        }
        if (!TryReadStruct(out var current, out int sz) || sz != expectedSize)
        {
            return false;
        }
        byte[] buf = NativeUefiTransport.EncodeStructToBytes(current);
        buf[offset] = value;
        if (!NativeUefiTransport.TryDecodeStruct(buf, out var updated))
        {
            return false;
        }
        if (!TryWriteStruct(updated, expectedSize))
        {
            return false;
        }
        if (!TryReadStruct(out var verify, out int verifySz) || verifySz != expectedSize)
        {
            return false;
        }
        byte[] verifyBuf = NativeUefiTransport.EncodeStructToBytes(verify);
        readBackValue = verifyBuf[offset];
        return readBackValue == value;
    }

    bool TryWriteVerifiedRawBytes(
        string variableName,
        ReadOnlySpan<byte> expectedOriginalBytes,
        byte[] patchedBytes,
        int verifyOffset,
        byte expectedValue,
        out byte readBackValue)
    {
        readBackValue = 0xFF;
        if (patchedBytes.Length != expectedOriginalBytes.Length ||
            verifyOffset < 0 ||
            verifyOffset >= patchedBytes.Length ||
            patchedBytes[verifyOffset] != expectedValue)
        {
            return false;
        }
        var liveRes = TryReadRawBytesDetailed(out byte[] liveBytes);
        if (!liveRes.Success || liveBytes.Length == 0)
        {
            return false;
        }
        string liveVar = string.IsNullOrWhiteSpace(liveRes.VariableName) ? ActiveVariableName : liveRes.VariableName;
        if (!string.IsNullOrWhiteSpace(variableName) &&
            !string.IsNullOrWhiteSpace(liveVar) &&
            !liveVar.Equals(variableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!liveBytes.AsSpan().SequenceEqual(expectedOriginalBytes))
        {
            return false;
        }
        if (!TryWriteByteField(verifyOffset, expectedValue, patchedBytes.Length, out readBackValue))
        {
            return false;
        }
        var postRes = TryReadRawBytesDetailed(out byte[] postBytes);
        if (!postRes.Success || postBytes.Length != patchedBytes.Length)
        {
            return false;
        }
        string postVar = string.IsNullOrWhiteSpace(postRes.VariableName) ? ActiveVariableName : postRes.VariableName;
        if (!string.IsNullOrWhiteSpace(variableName) &&
            !string.IsNullOrWhiteSpace(postVar) &&
            !postVar.Equals(variableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        readBackValue = postBytes[verifyOffset];
        return readBackValue == expectedValue;
    }
}

/// <summary>
/// Byte-exact mirror of OEM 5.4 / 5.56 MyControlCenter.NVRAM_STRUCT (natural sequential alignment, 188B)
/// stored under UEFI variable "OemMagicVariable" (5.56+) or "UniWillVariable" (legacy)
/// in namespace {9f33f85c-13ca-4fd1-9c4a-96217722c593}.
/// Verified offsets: APVersionCheck=67, ACpuFreqValue=68, ApUseFlag=97, OemDisplayMode=98,
/// [natural 1B pad at 99], ICpuCoreVoltageOffsetNegativeValue=100, FnKeyStatus=103,
/// AudioCodecID=104, PowerPhase=108, ICpuCoreVoltageOffsetSupport=109, Reserved=112..187.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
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
    public byte APVersionCheck;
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
    public byte CPUPerformanceAndOverClockMenuSupport;
    public byte CPUPerformanceAndOverClockMenuSwitch;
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

    public bool TryReadSmartApcTable(out SmartApcTableData table)
    {
        table = default;
        if (!_nativeAvailable) return false;
        try
        {
            byte[] raw = new byte[12];
            byte[] word = new byte[4];
            for (byte i = 0; i < 12; i++)
            {
                if (NativeBridge.McAcpiReadSmartApc(i, word) != 1) return false;
                raw[i] = word[0];
            }
            var parsed = new SmartApcTableData(
                Pl1: raw[0],
                Pl2: raw[1],
                Pl4: raw[2],
                TccOffset: raw[3],
                ConfigurableTgpRange: raw[4],
                DynamicBoost: raw[5],
                TargetTemperature: raw[6],
                DefaultTgp: raw[7],
                DynamicBoostCpuTdp: raw[8]);
            if (!parsed.IsValid) return false;
            table = parsed;
            return true;
        }
        catch { return false; }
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
    public const string UniwillVarGuid = "{9f33f85c-13ca-4fd1-9c4a-96217722c593}";
    public const string OemMagicVarName = "OemMagicVariable";
    public const string UniwillVarName = "UniWillVariable";
    public const string OemMagicDoorVarName = "OemMagicDoor";
    public const string OemDgpuPresentVarName = "OemDgpuPresent";

    public static readonly int MinimumPayloadSize =
        (int)Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.Reserved));

    public static readonly int FullStructSize = Marshal.SizeOf<UniwillNvramStruct>();

    public static readonly int OemDisplayModeOffset =
        (int)Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.OemDisplayMode));

    private static readonly int NaturalPaddingBeforeNegVoltageOffset = OemDisplayModeOffset + 1;

    private readonly object _ioLock = new();
    private volatile string _activeVariableName = "";

    public string ActiveVariableName => _activeVariableName;

    public bool IsAvailable
    {
        get
        {
            try { return TryReadStruct(out _, out var sz) && sz >= MinimumPayloadSize; }
            catch { return false; }
        }
    }

    public static byte[] EncodeStructToBytes(in UniwillNvramStruct data)
    {
        var normalized = data;
        normalized.RGBKeyboard1A ??= new byte[8];
        normalized.RGBKeyboard08 ??= new byte[8];
        normalized.SmartLightbar1A ??= new byte[8];
        normalized.SmartLightbar08 ??= new byte[8];
        normalized.Reserved ??= new byte[76];

        byte[] buf = new byte[FullStructSize];
        IntPtr ptr = Marshal.AllocHGlobal(FullStructSize);
        try
        {
            Marshal.StructureToPtr(normalized, ptr, false);
            Marshal.Copy(ptr, buf, 0, FullStructSize);
            return buf;
        }
        finally { Marshal.FreeHGlobal(ptr); }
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

        byte origPad99 = fullBuf[NaturalPaddingBeforeNegVoltageOffset];
        byte[] encoded = EncodeStructToBytes(data);
        // Only overwrite documented payload fields [0..MinimumPayloadSize); preserve padding byte 99 and firmware trailing Reserved bytes untouched.
        Buffer.BlockCopy(encoded, 0, fullBuf, 0, MinimumPayloadSize);
        fullBuf[NaturalPaddingBeforeNegVoltageOffset] = origPad99;
        return true;
    }

    public static bool TryPatchByteAtOffset(byte[] fullBuf, int offset, byte value)
    {
        if (offset < 0 || offset >= fullBuf.Length) return false;
        fullBuf[offset] = value;
        return true;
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
                return new UefiReadResult(false, 0, 127, UefiFailureKind.UnknownError, size, name);
            }
            catch
            {
                return new UefiReadResult(false, 0, 0, UefiFailureKind.UnknownError, size, name);
            }

            if (ok == 1 && readLen > 0)
            {
                int copyLen = Math.Min(readLen, buf.Length);
                rawBytes = new byte[copyLen];
                Array.Copy(buf, rawBytes, copyLen);
                return new UefiReadResult(true, readLen, 0, UefiFailureKind.None, size, name);
            }

            lastError = err;
            if (err != 122)
            {
                return new UefiReadResult(false, readLen, err, ClassifyWin32Error(err), size, name);
            }
        }
        return new UefiReadResult(false, 0, lastError, ClassifyWin32Error(lastError), lastBufSize, name);
    }

    public UefiReadResult TryReadRawBytesDetailed(out byte[] rawBytes)
    {
        // Exact OEM 5.56 UEFI_Firmware.dll ReadUefi priority: try OemMagicVariable first, then UniWillVariable.
        var magicRes = TryReadVariableByGuid(OemMagicVarName, UniwillVarGuid, out rawBytes);
        if (magicRes.Success)
        {
            _activeVariableName = OemMagicVarName;
            return magicRes;
        }
        if (magicRes.Win32Error == 127)
        {
            return TryReadUniwillVarExFallback(out rawBytes);
        }
        if (magicRes.FailureKind != UefiFailureKind.NotFound)
        {
            return magicRes;
        }

        var legacyRes = TryReadVariableByGuid(UniwillVarName, UniwillVarGuid, out rawBytes);
        if (legacyRes.Success)
        {
            _activeVariableName = UniwillVarName;
        }
        return legacyRes;
    }

    private UefiReadResult TryReadUniwillVarExFallback(out byte[] rawBytes)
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
                _activeVariableName = UniwillVarName;
                return new UefiReadResult(true, readLen, 0, UefiFailureKind.None, size, UniwillVarName);
            }

            lastError = err;
            if (err != 122)
            {
                return new UefiReadResult(false, readLen, err, ClassifyWin32Error(err), size);
            }
        }
        return new UefiReadResult(false, 0, lastError, ClassifyWin32Error(lastError), lastBufSize);
    }

    private UefiReadResult TryReadLegacyRawBytes(out byte[] rawBytes)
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
            _activeVariableName = UniwillVarName;
            return new UefiReadResult(true, readLen, 0, UefiFailureKind.None, buf.Length, UniwillVarName);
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

    public static bool TryWriteRawBytesToVariableCore(
        string variableName,
        byte[] fullBuf,
        Func<string, string, byte[], int, int> writeByGuid,
        Func<byte[], int, int> writeLegacyUniwill)
    {
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return false;
        }

        try
        {
            return writeByGuid(variableName, UniwillVarGuid, fullBuf, fullBuf.Length) == 1;
        }
        catch (EntryPointNotFoundException)
        {
            // Older native DLL without McUefiWriteVariableByGuid hardcodes UniWillVariable in McUefiWriteUniwillVar.
            // Never fall back when targeting OemMagicVariable or any other variable to prevent overwriting the wrong variable.
            if (!variableName.Equals(UniwillVarName, StringComparison.OrdinalIgnoreCase))
            {
                RuntimeDiagnosticLog.Write(
                    "UEFI",
                    $"Blocked UEFI write to {variableName}: loaded native DLL lacks McUefiWriteVariableByGuid");
                return false;
            }
            return writeLegacyUniwill(fullBuf, fullBuf.Length) == 1;
        }
    }

    private static bool TryWriteRawBytesToVariable(string variableName, byte[] fullBuf) =>
        TryWriteRawBytesToVariableCore(
            variableName,
            fullBuf,
            NativeBridge.McUefiWriteVariableByGuid,
            NativeBridge.McUefiWriteUniwillVar);

    private (bool Success, byte[] Bytes) TryReadNamedVariableBytes(string variableName)
    {
        var readRes = TryReadVariableByGuid(variableName, UniwillVarGuid, out byte[] bytes);
        if (!readRes.Success &&
            readRes.Win32Error == 127 &&
            variableName.Equals(UniwillVarName, StringComparison.OrdinalIgnoreCase))
        {
            readRes = TryReadUniwillVarExFallback(out bytes);
        }
        return (readRes.Success && bytes.Length == readRes.RawSize && bytes.Length > 0, bytes);
    }

    private (bool Success, string VariableName, byte[] Bytes) TryReadPreferredVariableBytes()
    {
        var readRes = TryReadRawBytesDetailed(out byte[] bytes);
        bool ok = readRes.Success &&
                  !string.IsNullOrWhiteSpace(readRes.VariableName) &&
                  bytes.Length == readRes.RawSize &&
                  bytes.Length > 0;
        return (ok, readRes.VariableName, bytes);
    }

    public static bool TryWriteVerifiedRawBytesCore(
        string variableName,
        ReadOnlySpan<byte> expectedOriginalBytes,
        byte[] patchedBytes,
        int verifyOffset,
        byte expectedValue,
        Func<string, (bool Success, byte[] Bytes)> readNamedVariable,
        Func<string, byte[], bool> writeNamedVariable,
        out byte readBackValue)
    {
        (bool Success, string VariableName, byte[] Bytes) ReadPreferred()
        {
            var (magicOk, magicBytes) = readNamedVariable(OemMagicVarName);
            if (magicOk && magicBytes.Length > 0)
            {
                return (true, OemMagicVarName, magicBytes);
            }
            var (uniwillOk, uniwillBytes) = readNamedVariable(UniwillVarName);
            if (uniwillOk && uniwillBytes.Length > 0)
            {
                return (true, UniwillVarName, uniwillBytes);
            }
            return (false, "", Array.Empty<byte>());
        }

        return TryWriteVerifiedRawBytesCore(
            variableName,
            expectedOriginalBytes,
            patchedBytes,
            verifyOffset,
            expectedValue,
            ReadPreferred,
            writeNamedVariable,
            out readBackValue);
    }

    public static bool TryWriteVerifiedRawBytesCore(
        string variableName,
        ReadOnlySpan<byte> expectedOriginalBytes,
        byte[] patchedBytes,
        int verifyOffset,
        byte expectedValue,
        Func<(bool Success, string VariableName, byte[] Bytes)> readPreferredVariable,
        Func<string, byte[], bool> writeNamedVariable,
        out byte readBackValue)
    {
        readBackValue = 0xFF;
        bool knownVarName =
            variableName.Equals(OemMagicVarName, StringComparison.OrdinalIgnoreCase) ||
            variableName.Equals(UniwillVarName, StringComparison.OrdinalIgnoreCase);
        if (!knownVarName ||
            patchedBytes.Length < MinimumPayloadSize ||
            patchedBytes.Length > 4096 ||
            patchedBytes.Length != expectedOriginalBytes.Length ||
            verifyOffset < 0 ||
            verifyOffset >= patchedBytes.Length ||
            patchedBytes[verifyOffset] != expectedValue)
        {
            return false;
        }

        for (int i = 0; i < patchedBytes.Length; i++)
        {
            if (i != verifyOffset && patchedBytes[i] != expectedOriginalBytes[i])
            {
                return false;
            }
        }

        // Re-resolve the currently preferred UEFI variable (OemMagicVariable > UniWillVariable) right before writing
        // so a mid-flight switch of the active/preferred variable aborts cleanly instead of writing to a stale variable.
        var (liveOk, liveVarName, liveBytes) = readPreferredVariable();
        if (!liveOk ||
            !liveVarName.Equals(variableName, StringComparison.OrdinalIgnoreCase) ||
            !liveBytes.AsSpan().SequenceEqual(expectedOriginalBytes))
        {
            return false;
        }

        if (!writeNamedVariable(variableName, patchedBytes))
        {
            return false;
        }

        var (verifyOk, verifyVarName, verifyBytes) = readPreferredVariable();
        if (!verifyOk ||
            !verifyVarName.Equals(variableName, StringComparison.OrdinalIgnoreCase) ||
            verifyBytes.Length != patchedBytes.Length)
        {
            return false;
        }

        readBackValue = verifyBytes[verifyOffset];
        return readBackValue == expectedValue;
    }

    public bool TryWriteVerifiedRawBytes(
        string variableName,
        ReadOnlySpan<byte> expectedOriginalBytes,
        byte[] patchedBytes,
        int verifyOffset,
        byte expectedValue,
        out byte readBackValue)
    {
        readBackValue = 0xFF;
        lock (_ioLock)
        {
            try
            {
                return TryWriteVerifiedRawBytesCore(
                    variableName,
                    expectedOriginalBytes,
                    patchedBytes,
                    verifyOffset,
                    expectedValue,
                    TryReadPreferredVariableBytes,
                    TryWriteRawBytesToVariable,
                    out readBackValue);
            }
            catch
            {
                return false;
            }
        }
    }

    public bool TryWriteByteField(int offset, byte value, int expectedSize, out byte readBackValue)
    {
        readBackValue = 0xFF;
        lock (_ioLock)
        {
            try
            {
                if (expectedSize < MinimumPayloadSize || expectedSize > 4096 || offset < 0 || offset >= expectedSize)
                {
                    return false;
                }
                var readResult = TryReadRawBytesDetailed(out byte[] fullBuf);
                if (!readResult.Success || fullBuf.Length != expectedSize || string.IsNullOrWhiteSpace(readResult.VariableName))
                {
                    return false;
                }
                byte[] patched = (byte[])fullBuf.Clone();
                if (!TryPatchByteAtOffset(patched, offset, value))
                {
                    return false;
                }
                return TryWriteVerifiedRawBytesCore(
                    readResult.VariableName,
                    fullBuf,
                    patched,
                    offset,
                    value,
                    TryReadPreferredVariableBytes,
                    TryWriteRawBytesToVariable,
                    out readBackValue);
            }
            catch
            {
                return false;
            }
        }
    }

    public bool TryWriteStruct(in UniwillNvramStruct data, int expectedSize)
    {
        lock (_ioLock)
        {
            try
            {
                if (expectedSize < MinimumPayloadSize || expectedSize > 4096) return false;
                string pinnedVar = _activeVariableName;
                if (!string.IsNullOrWhiteSpace(pinnedVar))
                {
                    var (ok, pinnedBytes) = TryReadNamedVariableBytes(pinnedVar);
                    if (!ok || pinnedBytes.Length != expectedSize || !TryPatchStructBuffer(data, pinnedBytes))
                    {
                        return false;
                    }
                    return TryWriteRawBytesToVariable(pinnedVar, pinnedBytes);
                }

                var readResult = TryReadRawBytesDetailed(out byte[] discoveredBytes);
                if (!readResult.Success ||
                    discoveredBytes.Length != expectedSize ||
                    string.IsNullOrWhiteSpace(readResult.VariableName) ||
                    !TryPatchStructBuffer(data, discoveredBytes))
                {
                    return false;
                }
                return TryWriteRawBytesToVariable(readResult.VariableName, discoveredBytes);
            }
            catch
            {
                return false;
            }
        }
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
        int upper4 = Math.Clamp(maxPl4, 45, 250);
        int upper2 = Math.Clamp(Math.Min(maxPl2, upper4), 45, upper4);
        int upper1 = Math.Clamp(Math.Min(maxPl1, upper2), 45, upper2);
        int c1 = Math.Clamp(pl1, 15, upper1);
        int c2 = Math.Clamp(Math.Max(pl2, c1), c1, upper2);
        int c4 = Math.Clamp(Math.Max(pl4, c2), c2, upper4);
        return (c1, c2, c4);
    }

    public static (bool Allowed, OperatingMode EffectiveMode, string Notice) EvaluateBatteryModeGuard(
        OperatingMode requestedMode, bool onBattery) =>
        EvaluateBatteryModeGuard(requestedMode, onBattery ? LivePowerSourceState.OnBattery : LivePowerSourceState.AcOnline);

    public static (bool Allowed, OperatingMode EffectiveMode, string Notice) EvaluateBatteryModeGuard(
        OperatingMode requestedMode, LivePowerSourceState powerSource)
    {
        if (powerSource == LivePowerSourceState.AcOnline)
            return (true, requestedMode, string.Empty);

        if (requestedMode == OperatingMode.Turbo || requestedMode == OperatingMode.Custom)
        {
            string notice = powerSource == LivePowerSourceState.Unknown
                ? "当前无法确认电源接入状态，离电保护护栏已暂拦狂暴/自定义模式；请确认电源接入后重试，或关闭离电保护。"
                : "离电保护护栏已生效：电池模式下禁用狂暴/自定义超频，已自动保持均衡模式。";
            return (false, OperatingMode.Balanced, notice);
        }
        return (true, requestedMode, string.Empty);
    }

    public static (bool Allowed, string Notice) EvaluateBatteryPerformanceUpdateGuard(
        PerformanceSettings previous,
        PerformanceSettings requested,
        bool onBattery,
        bool batteryAutoSaveEnabled,
        bool fanCurveChanged) =>
        EvaluateBatteryPerformanceUpdateGuard(
            previous,
            requested,
            onBattery ? LivePowerSourceState.OnBattery : LivePowerSourceState.AcOnline,
            batteryAutoSaveEnabled,
            fanCurveChanged);

    public static (bool Allowed, string Notice) EvaluateBatteryPerformanceUpdateGuard(
        PerformanceSettings previous,
        PerformanceSettings requested,
        LivePowerSourceState powerSource,
        bool batteryAutoSaveEnabled,
        bool fanCurveChanged)
    {
        if (!batteryAutoSaveEnabled || powerSource == LivePowerSourceState.AcOnline)
            return (true, string.Empty);

        var (modeAllowed, _, modeNotice) = EvaluateBatteryModeGuard(requested.Mode, powerSource);
        bool touchingRestrictedTuning =
            !modeAllowed ||
            requested.CpuPl1Watts != previous.CpuPl1Watts ||
            requested.CpuPl2Watts != previous.CpuPl2Watts ||
            requested.CpuPl4Watts != previous.CpuPl4Watts ||
            requested.CpuTccOffsetC != previous.CpuTccOffsetC ||
            requested.CpuVoltageOffsetMv != previous.CpuVoltageOffsetMv ||
            requested.GpuCoreClockOffsetMhz != previous.GpuCoreClockOffsetMhz ||
            requested.GpuMemClockOffsetMhz != previous.GpuMemClockOffsetMhz ||
            requested.GpuConfigurableTgpWatts != previous.GpuConfigurableTgpWatts ||
            requested.GpuDynamicBoostWatts != previous.GpuDynamicBoostWatts ||
            requested.GpuTempLimitC != previous.GpuTempLimitC ||
            fanCurveChanged;

        if (!touchingRestrictedTuning)
            return (true, string.Empty);

        if (!string.IsNullOrEmpty(modeNotice))
            return (false, modeNotice);

        string notice = powerSource == LivePowerSourceState.Unknown
            ? "当前无法确认电源接入状态，已开启离电自动节能保护时禁止调整自定义参数、温控上限或风扇曲线；确认电源接入或关闭离电保护后即可调节。"
            : "已开启离电自动节能保护，电池供电下禁止调整自定义参数、温控上限或风扇曲线；接入电源或关闭离电保护后即可调节。";
        return (false, notice);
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
