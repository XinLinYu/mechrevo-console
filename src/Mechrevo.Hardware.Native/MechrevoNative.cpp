#define MECHREVO_NATIVE_EXPORTS
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <winioctl.h>
#include <setupapi.h>
#include <batclass.h>
#include <devguid.h>
#include <mutex>
#include <cstring>
#include <vector>
#include <string>
#include "MechrevoNative.h"

namespace {
    constexpr const char* kAcpiDevicePath = "\\\\.\\ACPIDriver";
    constexpr DWORD kIoctlEcRead      = 2621482120u; // 0x9C402408
    constexpr DWORD kIoctlEcWrite     = 2621482124u; // 0x9C40240C
    constexpr DWORD kIoctlSmApcTable  = 2621482240u; // 0x9C402480
    constexpr DWORD kIoctlCustomCtl   = 2621482244u; // 0x9C402484
    constexpr uint8_t kSmrwRead       = 0xBB;
    constexpr uint8_t kSmrwWrite      = 0xAA;

    constexpr const wchar_t* kOemMagicVarName = L"OemMagicVariable";
    constexpr const wchar_t* kUniwillVarName  = L"UniWillVariable";
    constexpr const wchar_t* kUniwillVarGuid  = L"{9f33f85c-13ca-4fd1-9c4a-96217722c593}";
    // GUID_DEVICE_BATTERY {72631E54-78A4-11D0-BCF7-00AA00B7B32A}
    constexpr GUID kGuidDeviceBattery = { 0x72631e54, 0x78a4, 0x11d0, { 0xbc, 0xf7, 0x00, 0xaa, 0x00, 0xb7, 0xb3, 0x2a } };

    std::mutex g_ecMutex;
    std::mutex g_uefiMutex;
    std::mutex g_nvMutex;

    // Optional dynamically loaded OEM GPUInfoDLL.dll exports for 1:1 NVAPI parity
    // Exact signatures verified from GCUService.exe (GPUTypeClass, CallingConvention.StdCall)
    HMODULE g_gpuDll = nullptr;
    using FnGetHandle = void(__stdcall*)();
    using FnGetCount  = bool(__stdcall*)(uint32_t*);
    using FnGetU32    = bool(__stdcall*)(uint32_t, uint32_t*);
    using FnGetPhys   = bool(__stdcall*)(uint32_t, uint64_t*, uint32_t*);
    using FnGetTherm  = bool(__stdcall*)(uint32_t, uint32_t*, uint32_t*, uint32_t*, uint32_t*);
    using FnSetI32Ptr = bool(__stdcall*)(uint32_t, int32_t*);
    using FnGetWmSup  = bool(__stdcall*)();
    using FnSetWmSt   = bool(__stdcall*)(bool);
    using FnSetWmVal  = bool(__stdcall*)(int32_t*);

    FnGetHandle pGetNVHandle      = nullptr;
    FnGetCount  pGetNVGpuCount    = nullptr;
    FnGetU32    pGetNVTemp        = nullptr;
    FnGetU32    pGetNVUsage       = nullptr;
    FnGetU32    pGetNVCoreFreq    = nullptr;
    FnGetU32    pGetNVMemFreq     = nullptr;
    FnGetU32    pGetNVPState      = nullptr;
    FnGetPhys   pGetNVPhysRam     = nullptr;
    FnGetTherm  pGetThermalLimit  = nullptr;
    FnSetI32Ptr pSetCoreOffset    = nullptr;
    FnSetI32Ptr pSetMemOffset     = nullptr;
    FnSetI32Ptr pSetThermalPolicy = nullptr;
    FnGetWmSup  pGetWmSupport     = nullptr;
    FnSetWmSt   pSetWmStatus      = nullptr;
    FnSetWmVal  pSetWmSetting     = nullptr;
    FnSetWmVal  pSetWmMinFps      = nullptr;

    HANDLE OpenAcpiHandle() {
        return CreateFileA(
            kAcpiDevicePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr,
            OPEN_EXISTING,
            0,
            nullptr
        );
    }

