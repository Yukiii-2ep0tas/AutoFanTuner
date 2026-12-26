using System.Runtime.InteropServices;
using AutoFanTuner.Core.Logging;

namespace AutoFanTuner.Core.Hardware;

public sealed class AdlxGpuMetricsSnapshot
{
    public double GpuTempC { get; set; }
    public double GpuHotspotC { get; set; }
    public int GpuClockMhz { get; set; }
    public double GpuPowerW { get; set; }
    public double TotalBoardPowerW { get; set; }
    public int FanRpm { get; set; }
    public double UsagePct { get; set; }
}

/// <summary>
/// Zero-dependency native C ABI bridge to AMD's official amdadlx64.dll (preinstalled by Adrenalin drivers).
/// Enables real manual fan speed control and accurate power/hotspot/RPM telemetry on AMD RDNA3/RDNA4 GPUs
/// (such as RX 9070 XT) where LibreHardwareMonitor's legacy ADL write calls are ignored by the driver.
/// All vtable slot indices are verified directly against official GPUOpen ADLX SDK headers.
/// </summary>
public sealed unsafe class AmdAdlxController : IDisposable
{
    private readonly AppLogger _log;
    private readonly object _sync = new();

    private IntPtr _dllHandle;
    private IntPtr _system;
    private IntPtr _gpu;
    private IntPtr _tuningServices;
    private IntPtr _manualFanTuning;
    private IntPtr _perfServices;

    private delegate* unmanaged[Cdecl]<ulong*, int> _fnQueryFullVersion;
    private delegate* unmanaged[Cdecl]<ulong, IntPtr*, int> _fnInitialize;
    private delegate* unmanaged[Cdecl]<int> _fnTerminate;

    private bool _initialZeroRpm;
    private List<(int TempC, int SpeedPct)> _initialStates = new();
    private bool _hasModifiedFan;

    public bool IsAvailable { get; private set; }
    public string GpuName { get; private set; } = string.Empty;
    public int UniqueId { get; private set; }
    public int MinSpeedPct { get; private set; } = 15;
    public int MaxSpeedPct { get; private set; } = 100;
    public bool SupportsZeroRpm { get; private set; }

    public string FanControlControlId => $"ADLX/{GpuName}/{UniqueId}/control";
    public string FanControlFanId => $"ADLX/{GpuName}/{UniqueId}/fan";
    public string FanControlTempGpuId => $"ADLX/{GpuName}/{UniqueId}/temp/GPU";
    public string FanControlTempHotspotId => $"ADLX/{GpuName}/{UniqueId}/temp/Hotspot";

    public AmdAdlxController(AppLogger? logger = null)
    {
        _log = logger ?? AppLogger.Shared;
    }

