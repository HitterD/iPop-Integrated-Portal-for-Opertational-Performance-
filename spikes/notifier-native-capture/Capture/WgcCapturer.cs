using System.Runtime.InteropServices;
using CaptureSpike.D3D;
using CaptureSpike.Win32;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace CaptureSpike.Capture;

/// Captures one monitor (or all monitors composited on GPU) via Windows.Graphics.Capture.
internal sealed unsafe class WgcCapturer : IDisposable
{
    private static readonly Guid IidIGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidIGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidIDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, nint* hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")]
    private static extern int WindowsDeleteString(nint hstring);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll")]
    private static extern int RoGetActivationFactory(nint activatableClassId, Guid* iid, nint* factory);

    private sealed class MonitorTarget : IDisposable
    {
        public required MonitorInfo Info { get; init; }
        public required GraphicsCaptureItem Item { get; init; }
        public required Direct3D11CaptureFramePool Pool { get; init; }
        public required GraphicsCaptureSession Session { get; init; }
        public readonly object Lock = new();
        public nint LatestTex;
        public uint Width, Height;
        public long FramesArrived;

        public void Dispose()
        {
            Session.Dispose();
            Pool.Dispose();
            lock (Lock) { D3D11Native.Release(ref LatestTex); }
        }
    }

    private readonly nint _device;
    private readonly nint _ctx;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly List<MonitorTarget> _targets = [];
    private readonly object _latestLock = new();
    private nint _compositeTex;
    private uint _compW, _compH;
    private PixelRect _virtualBounds;
    private bool _cursorEnabled = true;

