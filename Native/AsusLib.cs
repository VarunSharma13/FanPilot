using System;
using System.IO;
using System.Runtime.InteropServices;

namespace FanPilot.Native;

/// <summary>
/// ASUS's hardware library (AsusWinIO64.dll), loaded from a given path at run time. MyASUS installs it with the
/// "ASUS System Analysis" service, so FanPilot uses the laptop's own copy instead of shipping one.
/// Versions differ in what they export, so every function is looked up here: the fan functions are required,
/// the sensor ones are optional and read as "not available" when missing.
/// Only works from a SYSTEM process.
/// </summary>
internal sealed unsafe class AsusLib : IDisposable
{
    IntPtr handle;

    readonly delegate* unmanaged<void> initialize, shutdown;
    readonly delegate* unmanaged<int> fanCounts, fanRpm, getTestMode;
    readonly delegate* unmanaged<byte, void> setFanIndex, setTestMode;
    readonly delegate* unmanaged<short, void> setDuty;
    readonly delegate* unmanaged<ulong> cpuTemp, cpuTempAlt, gpuTemp, gpuTempAlt, cpuPower;

    public string Path { get; }
    public string Version { get; }

    AsusLib(IntPtr handle, string path)
    {
        this.handle = handle;
        Path = path;
        Version = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion ?? "?";

        initialize = (delegate* unmanaged<void>)Required("InitializeWinIo");
        shutdown = (delegate* unmanaged<void>)Required("ShutdownWinIo");
        fanCounts = (delegate* unmanaged<int>)Required("HealthyTable_FanCounts");
        setFanIndex = (delegate* unmanaged<byte, void>)Required("HealthyTable_SetFanIndex");
        fanRpm = (delegate* unmanaged<int>)Required("HealthyTable_FanRPM");
        setTestMode = (delegate* unmanaged<byte, void>)Required("HealthyTable_SetFanTestMode");
        setDuty = (delegate* unmanaged<short, void>)Required("HealthyTable_SetFanPwmDuty");

        getTestMode = (delegate* unmanaged<int>)Optional("HealthyTable_GetFanTestMode");
        cpuTemp = (delegate* unmanaged<ulong>)Optional("Thermal_Read_Cpu_Temperature");
        cpuTempAlt = (delegate* unmanaged<ulong>)Optional("HealthyTable_Read_Cpu_Temperature");
        gpuTemp = (delegate* unmanaged<ulong>)Optional("Thermal_Read_GpuTS1L_Temperature");
        gpuTempAlt = (delegate* unmanaged<ulong>)Optional("Thermal_Read_GpuTS1R_Temperature");
        cpuPower = (delegate* unmanaged<ulong>)Optional("Thermal_Read_CpuPackagePower");
    }

    IntPtr Required(string name) =>
        NativeLibrary.TryGetExport(handle, name, out var p) ? p : throw new EntryPointNotFoundException(name);

    IntPtr Optional(string name) => NativeLibrary.TryGetExport(handle, name, out var p) ? p : IntPtr.Zero;

    /// <summary>Loads the library if it's signed by ASUSTeK and has the fan functions; otherwise says why not.</summary>
    public static AsusLib? TryLoad(string path, out string? problem)
    {
        problem = null;
        if (!File.Exists(path)) { problem = "not found"; return null; }
        if (!Trust.IsSignedByAsus(path, out problem)) return null;
        IntPtr h;
        try { h = NativeLibrary.Load(path); }
        catch (Exception ex) { problem = "load failed: " + ex.Message; return null; }
        try { return new AsusLib(h, path); }
        catch (EntryPointNotFoundException ex)
        {
            NativeLibrary.Free(h);
            problem = "missing function " + ex.Message;
            return null;
        }
    }

    public void Initialize() => initialize();
    public void Shutdown() => shutdown();
    public int FanCounts() => fanCounts();
    public void SetFanIndex(byte fan) => setFanIndex(fan);
    public int FanRpm() => fanRpm();
    public void SetTestMode(bool manual) => setTestMode(manual ? (byte)1 : (byte)0);
    public void SetDuty(short duty) => setDuty(duty);
    public int? GetTestMode() => getTestMode != null ? getTestMode() : null;

    public ulong? CpuTemperature() => cpuTemp != null ? cpuTemp() : null;
    public ulong? CpuTemperatureAlt() => cpuTempAlt != null ? cpuTempAlt() : null;
    public ulong? GpuTemperature() => gpuTemp != null ? gpuTemp() : null;
    public ulong? GpuTemperatureAlt() => gpuTempAlt != null ? gpuTempAlt() : null;
    /// <summary>CPU package power in milliwatts.</summary>
    public ulong? CpuPower() => cpuPower != null ? cpuPower() : null;

    public void Dispose()
    {
        if (handle == IntPtr.Zero) return;
        NativeLibrary.Free(handle);
        handle = IntPtr.Zero;
    }
}
