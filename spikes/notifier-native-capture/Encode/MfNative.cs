using System.Runtime.InteropServices;

namespace CaptureSpike.Encode;

/// Media Foundation P/Invoke, GUIDs, and COM vtable helpers verified against Windows SDK 10.0.26100.0 headers.
internal static unsafe class MfNative
{
    public const uint MfVersion = 0x00020070;
    public const uint MftEnumFlagHardware = 0x00000004;
    public const uint MftEnumFlagSortAndFilter = 0x00000040;
    public const uint MftMessageCommandFlush = 0x0;
    public const uint MftMessageSetD3dManager = 0x2;
    public const uint MftMessageNotifyBeginStreaming = 0x10000000;
    public const uint MftMessageNotifyStartOfStream = 0x10000003;
    public const uint MfEventNeedInput = 601;
    public const uint MfEventHaveOutput = 602;
    public const int MfETransformStreamChange = unchecked((int)0xC00D6D61);
    public const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);

    public static readonly Guid MftCategoryVideoEncoder = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    public static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MfVideoFormatNv12 = new(0x3231564E, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    public static readonly Guid MfVideoFormatH264 = new(0x34363248, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);

    public static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MfMtAvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MfMtFrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MfMtFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MfMtInterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MfMtPixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MfMtMpeg2Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");

    public static readonly Guid MfTransformAsync = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    public static readonly Guid MfTransformAsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    public static readonly Guid MfSaD3d11Aware = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
    public static readonly Guid MftFriendlyName = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
    public static readonly Guid MfSampleExtensionCleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

    public static readonly Guid CodecApiLowLatencyMode = new("9C27891A-ED7A-40e1-88E8-B22727A024EE");
    public static readonly Guid CodecApiRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CodecApiMeanBitrate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid CodecApiGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid CodecApiDefaultBCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid CodecApiForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    public static readonly Guid IidIMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    public static readonly Guid IidIMFMediaEventGenerator = new("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D");
    public static readonly Guid IidICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    public static readonly Guid IidID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    [StructLayout(LayoutKind.Sequential)]
    public struct MftRegisterTypeInfo { public Guid guidMajorType; public Guid guidSubtype; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MftOutputStreamInfo { public uint dwFlags; public uint cbSize; public uint cbAlignment; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MftOutputDataBuffer { public uint dwStreamID; public nint pSample; public uint dwStatus; public nint pEvents; }

    [StructLayout(LayoutKind.Sequential)]
    public struct VariantUi4OrBool { public ushort vt; public ushort r1, r2, r3; public uint val; public uint pad; }

    [DllImport("mfplat.dll")] public static extern int MFStartup(uint version, uint dwFlags);
    [DllImport("mfplat.dll")] public static extern int MFShutdown();
    [DllImport("mfplat.dll")] public static extern int MFTEnumEx(Guid category, uint flags, MftRegisterTypeInfo* pInput, MftRegisterTypeInfo* pOutput, nint** pppActivate, uint* pcActivate);
    [DllImport("mfplat.dll")] public static extern int MFCreateMediaType(nint* ppMFType);
    [DllImport("mfplat.dll")] public static extern int MFCreateSample(nint* ppIMFSample);
    [DllImport("mfplat.dll")] public static extern int MFCreateMemoryBuffer(uint cbMaxLength, nint* ppBuffer);
    [DllImport("mfplat.dll")] public static extern int MFCreate2DMediaBuffer(uint dwWidth, uint dwHeight, uint dwFourCC, int fBottomUp, nint* ppBuffer);
    [DllImport("mfplat.dll")] public static extern int MFCreateAttributes(nint* ppMFAttributes, uint cInitialSize);
    [DllImport("mfplat.dll")] public static extern int MFCreateEventQueue(nint* ppMediaEventQueue);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] public static extern int MFCreateSinkWriterFromURL(string pwszOutputURL, nint pByteStream, nint pAttributes, nint* ppSinkWriter);
    [DllImport("mfreadwrite.dll")] public static extern int MFCreateSinkWriterFromMediaSink(nint pMediaSink, nint pAttributes, nint* ppSinkWriter);
    [DllImport("mfplat.dll")] public static extern int MFCreateDXGIDeviceManager(uint* resetToken, nint* ppDeviceManager);
    [DllImport("mfplat.dll")] public static extern int MFCreateDXGISurfaceBuffer(Guid* riid, nint punkSurface, uint uSubresourceIndex, int fBottomUp, nint* ppBuffer);
    [DllImport("ole32.dll")] public static extern void CoTaskMemFree(nint pv);

    public static ulong Pack2U32(uint hi, uint lo) => ((ulong)hi << 32) | lo;

    public static uint GetU32(nint attrs, Guid key, uint fallback = 0)
    {
        uint v = 0;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)(*(void***)attrs)[7])(attrs, &key, &v) >= 0 ? v : fallback;
    }

    public static void SetU32(nint attrs, Guid key, uint val)
        => D3D.D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)(*(void***)attrs)[21])(attrs, &key, val), "SetUINT32");

    public static void SetU64(nint attrs, Guid key, ulong val)
        => D3D.D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)(*(void***)attrs)[22])(attrs, &key, val), "SetUINT64");

    public static void SetGuid(nint attrs, Guid key, Guid val)
        => D3D.D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)(*(void***)attrs)[24])(attrs, &key, &val), "SetGUID");

    public static string GetString(nint attrs, Guid key)
    {
        nint p = 0; uint len = 0;
        if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, uint*, int>)(*(void***)attrs)[13])(attrs, &key, &p, &len) < 0 || p == 0)
            return "";
        try { return Marshal.PtrToStringUni(p, (int)len) ?? ""; }
        finally { CoTaskMemFree(p); }
    }

    public static void SetCodecBool(nint codecApi, Guid key, bool value)
    {
        if (codecApi == 0) return;
        VariantUi4OrBool v = new() { vt = 11 /* VT_BOOL */, val = value ? 0xFFFFu : 0u };
        _ = ((delegate* unmanaged[Stdcall]<nint, Guid*, VariantUi4OrBool*, int>)(*(void***)codecApi)[9])(codecApi, &key, &v);
    }

    public static void SetCodecU32(nint codecApi, Guid key, uint value)
    {
        if (codecApi == 0) return;
        VariantUi4OrBool v = new() { vt = 19 /* VT_UI4 */, val = value };
        _ = ((delegate* unmanaged[Stdcall]<nint, Guid*, VariantUi4OrBool*, int>)(*(void***)codecApi)[9])(codecApi, &key, &v);
    }
}
