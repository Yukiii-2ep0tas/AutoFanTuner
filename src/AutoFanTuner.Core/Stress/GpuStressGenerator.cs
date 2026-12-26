using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AutoFanTuner.Core.Stress;

/// <summary>
/// Ultra-lightweight native Direct3D 11 Compute Shader GPU thermal heater.
/// Uses built-in Windows d3d11.dll + d3dcompiler_47.dll via zero-dependency P/Invoke COM calls,
/// works across AMD Radeon (incl. RX 9070 XT), NVIDIA RTX, and Intel Arc GPUs.
/// </summary>
public sealed unsafe class GpuStressGenerator : IStressGenerator
{
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private volatile float _intensity;

    public string Name => "内置轻量 GPU 发热源 (Direct3D 11 Compute Shader)";
    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;
    public float TargetIntensity => _intensity;
    public string? LastError { get; private set; }

    private const string HlslShader = @"
RWStructuredBuffer<float4> OutBuf : register(u0);
[numthreads(256, 1, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    uint idx = dtid.x & 65535;
    float4 a = float4(1.00013f, 0.99987f, 1.00029f, 0.99971f) + float(idx) * 1e-6f;
    float4 b = float4(0.99991f, 1.00009f, 0.99983f, 1.00017f);
    float4 c = float4(0.31415f, 0.27182f, 0.14142f, 0.17320f);
    [loop]
    for (int i = 0; i < 600; i++)
    {
        c = mad(a, b, c);
        a = mad(b, c, -a * 0.999f);
        b = mad(c, a, -b * 0.999f);
    }
    OutBuf[idx] = c;
}";

    public void Start(float intensity = 1.0f)
    {
        Stop();
        LastError = null;
        _intensity = Math.Clamp(intensity, 0.05f, 1.0f);
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _worker = Task.Factory.StartNew(() => RunD3D11Loop(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void SetIntensity(float intensity)
    {
        _intensity = Math.Clamp(intensity, 0f, 1f);
    }

    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        _intensity = 0f;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            if (_worker != null)
            {
                try { _worker.Wait(1000); } catch { }
                _worker = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// Verifies D3D11 device + HLSL compute shader compilation works on this PC (quick 1-dispatch probe).
    /// </summary>
    public bool ProbeDevice(out string statusMessage)
    {
        IntPtr device = IntPtr.Zero, context = IntPtr.Zero, shaderBlob = IntPtr.Zero, errBlob = IntPtr.Zero;
        IntPtr cs = IntPtr.Zero;
        try
        {
            int hr = CreateHardwareDevice(out device, out context);
            if (hr < 0 || device == IntPtr.Zero)
            {
                statusMessage = $"D3D11 设备初始化失败 (0x{hr:X8})";
                return false;
            }

            hr = CompileComputeShader(out shaderBlob, out errBlob);
            if (hr < 0 || shaderBlob == IntPtr.Zero)
            {
                statusMessage = $"HLSL 编译失败 (0x{hr:X8})";
                return false;
            }

            IntPtr codePtr = BlobGetBufferPointer(shaderBlob);
            nuint codeSize = BlobGetBufferSize(shaderBlob);
            hr = DeviceCreateComputeShader(device, codePtr, codeSize, IntPtr.Zero, out cs);
            if (hr < 0 || cs == IntPtr.Zero)
            {
                statusMessage = $"Compute Shader 创建失败 (0x{hr:X8})";
                return false;
            }

            statusMessage = "Direct3D 11 Compute Shader 就绪";
            return true;
        }
        catch (Exception ex)
        {
            statusMessage = $"GPU 探针异常: {ex.Message}";
            return false;
        }
        finally
        {
            SafeRelease(cs);
            SafeRelease(shaderBlob);
            SafeRelease(errBlob);
            SafeRelease(context);
            SafeRelease(device);
        }
    }

    private void RunD3D11Loop(CancellationToken ct)
    {
        IntPtr device = IntPtr.Zero, context = IntPtr.Zero, shaderBlob = IntPtr.Zero, errBlob = IntPtr.Zero;
        IntPtr cs = IntPtr.Zero, buffer = IntPtr.Zero, uav = IntPtr.Zero;

        try
        {
            int hr = CreateHardwareDevice(out device, out context);
            if (hr < 0 || device == IntPtr.Zero)
            {
                LastError = $"无法创建 Direct3D 11 硬件设备 (HRESULT=0x{hr:X8})";
                return;
            }

            hr = CompileComputeShader(out shaderBlob, out errBlob);
            if (hr < 0 || shaderBlob == IntPtr.Zero)
            {
                LastError = $"HLSL Compute Shader 编译失败 (HRESULT=0x{hr:X8})";
                return;
            }

            IntPtr codePtr = BlobGetBufferPointer(shaderBlob);
            nuint codeSize = BlobGetBufferSize(shaderBlob);
            hr = DeviceCreateComputeShader(device, codePtr, codeSize, IntPtr.Zero, out cs);
            if (hr < 0 || cs == IntPtr.Zero)
            {
                LastError = $"CreateComputeShader 失败 (HRESULT=0x{hr:X8})";
                return;
            }

            const uint elemCount = 65536;
            const uint stride = 16; // float4
            var bufDesc = new D3D11BufferDesc
            {
                ByteWidth = elemCount * stride,
                Usage = 0, // D3D11_USAGE_DEFAULT
                BindFlags = 0x80, // D3D11_BIND_UNORDERED_ACCESS
                CPUAccessFlags = 0,
                MiscFlags = 0x40, // D3D11_RESOURCE_MISC_BUFFER_STRUCTURED
                StructureByteStride = stride
            };
            hr = DeviceCreateBuffer(device, ref bufDesc, IntPtr.Zero, out buffer);
            if (hr < 0 || buffer == IntPtr.Zero)
            {
                LastError = $"CreateBuffer 失败 (HRESULT=0x{hr:X8})";
                return;
            }

            var uavDesc = new D3D11UavDesc
            {
                Format = 0, // DXGI_FORMAT_UNKNOWN for structured buffer
                ViewDimension = 1, // D3D11_UAV_DIMENSION_BUFFER
                FirstElement = 0,
                NumElements = elemCount,
                Flags = 0
            };
            hr = DeviceCreateUnorderedAccessView(device, buffer, ref uavDesc, out uav);
            if (hr < 0 || uav == IntPtr.Zero)
            {
                LastError = $"CreateUnorderedAccessView 失败 (HRESULT=0x{hr:X8})";
                return;
            }

            ContextCSSetShader(context, cs);
            ContextCSSetUnorderedAccessViews(context, 0, 1, &uav);

            var sw = Stopwatch.StartNew();
            const double frameWindowMs = 20.0;

            while (!ct.IsCancellationRequested)
            {
                float duty = _intensity;
                if (duty <= 0.01f)
                {
                    Thread.Sleep(20);
                    continue;
                }

                sw.Restart();
                // Scale dispatch threadgroups with intensity so GPU stays smooth and never hits TDR (2s watchdog)
                uint groups = (uint)Math.Clamp((int)(256 * (0.4 + 0.6 * duty)), 64, 512);
                int batches = duty >= 0.9f ? 4 : 2;
                for (int b = 0; b < batches && !ct.IsCancellationRequested; b++)
                {
                    ContextDispatch(context, groups, 1, 1);
                }
                ContextFlush(context);

                double elapsed = sw.Elapsed.TotalMilliseconds;
                int sleepMs = duty >= 0.95f
                    ? 2
                    : (int)Math.Clamp(frameWindowMs * (1.0 - duty) * 2.0 - elapsed, 2, 40);
                if (sleepMs > 0) Thread.Sleep(sleepMs);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        finally
        {
            SafeRelease(uav);
            SafeRelease(buffer);
            SafeRelease(cs);
            SafeRelease(shaderBlob);
            SafeRelease(errBlob);
            SafeRelease(context);
            SafeRelease(device);
        }
    }

    private static int CreateHardwareDevice(out IntPtr device, out IntPtr context)
    {
        uint[] featureLevels = { 0xb100, 0xb000 }; // 11_1, 11_0
        return D3D11CreateDevice(
            IntPtr.Zero,
            1, // D3D_DRIVER_TYPE_HARDWARE
            IntPtr.Zero,
            0,
            featureLevels,
            (uint)featureLevels.Length,
            7, // D3D11_SDK_VERSION
            out device,
            out _,
            out context);
    }

    private static int CompileComputeShader(out IntPtr shaderBlob, out IntPtr errBlob)
    {
        var bytes = Encoding.ASCII.GetBytes(HlslShader);
        fixed (byte* pSrc = bytes)
        {
            return D3DCompile(
                (IntPtr)pSrc,
                (nuint)bytes.Length,
                "AutoFanGpuHeat.hlsl",
                IntPtr.Zero,
                IntPtr.Zero,
                "CSMain",
                "cs_5_0",
                0x8000, // D3DCOMPILE_OPTIMIZATION_LEVEL3
                0,
                out shaderBlob,
                out errBlob);
        }
    }

    // COM vtable helpers (x64 standard ID3D11Device / ID3D11DeviceContext / ID3DBlob slot indices)
    private static void SafeRelease(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        IntPtr* vtbl = *(IntPtr**)ptr;
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2];
        release(ptr);
    }

    private static IntPtr BlobGetBufferPointer(IntPtr blob)
    {
        IntPtr* vtbl = *(IntPtr**)blob;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)vtbl[3];
        return fn(blob);
    }

    private static nuint BlobGetBufferSize(IntPtr blob)
    {
        IntPtr* vtbl = *(IntPtr**)blob;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, nuint>)vtbl[4];
        return fn(blob);
    }

    // ID3D11Device: [3]=CreateBuffer, [8]=CreateUnorderedAccessView, [18]=CreateComputeShader
    private static int DeviceCreateBuffer(IntPtr dev, ref D3D11BufferDesc desc, IntPtr initData, out IntPtr buf)
    {
        IntPtr* vtbl = *(IntPtr**)dev;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D11BufferDesc*, IntPtr, IntPtr*, int>)vtbl[3];
        fixed (D3D11BufferDesc* pDesc = &desc)
        fixed (IntPtr* pBuf = &buf)
            return fn(dev, pDesc, initData, pBuf);
    }

    private static int DeviceCreateUnorderedAccessView(IntPtr dev, IntPtr res, ref D3D11UavDesc desc, out IntPtr uav)
    {
        IntPtr* vtbl = *(IntPtr**)dev;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D3D11UavDesc*, IntPtr*, int>)vtbl[8];
        fixed (D3D11UavDesc* pDesc = &desc)
        fixed (IntPtr* pUav = &uav)
            return fn(dev, res, pDesc, pUav);
    }

    private static int DeviceCreateComputeShader(IntPtr dev, IntPtr code, nuint len, IntPtr linkage, out IntPtr cs)
    {
        IntPtr* vtbl = *(IntPtr**)dev;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, nuint, IntPtr, IntPtr*, int>)vtbl[18];
        fixed (IntPtr* pCs = &cs)
            return fn(dev, code, len, linkage, pCs);
    }

    // ID3D11DeviceContext: [41]=Dispatch, [68]=CSSetUnorderedAccessViews, [69]=CSSetShader, [111]=Flush
    private static void ContextDispatch(IntPtr ctx, uint x, uint y, uint z)
    {
        IntPtr* vtbl = *(IntPtr**)ctx;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, void>)vtbl[41];
        fn(ctx, x, y, z);
    }

