using System.Runtime.InteropServices;

namespace CaptureSpike.D3D;

/// Minimal D3D11 and DXGI COM vtable helpers verified against Windows SDK 10.0.26100.0 headers.
internal static unsafe class D3D11Native
{
    public const uint D3d11SdkVersion = 7;
    public const int D3dDriverTypeHardware = 1;
    public const uint D3d11CreateDeviceBgraSupport = 0x20;
    public const uint D3d11CreateDeviceVideoSupport = 0x800;

    public const uint DxgiFormatB8G8R8A8Unorm = 87;
    public const uint DxgiFormatNv12 = 103;
    public const uint D3d11UsageDefault = 0;
    public const uint D3d11UsageStaging = 3;
    public const uint D3d11BindShaderResource = 0x8;
    public const uint D3d11BindRenderTarget = 0x20;
    public const uint D3d11BindVideoEncoder = 0x400;
    public const uint D3d11CpuAccessRead = 0x20000;
    public const uint D3d11MapRead = 1;

    public static readonly Guid IidIDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    public static readonly Guid IidIDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    public static readonly Guid IidID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    public static readonly Guid IidID3D11VideoDevice = new("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
    public static readonly Guid IidID3D11VideoContext = new("61F21C45-3C0E-4a74-9CEA-67100D9AD5E4");
    public static readonly Guid IidID3D10Multithread = new("9B7E4E00-342C-4106-A19F-4F2704F689F0");

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11MappedSubresource
    {
        public nint pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11Box
    {
        public uint left, top, front, right, bottom, back;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DxgiOutputDesc
    {
        public fixed char DeviceName[32];
        public int Left, Top, Right, Bottom;
        public int AttachedToDesktop;
        public uint Rotation;
        public nint Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DxgiOutduplFrameInfo
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public int PointerPositionX, PointerPositionY;
        public int PointerVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [DllImport("d3d11.dll")]
    public static extern int D3D11CreateDevice(
        nint pAdapter, int driverType, nint software, uint flags,
        uint* pFeatureLevels, uint featureLevels, uint sdkVersion,
        nint* ppDevice, uint* pFeatureLevel, nint* ppImmediateContext);

    [DllImport("d3d11.dll")]
    public static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, nint* graphicsDevice);

    public static void Check(int hr, string op)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    public static void Release(ref nint ptr)
    {
        if (ptr == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)ptr)[2])(ptr);
        ptr = 0;
    }

    public static nint QueryInterface(nint obj, Guid iid)
    {
        nint res = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)obj)[0])(obj, &iid, &res);
        Check(hr, $"QI {iid}");
        return res;
    }

    public static void EnableMultithreadProtection(nint d3d11Device)
    {
        nint mt = 0;
        var iid = IidID3D10Multithread;
        if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)d3d11Device)[0])(d3d11Device, &iid, &mt) >= 0 && mt != 0)
        {
            // ID3D10Multithread::SetMultithreadProtected is slot 5
            ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(void***)mt)[5])(mt, 1);
            Release(ref mt);
        }
    }

    public static nint CreateTexture2D(nint device, uint width, uint height, uint format, uint usage, uint bindFlags, uint cpuAccess = 0)
    {
        D3D11Texture2DDesc desc = new()
        {
            Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = format,
            SampleCount = 1, SampleQuality = 0, Usage = usage, BindFlags = bindFlags, CPUAccessFlags = cpuAccess
        };
        nint tex = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, D3D11Texture2DDesc*, nint, nint*, int>)(*(void***)device)[5])(device, &desc, 0, &tex), "CreateTexture2D");
        return tex;
    }

    public static D3D11Texture2DDesc GetTextureDesc(nint tex)
    {
        D3D11Texture2DDesc desc = default;
        ((delegate* unmanaged[Stdcall]<nint, D3D11Texture2DDesc*, void>)(*(void***)tex)[10])(tex, &desc);
        return desc;
    }

    public static void CopySubresourceRegion(nint ctx, nint dst, uint dstX, uint dstY, nint src, D3D11Box* srcBox = null)
        => ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)(*(void***)ctx)[46])(
            ctx, dst, 0, dstX, dstY, 0, src, 0, srcBox);

    public static void CopyResource(nint ctx, nint dst, nint src)
        => ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)(*(void***)ctx)[47])(ctx, dst, src);

    public static void Flush(nint ctx)
        => ((delegate* unmanaged[Stdcall]<nint, void>)(*(void***)ctx)[111])(ctx);

    public static D3D11MappedSubresource MapRead(nint ctx, nint resource)
    {
        D3D11MappedSubresource mapped = default;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11MappedSubresource*, int>)(*(void***)ctx)[14])(
            ctx, resource, 0, D3d11MapRead, 0, &mapped), "Map");
        return mapped;
    }

    public static void Unmap(nint ctx, nint resource)
        => ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)(*(void***)ctx)[15])(ctx, resource, 0);
}