    bool EnableSinglePrivilege(HANDLE token, LPCWSTR privName) {
        LUID luid{};
        if (!LookupPrivilegeValueW(nullptr, privName, &luid)) return false;
        TOKEN_PRIVILEGES tp{};
        tp.PrivilegeCount = 1;
        tp.Privileges[0].Luid = luid;
        tp.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
        if (!AdjustTokenPrivileges(token, FALSE, &tp, sizeof(tp), nullptr, nullptr)) return false;
        return GetLastError() == ERROR_SUCCESS;
    }
}

MAPI int32_t __stdcall McAcpiIsAvailable() {
    std::lock_guard<std::mutex> lock(g_ecMutex);
    HANDLE h = OpenAcpiHandle();
    if (h == INVALID_HANDLE_VALUE) return 0;
    CloseHandle(h);
    return 1;
}

MAPI int32_t __stdcall McAcpiReadEc(uint16_t addr, uint8_t* outValue) {
    if (!outValue) return 0;
    std::lock_guard<std::mutex> lock(g_ecMutex);
    HANDLE h = OpenAcpiHandle();
    if (h == INVALID_HANDLE_VALUE) return 0;

    int32_t inAddr = static_cast<int32_t>(addr);
    int32_t outBuf = 0;
    DWORD returned = 0;
    BOOL ok = DeviceIoControl(h, kIoctlEcRead, &inAddr, sizeof(inAddr), &outBuf, sizeof(outBuf), &returned, nullptr);
    CloseHandle(h);
    Sleep(10); // Exact 10ms EC bus settling delay matching original AcpiCtrl.cs
    if (!ok) return 0;
    *outValue = static_cast<uint8_t>(outBuf & 0xFF);
    return 1;
}

MAPI int32_t __stdcall McAcpiWriteEc(uint16_t addr, uint8_t value) {
    std::lock_guard<std::mutex> lock(g_ecMutex);
    HANDLE h = OpenAcpiHandle();
    if (h == INVALID_HANDLE_VALUE) return 0;

    int32_t inBuf[2] = { static_cast<int32_t>(addr), static_cast<int32_t>(value) };
    int32_t outBuf = 0;
    DWORD returned = 0;
    BOOL ok = DeviceIoControl(h, kIoctlEcWrite, inBuf, sizeof(inBuf), &outBuf, sizeof(outBuf), &returned, nullptr);
    CloseHandle(h);
    Sleep(10);
    return ok ? 1 : 0;
}

MAPI int32_t __stdcall McAcpiReadSmartApc(uint8_t offset, uint8_t outBuf[4]) {
    if (!outBuf) return 0;
    std::lock_guard<std::mutex> lock(g_ecMutex);
    HANDLE h = OpenAcpiHandle();
    if (h == INVALID_HANDLE_VALUE) return 0;

    uint8_t inBuf[2] = { kSmrwRead, offset };
    outBuf[0] = outBuf[1] = outBuf[2] = outBuf[3] = 0xFF;
    DWORD returned = 0;
    BOOL ok = DeviceIoControl(h, kIoctlSmApcTable, inBuf, sizeof(inBuf), outBuf, 4, &returned, nullptr);
    CloseHandle(h);
    Sleep(10);
    return ok ? 1 : 0;
}

MAPI int32_t __stdcall McAcpiWriteSmartApc(const uint8_t* data, int32_t len) {
    if (!data || len <= 0 || len > 64) return 0;
    std::lock_guard<std::mutex> lock(g_ecMutex);
    HANDLE h = OpenAcpiHandle();
    if (h == INVALID_HANDLE_VALUE) return 0;

    std::vector<uint8_t> inBuf(static_cast<size_t>(len) + 1);
    inBuf[0] = kSmrwWrite;
    std::memcpy(inBuf.data() + 1, data, static_cast<size_t>(len));
    uint8_t outBuf[4] = { 0xFF, 0xFF, 0xFF, 0xFF };
    DWORD returned = 0;
    BOOL ok = DeviceIoControl(h, kIoctlSmApcTable, inBuf.data(), static_cast<DWORD>(inBuf.size()), outBuf, 4, &returned, nullptr);
    CloseHandle(h);
    Sleep(10);
    return ok ? 1 : 0;
}