    private static void ContextCSSetUnorderedAccessViews(IntPtr ctx, uint startSlot, uint numViews, IntPtr* uavs)
    {
        IntPtr* vtbl = *(IntPtr**)ctx;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, uint*, void>)vtbl[68];
        fn(ctx, startSlot, numViews, uavs, null);
    }

    private static void ContextCSSetShader(IntPtr ctx, IntPtr cs)
    {
        IntPtr* vtbl = *(IntPtr**)ctx;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, uint, void>)vtbl[69];
        fn(ctx, cs, null, 0);
    }

    private static void ContextFlush(IntPtr ctx)
    {
        IntPtr* vtbl = *(IntPtr**)ctx;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, void>)vtbl[111];
        fn(ctx);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11BufferDesc
    {
        public uint ByteWidth;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
        public uint StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11UavDesc
    {
        public uint Format;
        public uint ViewDimension;
        public uint FirstElement;
        public uint NumElements;
        public uint Flags;
    }

    [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        uint driverType,
        IntPtr software,
        uint flags,
        [In] uint[] pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(
        IntPtr pSrcData,
        nuint srcDataSize,
        string? pSourceName,
        IntPtr pDefines,
        IntPtr pInclude,
        string pEntrypoint,
        string pTarget,
        uint flags1,
        uint flags2,
        out IntPtr ppCode,
        out IntPtr ppErrorMsgs);

    public void Dispose() => Stop();
}