    public bool TryInitialize()
    {
        lock (_sync)
        {
            if (IsAvailable) return true;

            try
            {
                if (!NativeLibrary.TryLoad("amdadlx64.dll", out _dllHandle))
                {
                    return false;
                }

                _fnQueryFullVersion = (delegate* unmanaged[Cdecl]<ulong*, int>)NativeLibrary.GetExport(_dllHandle, "ADLXQueryFullVersion");
                _fnInitialize = (delegate* unmanaged[Cdecl]<ulong, IntPtr*, int>)NativeLibrary.GetExport(_dllHandle, "ADLXInitialize");
                _fnTerminate = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(_dllHandle, "ADLXTerminate");

                ulong fullVer = 0;
                int hr = _fnQueryFullVersion(&fullVer);
                if (hr != 0)
                {
                    _log.Warn("ADLX", $"ADLXQueryFullVersion 失败: code={hr}");
                    CleanupInternal();
                    return false;
                }

                IntPtr sys = IntPtr.Zero;
                hr = _fnInitialize(fullVer, &sys);
                if (hr != 0 || sys == IntPtr.Zero)
                {
                    _log.Warn("ADLX", $"ADLXInitialize 失败: code={hr}");
                    CleanupInternal();
                    return false;
                }
                _system = sys;

                // IADLXSystemVtbl[1] = GetGPUs
                IntPtr gpuList = IntPtr.Zero;
                hr = SysGetGPUs(_system, &gpuList);
                if (hr != 0 || gpuList == IntPtr.Zero)
                {
                    CleanupInternal();
                    return false;
                }

                try
                {
                    uint count = ListSize(gpuList);
                    IntPtr selectedGpu = IntPtr.Zero;
                    for (uint i = 0; i < count; i++)
                    {
                        IntPtr candidate = IntPtr.Zero;
                        if (GpuListAt(gpuList, i, &candidate) != 0 || candidate == IntPtr.Zero) continue;

                        int gpuType = 0;
                        GpuType(candidate, &gpuType);
                        // Prefer discrete GPU (GPUTYPE_DISCRETE = 2)
                        if (gpuType == 2)
                        {
                            if (selectedGpu != IntPtr.Zero) Release(selectedGpu);
                            selectedGpu = candidate;
                            break;
                        }
                        if (selectedGpu == IntPtr.Zero)
                            selectedGpu = candidate;
                        else
                            Release(candidate);
                    }

                    if (selectedGpu == IntPtr.Zero)
                    {
                        CleanupInternal();
                        return false;
                    }
                    _gpu = selectedGpu;
                }
                finally
                {
                    Release(gpuList);
                }

                byte* namePtr = null;
                if (GpuNamePtr(_gpu, &namePtr) == 0 && namePtr != null)
                    GpuName = Marshal.PtrToStringAnsi((IntPtr)namePtr) ?? "AMD Radeon GPU";

                int uid = 0;
                if (GpuUniqueId(_gpu, &uid) == 0) UniqueId = uid;

                // IADLXSystemVtbl[9] = GetPerformanceMonitoringServices
                IntPtr perf = IntPtr.Zero;
                if (SysGetPerfServices(_system, &perf) == 0) _perfServices = perf;

                // IADLXSystemVtbl[8] = GetGPUTuningServices
                IntPtr tuning = IntPtr.Zero;
                if (SysGetTuningServices(_system, &tuning) == 0 && tuning != IntPtr.Zero)
                {
                    _tuningServices = tuning;
                    byte supported = 0;
                    if (TuningIsSupportedManualFan(_tuningServices, _gpu, &supported) == 0 && supported != 0)
                    {
                        IntPtr mft = IntPtr.Zero;
                        if (TuningGetManualFan(_tuningServices, _gpu, &mft) == 0 && mft != IntPtr.Zero)
                        {
                            _manualFanTuning = mft;
                            ADLX_IntRange speedRange = default, tempRange = default;
                            if (MftGetRanges(_manualFanTuning, &speedRange, &tempRange) == 0 && speedRange.MaxValue > 0)
                            {
                                MinSpeedPct = Math.Clamp(speedRange.MinValue, 0, 50);
                                MaxSpeedPct = Math.Clamp(speedRange.MaxValue, 50, 100);
                            }

                            byte zSup = 0;
                            if (MftIsSupportedZeroRpm(_manualFanTuning, &zSup) == 0)
                                SupportsZeroRpm = zSup != 0;

                            if (SupportsZeroRpm)
                            {
                                byte zCur = 0;
                                if (MftGetZeroRpmState(_manualFanTuning, &zCur) == 0)
                                    _initialZeroRpm = zCur != 0;
                            }

                            _initialStates = CaptureCurrentStates();
                        }
                    }
                }

                IsAvailable = _manualFanTuning != IntPtr.Zero;
                _log.Info("ADLX", $"AMD ADLX 初始化完成: GPU=[{GpuName}] UniqueId={UniqueId}, ManualFan={IsAvailable}, SpeedRange=[{MinSpeedPct}..{MaxSpeedPct}%], ZeroRPM={SupportsZeroRpm}");
                return IsAvailable;
            }
            catch (Exception ex)
            {
                _log.Warn("ADLX", $"初始化 ADLX 异常（将回退 LHM）: {ex.Message}");
                CleanupInternal();
                return false;
            }
        }
    }