    public WgcCapturer(nint d3d11Device, nint d3d11Context)
    {
        _device = d3d11Device;
        _ctx = d3d11Context;
        var dxgi = D3D11Native.QueryInterface(d3d11Device, D3D11Native.IidIDXGIDevice);
        nint winrtPtr = 0;
        try
        {
            D3D11Native.Check(D3D11Native.CreateDirect3D11DeviceFromDXGIDevice(dxgi, &winrtPtr), "CreateDirect3D11DeviceFromDXGIDevice");
            _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(winrtPtr);
        }
        finally
        {
            D3D11Native.Release(ref winrtPtr);
            D3D11Native.Release(ref dxgi);
        }
    }

    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }
    public bool IsAllMode { get; private set; }
    public long TotalFramesArrived => _targets.Sum(t => Interlocked.Read(ref t.FramesArrived));

    public void StartMonitor(MonitorInfo monitor, bool captureCursor = true)
    {
        StopTargets();
        _cursorEnabled = captureCursor;
        IsAllMode = false;
        OutputWidth = monitor.Bounds.Width;
        OutputHeight = monitor.Bounds.Height;
        _targets.Add(CreateTarget(monitor));
    }

    public void StartAll(IReadOnlyList<MonitorInfo> monitors, bool captureCursor = true)
    {
        StopTargets();
        _cursorEnabled = captureCursor;
        IsAllMode = true;
        _virtualBounds = Monitors.VirtualBounds();
        OutputWidth = _virtualBounds.Width;
        OutputHeight = _virtualBounds.Height;
        EnsureCompositeTexture((uint)OutputWidth, (uint)OutputHeight);
        foreach (var m in monitors)
            _targets.Add(CreateTarget(m));
    }

    /// Copies the latest frame(s) into a caller-owned or composite GPU BGRA8 texture. Returns false if no frame yet.
    public bool TryAcquireFrameTexture(out nint bgraTex, out uint width, out uint height)
    {
        if (!IsAllMode)
        {
            var t = _targets[0];
            lock (t.Lock)
            {
                if (t.LatestTex == 0) { bgraTex = 0; width = 0; height = 0; return false; }
                EnsureCompositeTexture(t.Width, t.Height);
                D3D11Native.CopyResource(_ctx, _compositeTex, t.LatestTex);
                bgraTex = _compositeTex;
                width = t.Width;
                height = t.Height;
                return true;
            }
        }

        bool any = false;
        foreach (var t in _targets)
        {
            lock (t.Lock)
            {
                if (t.LatestTex == 0) continue;
                any = true;
                uint dstX = (uint)Math.Max(0, t.Info.Bounds.Left - _virtualBounds.Left);
                uint dstY = (uint)Math.Max(0, t.Info.Bounds.Top - _virtualBounds.Top);
                D3D11Native.CopySubresourceRegion(_ctx, _compositeTex, dstX, dstY, t.LatestTex);
            }
        }
        bgraTex = any ? _compositeTex : 0;
        width = _compW;
        height = _compH;
        return any;
    }

    private MonitorTarget CreateTarget(MonitorInfo monitor)
    {
        var item = CreateItemForMonitor(monitor.HMonitor);
        var size = item.Size;
        var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
        var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = _cursorEnabled;
        if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            session.IsBorderRequired = false;

        var target = new MonitorTarget { Info = monitor, Item = item, Pool = pool, Session = session, Width = (uint)size.Width, Height = (uint)size.Height };
        pool.FrameArrived += (sender, _) =>
        {
            using var frame = sender.TryGetNextFrame();
            if (frame is null) return;
            var srcTex = ExtractTexture(frame.Surface);
            try
            {
                var desc = D3D11Native.GetTextureDesc(srcTex);
                lock (target.Lock)
                {
                    if (target.LatestTex == 0 || target.Width != desc.Width || target.Height != desc.Height)
                    {
                        D3D11Native.Release(ref target.LatestTex);
                        target.LatestTex = D3D11Native.CreateTexture2D(
                            _device, desc.Width, desc.Height, D3D11Native.DxgiFormatB8G8R8A8Unorm,
                            D3D11Native.D3d11UsageDefault, D3D11Native.D3d11BindRenderTarget | D3D11Native.D3d11BindShaderResource);
                        target.Width = desc.Width;
                        target.Height = desc.Height;
                    }
                    D3D11Native.CopyResource(_ctx, target.LatestTex, srcTex);
                }
                Interlocked.Increment(ref target.FramesArrived);
            }
            finally { D3D11Native.Release(ref srcTex); }
        };
        session.StartCapture();
        return target;
    }

    private void EnsureCompositeTexture(uint w, uint h)
    {
        lock (_latestLock)
        {
            if (_compositeTex != 0 && _compW == w && _compH == h) return;
            D3D11Native.Release(ref _compositeTex);
            _compositeTex = D3D11Native.CreateTexture2D(
                _device, w, h, D3D11Native.DxgiFormatB8G8R8A8Unorm,
                D3D11Native.D3d11UsageDefault, D3D11Native.D3d11BindRenderTarget | D3D11Native.D3d11BindShaderResource);
            _compW = w;
            _compH = h;
        }
    }

    private static GraphicsCaptureItem CreateItemForMonitor(nint hMonitor)
    {
        const string classId = "Windows.Graphics.Capture.GraphicsCaptureItem";
        nint hstr = 0, factory = 0, itemPtr = 0;
        try
        {
            D3D11Native.Check(WindowsCreateString(classId, classId.Length, &hstr), "WindowsCreateString");
            var interopIid = IidIGraphicsCaptureItemInterop;
            D3D11Native.Check(RoGetActivationFactory(hstr, &interopIid, &factory), "RoGetActivationFactory");
            var itemIid = IidIGraphicsCaptureItem;
            // IGraphicsCaptureItemInterop::CreateForMonitor is slot 4
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(void***)factory)[4])(
                factory, hMonitor, &itemIid, &itemPtr), "CreateForMonitor");
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            D3D11Native.Release(ref itemPtr);
            D3D11Native.Release(ref factory);
            if (hstr != 0) _ = WindowsDeleteString(hstr);
        }
    }

    private static nint ExtractTexture(IDirect3DSurface surface)
    {
        var abi = ((IWinRTObject)surface).NativeObject.ThisPtr;
        var access = D3D11Native.QueryInterface(abi, IidIDirect3DDxgiInterfaceAccess);
        try
        {
            nint tex = 0;
            var iid = D3D11Native.IidID3D11Texture2D;
            // IDirect3DDxgiInterfaceAccess::GetInterface is slot 3
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)access)[3])(
                access, &iid, &tex), "GetInterface(ID3D11Texture2D)");
            return tex;
        }
        finally { D3D11Native.Release(ref access); }
    }

    private void StopTargets()
    {
        foreach (var t in _targets) t.Dispose();
        _targets.Clear();
    }

    public void Dispose()
    {
        StopTargets();
        lock (_latestLock) { D3D11Native.Release(ref _compositeTex); }
        _winrtDevice.Dispose();
    }
}