MAPI int32_t __stdcall McAcpiCustomCtl(const char fourCC[4], int32_t input, uint8_t* outValue) {
    if (!fourCC || !outValue) return 0;
    std::lock_guard<std::mutex> lock(g_ecMutex);
    HANDLE h = OpenAcpiHandle();
    if (h == INVALID_HANDLE_VALUE) return 0;

    int32_t methodCode = 0;
    std::memcpy(&methodCode, fourCC, 4);
    int32_t inBuf[2] = { methodCode, input };
    int32_t outBuf = 0;
    DWORD returned = 0;
    BOOL ok = DeviceIoControl(h, kIoctlCustomCtl, inBuf, sizeof(inBuf), &outBuf, sizeof(outBuf), &returned, nullptr);
    CloseHandle(h);
    Sleep(10);
    if (!ok) return 0;
    *outValue = static_cast<uint8_t>(outBuf & 0xFF);
    return 1;
}

MAPI int32_t __stdcall McUefiEnablePrivilege() {
    HANDLE token = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token)) {
        return 0;
    }
    bool ok = EnableSinglePrivilege(token, SE_SYSTEM_ENVIRONMENT_NAME);
    EnableSinglePrivilege(token, SE_BACKUP_NAME);
    EnableSinglePrivilege(token, SE_RESTORE_NAME);
    CloseHandle(token);
    return ok ? 1 : 0;
}

MAPI int32_t __stdcall McUefiReadVariableByGuid(const wchar_t* name, const wchar_t* guid, uint8_t* buffer, int32_t bufferSize, int32_t* outBytesRead, uint32_t* outLastError) {
    if (outBytesRead) *outBytesRead = 0;
    if (outLastError) *outLastError = ERROR_SUCCESS;
    if (!name || !name[0] || !guid || !guid[0] || !buffer || bufferSize <= 0 || !outBytesRead) {
        if (outLastError) *outLastError = ERROR_INVALID_PARAMETER;
        return 0;
    }
    std::lock_guard<std::mutex> lock(g_uefiMutex);
    McUefiEnablePrivilege();
    SetLastError(ERROR_SUCCESS);
    DWORD n = GetFirmwareEnvironmentVariableW(name, guid, buffer, static_cast<DWORD>(bufferSize));
    DWORD err = GetLastError();
    *outBytesRead = static_cast<int32_t>(n);
    if (outLastError) {
        *outLastError = n > 0 ? ERROR_SUCCESS : err;
    }
    return n > 0 ? 1 : 0;
}

MAPI int32_t __stdcall McUefiReadUniwillVarEx(uint8_t* buffer, int32_t bufferSize, int32_t* outBytesRead, uint32_t* outLastError) {
    // Exact OEM 5.56 UEFI_Firmware.dll ReadUefi parity: try OemMagicVariable first, fall back to UniWillVariable when missing.
    uint32_t magicErr = ERROR_SUCCESS;
    if (McUefiReadVariableByGuid(kOemMagicVarName, kUniwillVarGuid, buffer, bufferSize, outBytesRead, &magicErr) == 1) {
        if (outLastError) *outLastError = ERROR_SUCCESS;
        return 1;
    }
    if (magicErr != ERROR_ENVVAR_NOT_FOUND && magicErr != ERROR_FILE_NOT_FOUND) {
        if (outLastError) *outLastError = magicErr;
        return 0;
    }
    return McUefiReadVariableByGuid(kUniwillVarName, kUniwillVarGuid, buffer, bufferSize, outBytesRead, outLastError);
}

MAPI int32_t __stdcall McUefiReadUniwillVar(uint8_t* buffer, int32_t bufferSize, int32_t* outBytesRead) {
    uint32_t ignoredErr = 0;
    return McUefiReadUniwillVarEx(buffer, bufferSize, outBytesRead, &ignoredErr);
}