    public bool SetManualFanSpeedPercent(float targetPercent)
    {
        lock (_sync)
        {
            if (!IsAvailable || _manualFanTuning == IntPtr.Zero) return false;

            try
            {
                bool wantZero = targetPercent <= 1f && SupportsZeroRpm;
                int clamped = Math.Clamp((int)Math.Round(targetPercent), MinSpeedPct, MaxSpeedPct);

                if (SupportsZeroRpm)
                {
                    // Ignore ADLX_NOT_SUPPORTED cleanly (known quirk on some RDNA4 firmware)
                    MftSetZeroRpmState(_manualFanTuning, (byte)(wantZero ? 1 : 0));
                }

                IntPtr states = IntPtr.Zero;
                int hr = MftGetStates(_manualFanTuning, &states);
                if (hr != 0 || states == IntPtr.Zero)
                {
                    _log.Warn("ADLX", $"GetFanTuningStates 失败: code={hr}");
                    return false;
                }

                try
                {
                    uint count = ListSize(states);
                    for (uint i = 0; i < count; i++)
                    {
                        IntPtr st = IntPtr.Zero;
                        if (StateListAt(states, i, &st) != 0 || st == IntPtr.Zero) continue;
                        try
                        {
                            StateSetSpeed(st, clamped);
                        }
                        finally
                        {
                            Release(st);
                        }
                    }

                    hr = MftSetStates(_manualFanTuning, states);
                    if (hr != 0)
                    {
                        _log.Warn("ADLX", $"SetFanTuningStates({clamped}%) 失败: code={hr}");
                        return false;
                    }
                    _hasModifiedFan = true;
                    return true;
                }
                finally
                {
                    Release(states);
                }
            }
            catch (Exception ex)
            {
                _log.Warn("ADLX", $"设置 ADLX 风扇转速异常: {ex.Message}");
                return false;
            }
        }
    }

    public AdlxGpuMetricsSnapshot? ReadMetrics()
    {
        lock (_sync)
        {
            if (_perfServices == IntPtr.Zero || _gpu == IntPtr.Zero) return null;

            IntPtr metrics = IntPtr.Zero;
            int hr = PerfGetCurrentGpuMetrics(_perfServices, _gpu, &metrics);
            if (hr != 0 || metrics == IntPtr.Zero) return null;

            try
            {
                var snap = new AdlxGpuMetricsSnapshot();
                double dVal = 0;
                int iVal = 0;
                if (MetricsGpuUsage(metrics, &dVal) == 0) snap.UsagePct = dVal;
                if (MetricsGpuClock(metrics, &iVal) == 0) snap.GpuClockMhz = iVal;
                if (MetricsGpuTemp(metrics, &dVal) == 0) snap.GpuTempC = dVal;
                if (MetricsGpuHotspot(metrics, &dVal) == 0) snap.GpuHotspotC = dVal;
                if (MetricsGpuPower(metrics, &dVal) == 0) snap.GpuPowerW = dVal;
                if (MetricsGpuTotalBoardPower(metrics, &dVal) == 0) snap.TotalBoardPowerW = dVal;
                if (MetricsGpuFanSpeed(metrics, &iVal) == 0) snap.FanRpm = iVal;
                return snap;
            }
            finally
            {
                Release(metrics);
            }
        }
    }

