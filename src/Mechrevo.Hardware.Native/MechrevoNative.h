#pragma once
#include <cstdint>

#ifdef MECHREVO_NATIVE_EXPORTS
#define MAPI extern "C" __declspec(dllexport)
#else
#define MAPI extern "C" __declspec(dllimport)
#endif

#pragma pack(push, 1)
struct NativeBatteryInfo {
    int32_t valid;
    int32_t designCapacityMwh;
    int32_t fullChargedCapacityMwh;
    int32_t remainingCapacityMwh;
    int32_t voltageMv;
    int32_t rateMw;          // positive = charging, negative = discharging
    int32_t cycleCount;
    int32_t powerState;      // bitmask: 1=Online, 2=Discharging, 4=Charging, 8=Critical
};

struct NativeNvGpuTelemetry {
    int32_t valid;
    int32_t gpuCount;
    int32_t temperatureC;
    int32_t utilizationPercent;
    int32_t coreClockMhz;
    int32_t memClockMhz;
    int32_t pState;
    int32_t physicalVramMb;
    int32_t powerWattsTenths;
    int32_t thermalLimitDefaultC;
    int32_t thermalLimitMinC;
    int32_t thermalLimitMaxC;
    int32_t whisperModeSupported;
    char gpuName[128];
};
#pragma pack(pop)

// ACPI / EC Driver (\\.\ACPIDriver)
MAPI int32_t __stdcall McAcpiIsAvailable();
MAPI int32_t __stdcall McAcpiReadEc(uint16_t addr, uint8_t* outValue);
MAPI int32_t __stdcall McAcpiWriteEc(uint16_t addr, uint8_t value);
MAPI int32_t __stdcall McAcpiReadSmartApc(uint8_t offset, uint8_t outBuf[4]);
MAPI int32_t __stdcall McAcpiWriteSmartApc(const uint8_t* data, int32_t len);
MAPI int32_t __stdcall McAcpiCustomCtl(const char fourCC[4], int32_t input, uint8_t* outValue);

// UEFI NVRAM (OemMagicVariable / UniWillVariable under {9f33f85c-13ca-4fd1-9c4a-96217722c593})
MAPI int32_t __stdcall McUefiEnablePrivilege();
MAPI int32_t __stdcall McUefiReadUniwillVar(uint8_t* buffer, int32_t bufferSize, int32_t* outBytesRead);
MAPI int32_t __stdcall McUefiReadUniwillVarEx(uint8_t* buffer, int32_t bufferSize, int32_t* outBytesRead, uint32_t* outLastError);
MAPI int32_t __stdcall McUefiReadVariableByGuid(const wchar_t* name, const wchar_t* guid, uint8_t* buffer, int32_t bufferSize, int32_t* outBytesRead, uint32_t* outLastError);
MAPI int32_t __stdcall McUefiWriteUniwillVar(const uint8_t* buffer, int32_t bufferSize);
MAPI int32_t __stdcall McUefiWriteVariableByGuid(const wchar_t* name, const wchar_t* guid, const uint8_t* buffer, int32_t bufferSize);

// Battery Win32 IOCTL (SetupAPI + IOCTL_BATTERY_*)
MAPI int32_t __stdcall McBatteryQuery(NativeBatteryInfo* outInfo);

// NVIDIA NVAPI / OEM GPUInfoDLL Bridge
MAPI int32_t __stdcall McNvInit(const wchar_t* oemGpuDllPath);
MAPI int32_t __stdcall McNvQueryTelemetry(NativeNvGpuTelemetry* outTelemetry);
MAPI int32_t __stdcall McNvSetCoreClockOffset(int32_t offsetMhz);
MAPI int32_t __stdcall McNvSetMemClockOffset(int32_t offsetMhz);
MAPI int32_t __stdcall McNvSetThermalLimit(int32_t tempC);
MAPI int32_t __stdcall McNvGetThermalLimit(int32_t* outCurrentTempC);
MAPI int32_t __stdcall McNvSetWhisperMode(int32_t enabled, int32_t setting, int32_t minFps);
MAPI int32_t __stdcall McNvSetWhisperModeEx(int32_t enabled, int32_t setting, int32_t minFps, int32_t prevEnabled, int32_t prevSetting, int32_t prevMinFps);