MAPI int32_t __stdcall McUefiWriteVariableByGuid(const wchar_t* name, const wchar_t* guid, const uint8_t* buffer, int32_t bufferSize) {
    if (!name || !name[0] || !guid || !guid[0] || !buffer || bufferSize <= 0 || bufferSize > 4096) return 0;
    std::lock_guard<std::mutex> lock(g_uefiMutex);
    if (!McUefiEnablePrivilege()) return 0;
    // Guardrail: verify existing variable exists and its exact byte size matches before writing.
    std::vector<uint8_t> existing(4096);
    DWORD existingLen = GetFirmwareEnvironmentVariableW(name, guid, existing.data(), static_cast<DWORD>(existing.size()));
    if (existingLen == 0 || static_cast<int32_t>(existingLen) != bufferSize) {
        return 0;
    }
    BOOL ok = SetFirmwareEnvironmentVariableW(name, guid, const_cast<uint8_t*>(buffer), static_cast<DWORD>(bufferSize));
    return ok ? 1 : 0;
}

MAPI int32_t __stdcall McUefiWriteUniwillVar(const uint8_t* buffer, int32_t bufferSize) {
    if (!buffer || bufferSize <= 0 || bufferSize > 4096) return 0;
    std::lock_guard<std::mutex> lock(g_uefiMutex);
    if (!McUefiEnablePrivilege()) return 0;
    // Exact OEM 5.56 UEFI_Firmware.dll WriteUefi parity: probe OemMagicVariable first, then UniWillVariable.
    std::vector<uint8_t> existing(4096);
    const wchar_t* targetName = kOemMagicVarName;
    DWORD existingLen = GetFirmwareEnvironmentVariableW(kOemMagicVarName, kUniwillVarGuid, existing.data(), static_cast<DWORD>(existing.size()));
    if (existingLen == 0) {
        DWORD err = GetLastError();
        if (err != ERROR_ENVVAR_NOT_FOUND && err != ERROR_FILE_NOT_FOUND) {
            return 0;
        }
        targetName = kUniwillVarName;
        existingLen = GetFirmwareEnvironmentVariableW(kUniwillVarName, kUniwillVarGuid, existing.data(), static_cast<DWORD>(existing.size()));
    }
    if (existingLen == 0 || static_cast<int32_t>(existingLen) != bufferSize) {
        return 0;
    }
    BOOL ok = SetFirmwareEnvironmentVariableW(targetName, kUniwillVarGuid, const_cast<uint8_t*>(buffer), static_cast<DWORD>(bufferSize));
    return ok ? 1 : 0;
}

