using CaptureSpike.D3D;
using CaptureSpike.Win32;

namespace CaptureSpike.Capture;

/// DXGI Desktop Duplication capturer for benchmarking against WGC (fps, CPU, cursor metadata, monitor switch).
internal sealed unsafe class DxgiCapturer : IDisposable
{
    private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
    private const int DxgiErrorAccessLost = unchecked((int)0x887A0026);
    private static readonly Guid IidIDXGIAdapter = new("2411e7e1-12ac-4ccf-bd14-9798e8534dc0");

    private readonly nint _device;
    private readonly nint _ctx;
    private nint _duplication;
    private nint _latestTex;

    public DxgiCapturer(nint d3d11Device, nint d3d11Context)
    {
        _device = d3d11Device;
        _ctx = d3d11Context;
    }

    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public long FramesCaptured { get; private set; }
    public int LastPointerX { get; private set; }
    public int LastPointerY { get; private set; }
    public bool LastPointerVisible { get; private set; }

    public void StartMonitor(MonitorInfo monitor)
    {
        Stop();
        var dxgiDev = D3D11Native.QueryInterface(_device, D3D11Native.IidIDXGIDevice);
        nint adapter = 0;
        try
        {
            var adapterIid = IidIDXGIAdapter;
            // IDXGIDevice::GetParent (slot 6) or GetAdapter (slot 7)
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)dxgiDev)[6])(dxgiDev, &adapterIid, &adapter), "GetParent(Adapter)");
            for (uint i = 0; ; i++)
            {
                nint output = 0;
                // IDXGIAdapter::EnumOutputs is slot 7
                int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(void***)adapter)[7])(adapter, i, &output);
                if (hr < 0) break;
                try
                {
                    D3D11Native.DxgiOutputDesc desc = default;
                    // IDXGIOutput::GetDesc is slot 7
                    D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, D3D11Native.DxgiOutputDesc*, int>)(*(void***)output)[7])(output, &desc), "Output.GetDesc");
                    if (desc.Monitor == monitor.HMonitor)
                    {
                        var out1 = D3D11Native.QueryInterface(output, D3D11Native.IidIDXGIOutput1);
                        try
                        {
                            nint dup = 0;
                            // IDXGIOutput1::DuplicateOutput is slot 22
                            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(void***)out1)[22])(out1, _device, &dup), "DuplicateOutput");
                            _duplication = dup;
                            Width = (uint)(desc.Right - desc.Left);
                            Height = (uint)(desc.Bottom - desc.Top);
                            _latestTex = D3D11Native.CreateTexture2D(_device, Width, Height, D3D11Native.DxgiFormatB8G8R8A8Unorm,
                                D3D11Native.D3d11UsageDefault, D3D11Native.D3d11BindRenderTarget | D3D11Native.D3d11BindShaderResource);
                            return;
                        }
                        finally { D3D11Native.Release(ref out1); }
                    }
                }
                finally { D3D11Native.Release(ref output); }
            }
        }
        finally
        {
            D3D11Native.Release(ref adapter);
            D3D11Native.Release(ref dxgiDev);
        }
        throw new InvalidOperationException($"No DXGI output found for monitor {monitor.DeviceName}");
    }

    public bool TryAcquireNextFrame(uint timeoutMs, out nint bgraTex, out bool newDesktopUpdate)
    {
        newDesktopUpdate = false;
        if (_duplication == 0) { bgraTex = 0; return false; }

        D3D11Native.DxgiOutduplFrameInfo info = default;
        nint res = 0;
        // IDXGIOutputDuplication::AcquireNextFrame is slot 8
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, D3D11Native.DxgiOutduplFrameInfo*, nint*, int>)(*(void***)_duplication)[8])(
            _duplication, timeoutMs, &info, &res);
        if (hr == DxgiErrorWaitTimeout)
        {
            bgraTex = FramesCaptured > 0 ? _latestTex : 0;
            return FramesCaptured > 0;
        }
        if (hr == DxgiErrorAccessLost) throw new InvalidOperationException("DXGI_ERROR_ACCESS_LOST");
        D3D11Native.Check(hr, "AcquireNextFrame");

        try
        {
            if (info.LastMouseUpdateTime > 0)
            {
                LastPointerX = info.PointerPositionX;
                LastPointerY = info.PointerPositionY;
                LastPointerVisible = info.PointerVisible != 0;
            }
            if (info.LastPresentTime > 0)
            {
                var tex = D3D11Native.QueryInterface(res, D3D11Native.IidID3D11Texture2D);
                try { D3D11Native.CopyResource(_ctx, _latestTex, tex); }
                finally { D3D11Native.Release(ref tex); }
                FramesCaptured++;
                newDesktopUpdate = true;
            }
            bgraTex = _latestTex;
            return true;
        }
        finally
        {
            D3D11Native.Release(ref res);
            // IDXGIOutputDuplication::ReleaseFrame is slot 14
            _ = ((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)_duplication)[14])(_duplication);
        }
    }

    public void Stop()
    {
        D3D11Native.Release(ref _latestTex);
        D3D11Native.Release(ref _duplication);
    }

    public void Dispose() => Stop();
}