    public void RestoreDefault()
    {
        lock (_sync)
        {
            if (!_hasModifiedFan) return;
            try
            {
                if (_manualFanTuning != IntPtr.Zero && _initialStates.Count > 0)
                {
                    IntPtr states = IntPtr.Zero;
                    if (MftGetStates(_manualFanTuning, &states) == 0 && states != IntPtr.Zero)
                    {
                        try
                        {
                            uint count = Math.Min(ListSize(states), (uint)_initialStates.Count);
                            for (uint i = 0; i < count; i++)
                            {
                                IntPtr st = IntPtr.Zero;
                                if (StateListAt(states, i, &st) != 0 || st == IntPtr.Zero) continue;
                                try
                                {
                                    StateSetTemp(st, _initialStates[(int)i].TempC);
                                    StateSetSpeed(st, _initialStates[(int)i].SpeedPct);
                                }
                                finally { Release(st); }
                            }
                            MftSetStates(_manualFanTuning, states);
                        }
                        finally { Release(states); }
                    }

                    if (SupportsZeroRpm)
                        MftSetZeroRpmState(_manualFanTuning, (byte)(_initialZeroRpm ? 1 : 0));
                }
                else if (_tuningServices != IntPtr.Zero && _gpu != IntPtr.Zero)
                {
                    TuningResetToFactory(_tuningServices, _gpu);
                }

                _hasModifiedFan = false;
                _log.Info("ADLX", "已还原 AMD ADLX 显卡默认风扇控制");
            }
            catch (Exception ex)
            {
                _log.Warn("ADLX", $"还原 ADLX 默认风扇失败: {ex.Message}");
            }
        }
    }

    private List<(int TempC, int SpeedPct)> CaptureCurrentStates()
    {
        var list = new List<(int, int)>();
        if (_manualFanTuning == IntPtr.Zero) return list;
        IntPtr states = IntPtr.Zero;
        if (MftGetStates(_manualFanTuning, &states) != 0 || states == IntPtr.Zero) return list;
        try
        {
            uint count = ListSize(states);
            for (uint i = 0; i < count; i++)
            {
                IntPtr st = IntPtr.Zero;
                if (StateListAt(states, i, &st) != 0 || st == IntPtr.Zero) continue;
                try
                {
                    int t = 50, s = 30;
                    StateGetTemp(st, &t);
                    StateGetSpeed(st, &s);
                    list.Add((t, s));
                }
                finally { Release(st); }
            }
        }
        finally { Release(states); }
        return list;
    }