MAPI int32_t __stdcall McBatteryQuery(NativeBatteryInfo* outInfo) {
    if (!outInfo) return 0;
    std::memset(outInfo, 0, sizeof(NativeBatteryInfo));

    HDEVINFO hdev = SetupDiGetClassDevsW(&kGuidDeviceBattery, nullptr, nullptr, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
    if (hdev == INVALID_HANDLE_VALUE) return 0;

    for (DWORD idx = 0; idx < 8; ++idx) {
        SP_DEVICE_INTERFACE_DATA did{};
        did.cbSize = sizeof(did);
        if (!SetupDiEnumDeviceInterfaces(hdev, nullptr, &kGuidDeviceBattery, idx, &did)) {
            break;
        }

        DWORD reqSize = 0;
        SetupDiGetDeviceInterfaceDetailW(hdev, &did, nullptr, 0, &reqSize, nullptr);
        if (reqSize == 0) continue;

        std::vector<uint8_t> detailBuf(reqSize);
        auto* detail = reinterpret_cast<PSP_DEVICE_INTERFACE_DETAIL_DATA_W>(detailBuf.data());
        detail->cbSize = sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W);

        if (!SetupDiGetDeviceInterfaceDetailW(hdev, &did, detail, reqSize, &reqSize, nullptr)) {
            continue;
        }

        // Open read-only first so non-elevated Session 1 callers never get ACCESS_DENIED
        HANDLE hBat = CreateFileW(detail->DevicePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hBat == INVALID_HANDLE_VALUE) {
            hBat = CreateFileW(detail->DevicePath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        }
        if (hBat == INVALID_HANDLE_VALUE) continue;

        ULONG wait = 0, tag = 0;
        DWORD returned = 0;
        if (DeviceIoControl(hBat, IOCTL_BATTERY_QUERY_TAG, &wait, sizeof(wait), &tag, sizeof(tag), &returned, nullptr) && tag != 0) {
            BATTERY_QUERY_INFORMATION bqi{};
            bqi.BatteryTag = tag;
            bqi.InformationLevel = BatteryInformation;
            BATTERY_INFORMATION bi{};
            if (DeviceIoControl(hBat, IOCTL_BATTERY_QUERY_INFORMATION, &bqi, sizeof(bqi), &bi, sizeof(bi), &returned, nullptr)) {
                outInfo->designCapacityMwh = static_cast<int32_t>(bi.DesignedCapacity);
                outInfo->fullChargedCapacityMwh = static_cast<int32_t>(bi.FullChargedCapacity);
                outInfo->cycleCount = static_cast<int32_t>(bi.CycleCount);
                outInfo->valid = 1;
            }

            BATTERY_WAIT_STATUS bws{};
            bws.BatteryTag = tag;
            BATTERY_STATUS bs{};
            if (DeviceIoControl(hBat, IOCTL_BATTERY_QUERY_STATUS, &bws, sizeof(bws), &bs, sizeof(bs), &returned, nullptr)) {
                outInfo->remainingCapacityMwh = static_cast<int32_t>(bs.Capacity);
                outInfo->voltageMv = static_cast<int32_t>(bs.Voltage);
                outInfo->rateMw = static_cast<int32_t>(bs.Rate);
                outInfo->powerState = static_cast<int32_t>(bs.PowerState);
                outInfo->valid = 1;
            }
        }

        CloseHandle(hBat);
        if (outInfo->valid && outInfo->fullChargedCapacityMwh > 0) {
            break;
        }
    }

    SetupDiDestroyDeviceInfoList(hdev);
    return outInfo->valid;
}

MAPI int32_t __stdcall McNvInit(const wchar_t* oemGpuDllPath) {
    std::lock_guard<std::mutex> lock(g_nvMutex);
    if (g_gpuDll) return 1;
    if (!oemGpuDllPath || !oemGpuDllPath[0]) return 0;
    g_gpuDll = LoadLibraryExW(oemGpuDllPath, nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!g_gpuDll) g_gpuDll = LoadLibraryW(oemGpuDllPath);
    if (!g_gpuDll) return 0;

    pGetNVHandle      = reinterpret_cast<FnGetHandle>(GetProcAddress(g_gpuDll, "GetNVHandle"));
    pGetNVGpuCount    = reinterpret_cast<FnGetCount>(GetProcAddress(g_gpuDll, "GetNVGpuCount"));
    pGetNVTemp        = reinterpret_cast<FnGetU32>(GetProcAddress(g_gpuDll, "GetNVTemperature"));
    pGetNVUsage       = reinterpret_cast<FnGetU32>(GetProcAddress(g_gpuDll, "GetNVGpuUsage"));
    pGetNVCoreFreq    = reinterpret_cast<FnGetU32>(GetProcAddress(g_gpuDll, "GetNVCoreFreq"));
    pGetNVMemFreq     = reinterpret_cast<FnGetU32>(GetProcAddress(g_gpuDll, "GetNVMemFreq"));
    pGetNVPState      = reinterpret_cast<FnGetU32>(GetProcAddress(g_gpuDll, "GetNVPState"));
    pGetNVPhysRam     = reinterpret_cast<FnGetPhys>(GetProcAddress(g_gpuDll, "GetNVPhysicalRam"));
    pGetThermalLimit  = reinterpret_cast<FnGetTherm>(GetProcAddress(g_gpuDll, "GetNvGpuThermalLimitInfo"));
    pSetCoreOffset    = reinterpret_cast<FnSetI32Ptr>(GetProcAddress(g_gpuDll, "SetNVCoreFreqOffset"));
    pSetMemOffset     = reinterpret_cast<FnSetI32Ptr>(GetProcAddress(g_gpuDll, "SetNVMemFreqOffset"));
    pSetThermalPolicy = reinterpret_cast<FnSetI32Ptr>(GetProcAddress(g_gpuDll, "SetNVGpuThermalPoliciesStatus"));
    pGetWmSupport     = reinterpret_cast<FnGetWmSup>(GetProcAddress(g_gpuDll, "GetNVGpuWhisperMode2p0Support"));
    pSetWmStatus      = reinterpret_cast<FnSetWmSt>(GetProcAddress(g_gpuDll, "SetNVGpuWhisperModeStatus"));
    pSetWmSetting     = reinterpret_cast<FnSetWmVal>(GetProcAddress(g_gpuDll, "SetNVGpuWhisperModeSetting"));
    pSetWmMinFps      = reinterpret_cast<FnSetWmVal>(GetProcAddress(g_gpuDll, "SetNVGpuWhisperModeMinFps"));

    if (pGetNVHandle) {
        pGetNVHandle();
    }
    return pGetNVGpuCount ? 1 : 0;
}

MAPI int32_t __stdcall McNvQueryTelemetry(NativeNvGpuTelemetry* outTelemetry) {
    if (!outTelemetry) return 0;
    std::memset(outTelemetry, 0, sizeof(NativeNvGpuTelemetry));
    std::lock_guard<std::mutex> lock(g_nvMutex);
    if (!g_gpuDll || !pGetNVGpuCount) return 0;

    uint32_t count = 0;
    if (!pGetNVGpuCount(&count) || count == 0) return 0;
    outTelemetry->gpuCount = static_cast<int32_t>(count);

    uint32_t temp = 0, usage = 0, core = 0, mem = 0, pstate = 0, ramType = 0;
    uint64_t ramSizeKb = 0;
    if (pGetNVTemp && pGetNVTemp(0, &temp)) outTelemetry->temperatureC = static_cast<int32_t>(temp);
    if (pGetNVUsage && pGetNVUsage(0, &usage)) outTelemetry->utilizationPercent = static_cast<int32_t>(usage);
    if (pGetNVCoreFreq && pGetNVCoreFreq(0, &core)) outTelemetry->coreClockMhz = static_cast<int32_t>(core);
    if (pGetNVMemFreq && pGetNVMemFreq(0, &mem)) outTelemetry->memClockMhz = static_cast<int32_t>(mem);
    if (pGetNVPState && pGetNVPState(0, &pstate)) outTelemetry->pState = static_cast<int32_t>(pstate);
    if (pGetNVPhysRam && pGetNVPhysRam(0, &ramSizeKb, &ramType)) {
        outTelemetry->physicalVramMb = ramSizeKb > 65536 ? static_cast<int32_t>(ramSizeKb / 1024) : static_cast<int32_t>(ramSizeKb);
    }

    uint32_t defT = 87, maxT = 87, minT = 75, curT = 87;
    if (pGetThermalLimit && pGetThermalLimit(0, &defT, &maxT, &minT, &curT)) {
        outTelemetry->thermalLimitDefaultC = static_cast<int32_t>(defT);
        outTelemetry->thermalLimitMaxC = static_cast<int32_t>(maxT);
        outTelemetry->thermalLimitMinC = static_cast<int32_t>(minT);
    }
    if (pGetWmSupport) {
        outTelemetry->whisperModeSupported = pGetWmSupport() ? 1 : 0;
    }

    outTelemetry->valid = 1;
    return 1;
}

MAPI int32_t __stdcall McNvSetCoreClockOffset(int32_t offsetMhz) {
    std::lock_guard<std::mutex> lock(g_nvMutex);
    if (!pSetCoreOffset || !pGetNVGpuCount || offsetMhz < -200 || offsetMhz > 250) return 0;
    uint32_t count = 0;
    if (!pGetNVGpuCount(&count) || count == 0) return 0;
    int32_t val = offsetMhz;
    return pSetCoreOffset(0, &val) ? 1 : 0;
}

MAPI int32_t __stdcall McNvSetMemClockOffset(int32_t offsetMhz) {
    std::lock_guard<std::mutex> lock(g_nvMutex);
    if (!pSetMemOffset || !pGetNVGpuCount || offsetMhz < -2000 || offsetMhz > 2000) return 0;
    uint32_t count = 0;
    if (!pGetNVGpuCount(&count) || count == 0) return 0;
    int32_t val = offsetMhz;
    return pSetMemOffset(0, &val) ? 1 : 0;
}

MAPI int32_t __stdcall McNvSetThermalLimit(int32_t tempC) {
    std::lock_guard<std::mutex> lock(g_nvMutex);
    if (!pSetThermalPolicy || !pGetNVGpuCount || tempC < 70 || tempC > 87) return 0;
    uint32_t count = 0;
    if (!pGetNVGpuCount(&count) || count == 0) return 0;
    int32_t val = tempC;
    return pSetThermalPolicy(0, &val) ? 1 : 0;
}

MAPI int32_t __stdcall McNvGetThermalLimit(int32_t* outCurrentTempC) {
    if (!outCurrentTempC) return 0;
    *outCurrentTempC = 0;
    std::lock_guard<std::mutex> lock(g_nvMutex);
    if (!pGetThermalLimit || !pGetNVGpuCount) return 0;
    uint32_t count = 0;
    if (!pGetNVGpuCount(&count) || count == 0) return 0;
    uint32_t defT = 0, maxT = 0, minT = 0, curT = 0;
    if (!pGetThermalLimit(0, &defT, &maxT, &minT, &curT) || curT == 0) return 0;
    *outCurrentTempC = static_cast<int32_t>(curT);
    return 1;
}

namespace {
    int32_t ApplyWhisperModeLocked(
        int32_t enabled,
        int32_t setting,
        int32_t minFps,
        int32_t prevEnabled,
        int32_t prevSetting,
        int32_t prevMinFps)
    {
        if (!pSetWmStatus || !pGetNVGpuCount) return 0;
        uint32_t count = 0;
        if (!pGetNVGpuCount(&count) || count == 0) return 0;
        if (pGetWmSupport && !pGetWmSupport()) return 0;
        if (enabled != 0) {
            if (!pSetWmSetting || !pSetWmMinFps || setting < 0 || setting > 2 || minFps < 30 || minFps > 120) return 0;
        }

        if (!pSetWmStatus(enabled != 0)) return 0;
        if (enabled == 0) return 1;

        int32_t s = setting;
        int32_t fps = minFps;
        if (pSetWmSetting(&s) && pSetWmMinFps(&fps)) {
            return 1;
        }

        // Setting/FPS failed AFTER pSetWmStatus(true) succeeded.
        // If previously disabled, roll back pSetWmStatus(false) so the driver is never silently left enabled.
        // Return 0 if cleanly rolled back to disabled, or -1 if the driver remains enabled.
        if (prevEnabled == 0) {
            return pSetWmStatus(false) ? 0 : -1;
        }

        if (prevSetting >= 0 && prevSetting <= 2) {
            int32_t restoreS = prevSetting;
            pSetWmSetting(&restoreS);
        }
        if (prevMinFps >= 30 && prevMinFps <= 120) {
            int32_t restoreFps = prevMinFps;
            pSetWmMinFps(&restoreFps);
        }
        return -1;
    }
}

MAPI int32_t __stdcall McNvSetWhisperMode(int32_t enabled, int32_t setting, int32_t minFps) {
    std::lock_guard<std::mutex> lock(g_nvMutex);
    return ApplyWhisperModeLocked(enabled, setting, minFps, 0, 2, 60);
}

MAPI int32_t __stdcall McNvSetWhisperModeEx(
    int32_t enabled,
    int32_t setting,
    int32_t minFps,
    int32_t prevEnabled,
    int32_t prevSetting,
    int32_t prevMinFps)
{
    std::lock_guard<std::mutex> lock(g_nvMutex);
    return ApplyWhisperModeLocked(enabled, setting, minFps, prevEnabled, prevSetting, prevMinFps);
}
