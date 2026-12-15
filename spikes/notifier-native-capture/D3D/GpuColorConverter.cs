using System.Runtime.InteropServices;

namespace CaptureSpike.D3D;

/// GPU BGRA8 -> NV12 converter & scaler via ID3D11VideoProcessor (zero CPU pixel conversion),
/// plus a reusable staging readback helper for benchmarking raw VideoSource vs EncodedVideoSource.
internal sealed unsafe class GpuColorConverter : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorContentDesc
    {
        public uint InputFrameFormat;
        public uint InputFrameRateNum, InputFrameRateDen;
        public uint InputWidth, InputHeight;
        public uint OutputFrameRateNum, OutputFrameRateDen;
        public uint OutputWidth, OutputHeight;
        public uint Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorInputViewDesc
    {
        public uint FourCC;
        public uint ViewDimension; // 1 = D3D11_VPIV_DIMENSION_TEXTURE2D
        public uint MipSlice;
        public uint ArraySlice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorOutputViewDesc
    {
        public uint ViewDimension; // 1 = D3D11_VPOV_DIMENSION_TEXTURE2D
        public uint MipSlice;
        public uint FirstArraySlice, ArraySize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorStream
    {
        public int Enable;
        public uint OutputIndex;
        public uint InputFrameOrField;
        public uint PastFrames;
        public uint FutureFrames;
        public nint* ppPastSurfaces;
        public nint pInputSurface;
        public nint* ppFutureSurfaces;
        public nint* ppPastSurfacesRight;
        public nint pInputSurfaceRight;
        public nint* ppFutureSurfacesRight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private readonly nint _device;
    private readonly nint _ctx;
    private readonly nint _videoDevice;
    private readonly nint _videoCtx;
    private nint _enumerator;
    private nint _processor;
    private nint _nv12Tex;
    private nint _outputView;
    private nint _stagingTex;
    private uint _inW, _inH, _outW, _outH;
    private uint _stagingW, _stagingH, _stagingFmt;

    public GpuColorConverter(nint d3d11Device, nint d3d11Context)
    {
        _device = d3d11Device;
        _ctx = d3d11Context;
        _videoDevice = D3D11Native.QueryInterface(d3d11Device, D3D11Native.IidID3D11VideoDevice);
        _videoCtx = D3D11Native.QueryInterface(d3d11Context, D3D11Native.IidID3D11VideoContext);
    }

    public uint OutputWidth => _outW;
    public uint OutputHeight => _outH;
    public nint Nv12Texture => _nv12Tex;

    public nint ConvertBgraToNv12(nint bgraTex, uint inW, uint inH, uint outW, uint outH)
    {
        EnsurePipeline(inW, inH, outW, outH);

        VideoProcessorInputViewDesc ivDesc = new() { FourCC = 0, ViewDimension = 1, MipSlice = 0, ArraySlice = 0 };
        nint inputView = 0;
        // ID3D11VideoDevice::CreateVideoProcessorInputView is slot 8
        D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorInputViewDesc*, nint*, int>)(*(void***)_videoDevice)[8])(
            _videoDevice, bgraTex, _enumerator, &ivDesc, &inputView), "CreateVideoProcessorInputView");

        try
        {
            Rect srcRect = new() { Left = 0, Top = 0, Right = (int)inW, Bottom = (int)inH };
            Rect dstRect = new() { Left = 0, Top = 0, Right = (int)outW, Bottom = (int)outH };
            // Slot 30: VideoProcessorSetStreamSourceRect; Slot 31: VideoProcessorSetStreamDestRect; Slot 13: SetOutputTargetRect
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, Rect*, void>)(*(void***)_videoCtx)[30])(_videoCtx, _processor, 0, 1, &srcRect);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, Rect*, void>)(*(void***)_videoCtx)[31])(_videoCtx, _processor, 0, 1, &dstRect);
            ((delegate* unmanaged[Stdcall]<nint, nint, int, Rect*, void>)(*(void***)_videoCtx)[13])(_videoCtx, _processor, 1, &dstRect);

            VideoProcessorStream stream = new() { Enable = 1, pInputSurface = inputView };
            // Slot 53: ID3D11VideoContext::VideoProcessorBlt
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)(*(void***)_videoCtx)[53])(
                _videoCtx, _processor, _outputView, 0, 1, &stream), "VideoProcessorBlt");
            return _nv12Tex;
        }
        finally
        {
            D3D11Native.Release(ref inputView);
        }
    }

    /// Reads back tightly packed BGRA8 or NV12 bytes from a GPU texture (used only to benchmark raw VideoSource).
    public void ReadbackToByteArray(nint tex, uint width, uint height, uint format, byte[] dst)
    {
        if (_stagingTex == 0 || _stagingW != width || _stagingH != height || _stagingFmt != format)
        {
            D3D11Native.Release(ref _stagingTex);
            _stagingTex = D3D11Native.CreateTexture2D(_device, width, height, format, D3D11Native.D3d11UsageStaging, 0, D3D11Native.D3d11CpuAccessRead);
            _stagingW = width; _stagingH = height; _stagingFmt = format;
        }
        D3D11Native.CopyResource(_ctx, _stagingTex, tex);
        var mapped = D3D11Native.MapRead(_ctx, _stagingTex);
        try
        {
            int rowBytes = format == D3D11Native.DxgiFormatNv12 ? (int)width : (int)width * 4;
            int rows = format == D3D11Native.DxgiFormatNv12 ? (int)(height + height / 2) : (int)height;
            fixed (byte* pDst = dst)
            {
                for (int y = 0; y < rows; y++)
                    Buffer.MemoryCopy((byte*)mapped.pData + y * mapped.RowPitch, pDst + y * rowBytes, rowBytes, rowBytes);
            }
        }
        finally { D3D11Native.Unmap(_ctx, _stagingTex); }
    }

    private void EnsurePipeline(uint inW, uint inH, uint outW, uint outH)
    {
        if (_processor != 0 && _inW == inW && _inH == inH && _outW == outW && _outH == outH) return;
        ReleasePipeline();

        VideoProcessorContentDesc desc = new()
        {
            InputFrameFormat = 0, // Progressive
            InputFrameRateNum = 60, InputFrameRateDen = 1,
            InputWidth = inW, InputHeight = inH,
            OutputFrameRateNum = 60, OutputFrameRateDen = 1,
            OutputWidth = outW, OutputHeight = outH,
            Usage = 1 // D3D11_VIDEO_USAGE_OPTIMAL_SPEED
        };
        // Slot 10: CreateVideoProcessorEnumerator; Slot 4: CreateVideoProcessor
        nint enumPtr = 0, procPtr = 0, ovPtr = 0;
        D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, VideoProcessorContentDesc*, nint*, int>)(*(void***)_videoDevice)[10])(
            _videoDevice, &desc, &enumPtr), "CreateVideoProcessorEnumerator");
        _enumerator = enumPtr;
        D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, nint*, int>)(*(void***)_videoDevice)[4])(
            _videoDevice, _enumerator, 0, &procPtr), "CreateVideoProcessor");
        _processor = procPtr;

        _nv12Tex = D3D11Native.CreateTexture2D(_device, outW, outH, D3D11Native.DxgiFormatNv12,
            D3D11Native.D3d11UsageDefault, D3D11Native.D3d11BindRenderTarget | D3D11Native.D3d11BindShaderResource | D3D11Native.D3d11BindVideoEncoder);
        VideoProcessorOutputViewDesc ovDesc = new() { ViewDimension = 1, MipSlice = 0, FirstArraySlice = 0, ArraySize = 1 };
        // Slot 9: CreateVideoProcessorOutputView
        D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorOutputViewDesc*, nint*, int>)(*(void***)_videoDevice)[9])(
            _videoDevice, _nv12Tex, _enumerator, &ovDesc, &ovPtr), "CreateVideoProcessorOutputView");
        _outputView = ovPtr;

        _inW = inW; _inH = inH; _outW = outW; _outH = outH;
    }

    private void ReleasePipeline()
    {
        D3D11Native.Release(ref _outputView);
        D3D11Native.Release(ref _nv12Tex);
        D3D11Native.Release(ref _processor);
        D3D11Native.Release(ref _enumerator);
    }

    public void Dispose()
    {
        ReleasePipeline();
        D3D11Native.Release(ref _stagingTex);
        var vc = _videoCtx; D3D11Native.Release(ref vc);
        var vd = _videoDevice; D3D11Native.Release(ref vd);
    }
}