    private void CleanupInternal()
    {
        IsAvailable = false;
        if (_manualFanTuning != IntPtr.Zero) { Release(_manualFanTuning); _manualFanTuning = IntPtr.Zero; }
        if (_tuningServices != IntPtr.Zero) { Release(_tuningServices); _tuningServices = IntPtr.Zero; }
        if (_perfServices != IntPtr.Zero) { Release(_perfServices); _perfServices = IntPtr.Zero; }
        if (_gpu != IntPtr.Zero) { Release(_gpu); _gpu = IntPtr.Zero; }
        if (_system != IntPtr.Zero)
        {
            _system = IntPtr.Zero;
            try { if (_fnTerminate != null) _fnTerminate(); } catch { }
        }
        if (_dllHandle != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_dllHandle); } catch { }
            _dllHandle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            RestoreDefault();
            CleanupInternal();
        }
    }

    // ==================== Verified ADLX C VTable Calls ====================
    // Every IADLXInterface starts with [0]=Acquire, [1]=Release, [2]=QueryInterface
    private static void Release(IntPtr p)
    {
        if (p == IntPtr.Zero) return;
        IntPtr* vt = *(IntPtr**)p;
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)vt[1])(p);
    }

    // IADLXSystemVtbl: [1]=GetGPUs, [8]=GetGPUTuningServices, [9]=GetPerformanceMonitoringServices
    private static int SysGetGPUs(IntPtr p, IntPtr* ppList) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[1])(p, ppList); }
    private static int SysGetTuningServices(IntPtr p, IntPtr* pp) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[8])(p, pp); }
    private static int SysGetPerfServices(IntPtr p, IntPtr* pp) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[9])(p, pp); }

    // IADLXList: [3]=Size, [11]=At_<TypedList>
    private static uint ListSize(IntPtr p) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vt[3])(p); }
    private static int GpuListAt(IntPtr p, uint idx, IntPtr* ppGpu) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vt[11])(p, idx, ppGpu); }
    private static int StateListAt(IntPtr p, uint idx, IntPtr* ppSt) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vt[11])(p, idx, ppSt); }

    // IADLXGPUVtbl: [5]=Type, [7]=Name, [18]=UniqueId
    private static int GpuType(IntPtr p, int* t) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vt[5])(p, t); }
    private static int GpuNamePtr(IntPtr p, byte** n) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, byte**, int>)vt[7])(p, n); }
    private static int GpuUniqueId(IntPtr p, int* uid) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vt[18])(p, uid); }

    // IADLXGPUTuningServicesVtbl: [5]=ResetToFactory, [10]=IsSupportedManualFanTuning, [16]=GetManualFanTuning
    private static int TuningResetToFactory(IntPtr p, IntPtr gpu) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[5])(p, gpu); }
    private static int TuningIsSupportedManualFan(IntPtr p, IntPtr gpu, byte* sup) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)vt[10])(p, gpu, sup); }
    private static int TuningGetManualFan(IntPtr p, IntPtr gpu, IntPtr* pp) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vt[16])(p, gpu, pp); }

    // IADLXManualFanTuningVtbl: [3]=GetFanTuningRanges, [4]=GetFanTuningStates, [7]=SetFanTuningStates, [8]=IsSupportedZeroRPM, [9]=GetZeroRPMState, [10]=SetZeroRPMState
    private static int MftGetRanges(IntPtr p, ADLX_IntRange* sr, ADLX_IntRange* tr) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, ADLX_IntRange*, ADLX_IntRange*, int>)vt[3])(p, sr, tr); }
    private static int MftGetStates(IntPtr p, IntPtr* pp) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[4])(p, pp); }
    private static int MftSetStates(IntPtr p, IntPtr list) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[7])(p, list); }
    private static int MftIsSupportedZeroRpm(IntPtr p, byte* sup) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)vt[8])(p, sup); }
    private static int MftGetZeroRpmState(IntPtr p, byte* cur) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)vt[9])(p, cur); }
    private static int MftSetZeroRpmState(IntPtr p, byte set) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, byte, int>)vt[10])(p, set); }

    // IADLXManualFanTuningStateVtbl: [3]=GetFanSpeed, [4]=SetFanSpeed, [5]=GetTemperature, [6]=SetTemperature
    private static int StateGetSpeed(IntPtr p, int* v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vt[3])(p, v); }
    private static int StateSetSpeed(IntPtr p, int v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)vt[4])(p, v); }
    private static int StateGetTemp(IntPtr p, int* v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vt[5])(p, v); }
    private static int StateSetTemp(IntPtr p, int v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)vt[6])(p, v); }

    // IADLXPerformanceMonitoringServicesVtbl: [18]=GetCurrentGPUMetrics
    private static int PerfGetCurrentGpuMetrics(IntPtr p, IntPtr gpu, IntPtr* pp) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vt[18])(p, gpu, pp); }

    // IADLXGPUMetricsVtbl: [4]=GPUUsage, [5]=GPUClockSpeed, [7]=GPUTemperature, [8]=GPUHotspotTemperature, [9]=GPUPower, [10]=GPUTotalBoardPower, [11]=GPUFanSpeed
    private static int MetricsGpuUsage(IntPtr p, double* v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)vt[4])(p, v); }
    private static int MetricsGpuClock(IntPtr p, int* v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vt[5])(p, v); }
    private static int MetricsGpuTemp(IntPtr p, double* v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)vt[7])(p, v); }
    private static int MetricsGpuHotspot(IntPtr p, double* v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)vt[8])(p, v); }
    private static int MetricsGpuPower(IntPtr p, double* v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)vt[9])(p, v); }
    private static int MetricsGpuTotalBoardPower(IntPtr p, double* v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)vt[10])(p, v); }
    private static int MetricsGpuFanSpeed(IntPtr p, int* v) { IntPtr* vt = *(IntPtr**)p; return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vt[11])(p, v); }

    [StructLayout(LayoutKind.Sequential)]
    private struct ADLX_IntRange
    {
        public int MinValue;
        public int MaxValue;
        public int Step;
    }
}
