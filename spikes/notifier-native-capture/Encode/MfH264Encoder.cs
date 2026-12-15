using System.Runtime.InteropServices;
using CaptureSpike.D3D;

namespace CaptureSpike.Encode;

internal sealed record EncodedFrame(byte[] AnnexB, bool IsKeyFrame, long Timestamp100Ns, double EncodeMs);

/// Hardware H.264 encoder via Media Foundation async MFT (Intel QuickSync / NVENC / AMF)
/// accepting zero-copy D3D11 NV12 textures and outputting Annex-B H.264 access units.
internal sealed unsafe class MfH264Encoder : IDisposable
{
    private nint _mft;
    private nint _evGen;
    private nint _codecApi;
    private nint _dxgiMgr;
    private nint _outSample;
    private bool _isAsync;
    private bool _d3dAware;
    private uint _outFlags;
    private int _needInputCount;
    private int _haveOutputCount;
    private int _frameNum;
    private readonly uint _width, _height, _fps, _bitrate;

    public string EncoderName { get; private set; } = "";
    public bool IsD3d11ZeroCopy => _d3dAware;

    public static List<string> EnumerateHardwareH264Encoders()
    {
        D3D11Native.Check(MfNative.MFStartup(MfNative.MfVersion, 0), "MFStartup");
        MfNative.MftRegisterTypeInfo outInfo = new() { guidMajorType = MfNative.MfMediaTypeVideo, guidSubtype = MfNative.MfVideoFormatH264 };
        nint* activates = null;
        uint count = 0;
        D3D11Native.Check(MfNative.MFTEnumEx(MfNative.MftCategoryVideoEncoder, 0x1 | 0x2 | MfNative.MftEnumFlagHardware | MfNative.MftEnumFlagSortAndFilter, null, &outInfo, &activates, &count), "MFTEnumEx");
        var list = new List<string>();
        try
        {
            for (uint i = 0; i < count; i++)
            {
                list.Add(MfNative.GetString(activates[i], MfNative.MftFriendlyName));
                D3D11Native.Release(ref activates[i]);
            }
        }
        finally { if (activates != null) MfNative.CoTaskMemFree((nint)activates); }
        return list;
    }

    public static void DiagnoseEncoders(nint d3d11Device, nint d3d11Ctx)
    {
        D3D11Native.Check(MfNative.MFStartup(MfNative.MfVersion, 0), "MFStartup");
        MfNative.MftRegisterTypeInfo outInfo = new() { guidMajorType = MfNative.MfMediaTypeVideo, guidSubtype = MfNative.MfVideoFormatH264 };
        nint* activates = null; uint count = 0;
        // Include Sync + Async + Hardware to compare MFTs
        D3D11Native.Check(MfNative.MFTEnumEx(MfNative.MftCategoryVideoEncoder, 0x1 | 0x2 | MfNative.MftEnumFlagHardware | MfNative.MftEnumFlagSortAndFilter, null, &outInfo, &activates, &count), "MFTEnumEx");
        Console.WriteLine($"MF Diag: {count} encoder(s)");
        for (uint i = 0; i < count; i++)
        {
            var name = MfNative.GetString(activates[i], MfNative.MftFriendlyName);
            var clsid = default(Guid);
            var clsidKey = new Guid("c7936221-8d2e-4557-b3b3-6e9e2e991a0e"); // MFT_TRANSFORM_CLSID_Attribute
            _ = ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)(*(void***)activates[i])[10])(activates[i], &clsidKey, &clsid);
            Console.WriteLine($"  [{i}] '{name}' clsid={clsid}");
            D3D11Native.Release(ref activates[i]);
        }
        if (activates != null) MfNative.CoTaskMemFree((nint)activates);

        // Quick IMFSinkWriter HW test + desktop state check
        TestSinkWriter(d3d11Device, d3d11Ctx);

        for (int i = 0; i < Math.Min(2, (int)count); i++)
        {
            foreach (bool d3d in new[] { true, false })
            foreach (bool forceSample in new[] { true, false })
            {
                try
                {
                    using var enc = new MfH264Encoder(d3d11Device, d3d11Ctx, i, allowD3dZeroCopy: d3d, useCodecApi: true, forceOutSample: forceSample, rawAvailType: false, 1920, 1080, 60, 8_000_000);
                    using var conv = new GpuColorConverter(d3d11Device, d3d11Ctx);
                    var bgra = D3D11Native.CreateTexture2D(d3d11Device, 1920, 1080, D3D11Native.DxgiFormatB8G8R8A8Unorm, D3D11Native.D3d11UsageDefault, D3D11Native.D3d11BindRenderTarget | D3D11Native.D3d11BindShaderResource);
                    try
                    {
                        var nv12 = conv.ConvertBgraToNv12(bgra, 1920, 1080, 1920, 1080);
                        D3D11Native.Flush(d3d11Ctx);
                        byte[]? cpuBuf = enc.IsD3d11ZeroCopy ? null : new byte[1920 * 1080 * 3 / 2];
                        if (cpuBuf is not null) conv.ReadbackToByteArray(nv12, 1920, 1080, D3D11Native.DxgiFormatNv12, cpuBuf);
                        for (int f = 0; f < 5; f++)
                        {
                            var ef = enc.EncodeNv12Texture(nv12, f * 166_667L, 166_667L, cpuBuf);
                            if (ef is not null) Console.WriteLine($"    [idx={i} d3d={d3d} forceSample={forceSample}] frame={f} -> {ef.AnnexB.Length}B key={ef.IsKeyFrame} {ef.EncodeMs:F2}ms");
                        }
                    }
                    finally { D3D11Native.Release(ref bgra); }
                }
                catch (Exception ex) { Console.WriteLine($"    [idx={i} d3d={d3d} forceSample={forceSample}] ERR: {ex.GetType().Name}: {ex.Message}"); }
            }
        }
    }

    private static void TestSinkWriter(nint d3d11Device, nint d3d11Ctx)
    {
        try
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"mf_hw_test_{Guid.NewGuid():N}.mp4");
            uint token = 0; nint mgr = 0, attrs = 0, sw = 0, outMt = 0, inMt = 0;
            try
            {
                D3D11Native.Check(MfNative.MFCreateDXGIDeviceManager(&token, &mgr), "DXGIMgr");
                D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)(*(void***)mgr)[7])(mgr, d3d11Device, token), "ResetDev");
                D3D11Native.Check(MfNative.MFCreateAttributes(&attrs, 4), "MFCreateAttributes");
                MfNative.SetU32(attrs, new Guid("a634a91c-822b-41b9-a494-4de4643612b0"), 1); // MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS
                MfNative.SetU32(attrs, new Guid("f34b9093-05e0-4b16-993d-3e2a2cde6ad3"), 1); // MF_LOW_LATENCY
                // MF_SINK_WRITER_D3D_MANAGER = {ec822da2-e1e9-4b29-a0d8-563c719f5269}
                var d3dMgrKey = new Guid("ec822da2-e1e9-4b29-a0d8-563c719f5269");
                _ = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint, int>)(*(void***)attrs)[27])(attrs, &d3dMgrKey, mgr); // SetUnknown
                D3D11Native.Check(MfNative.MFCreateSinkWriterFromURL(tmp, 0, attrs, &sw), "CreateSinkWriter");

                D3D11Native.Check(MfNative.MFCreateMediaType(&outMt), "OutMT");
                MfNative.SetGuid(outMt, MfNative.MfMtMajorType, MfNative.MfMediaTypeVideo);
                MfNative.SetGuid(outMt, MfNative.MfMtSubtype, MfNative.MfVideoFormatH264);
                MfNative.SetU32(outMt, MfNative.MfMtAvgBitrate, 8_000_000);
                MfNative.SetU64(outMt, MfNative.MfMtFrameSize, MfNative.Pack2U32(1920, 1080));
                MfNative.SetU64(outMt, MfNative.MfMtFrameRate, MfNative.Pack2U32(60, 1));
                MfNative.SetU32(outMt, MfNative.MfMtInterlaceMode, 2);
                MfNative.SetU64(outMt, MfNative.MfMtPixelAspectRatio, MfNative.Pack2U32(1, 1));
                uint streamIdx = 0;
                // IMFSinkWriter::AddStream is slot 3, SetInputMediaType is slot 4, BeginWriting is slot 5, WriteSample is slot 6, Finalize is slot 11
                D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)(*(void***)sw)[3])(sw, outMt, &streamIdx), "AddStream");

                D3D11Native.Check(MfNative.MFCreateMediaType(&inMt), "InMT");
                MfNative.SetGuid(inMt, MfNative.MfMtMajorType, MfNative.MfMediaTypeVideo);
                MfNative.SetGuid(inMt, MfNative.MfMtSubtype, MfNative.MfVideoFormatNv12);
                MfNative.SetU64(inMt, MfNative.MfMtFrameSize, MfNative.Pack2U32(1920, 1080));
                MfNative.SetU64(inMt, MfNative.MfMtFrameRate, MfNative.Pack2U32(60, 1));
                MfNative.SetU32(inMt, MfNative.MfMtInterlaceMode, 2);
                MfNative.SetU64(inMt, MfNative.MfMtPixelAspectRatio, MfNative.Pack2U32(1, 1));
                D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)(*(void***)sw)[4])(sw, streamIdx, inMt, 0), "SetInputMediaType");
                D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)sw)[5])(sw), "BeginWriting");
                nint swMft = 0; var gNull = Guid.Empty; var gMft = MfNative.IidIMFTransform;
                if (((delegate* unmanaged[Stdcall]<nint, uint, Guid*, Guid*, nint*, int>)(*(void***)sw)[12])(sw, streamIdx, &gNull, &gMft, &swMft) >= 0 && swMft != 0)
                {
                    nint swAttrs = 0;
                    if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(void***)swMft)[8])(swMft, &swAttrs) >= 0 && swAttrs != 0)
                    {
                        Console.WriteLine($"  [SinkWriter MFT] name='{MfNative.GetString(swAttrs, MfNative.MftFriendlyName)}' async={MfNative.GetU32(swAttrs, MfNative.MfTransformAsync)} d3d={MfNative.GetU32(swAttrs, MfNative.MfSaD3d11Aware)}");
                        D3D11Native.Release(ref swAttrs);
                    }
                    nint swOutMt = 0;
                    if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(void***)swMft)[18])(swMft, 0, &swOutMt) >= 0 && swOutMt != 0)
                    {
                        Console.WriteLine($"  [SinkWriter MFT Out] profile={MfNative.GetU32(swOutMt, MfNative.MfMtMpeg2Profile)} bitrate={MfNative.GetU32(swOutMt, MfNative.MfMtAvgBitrate)} interlace={MfNative.GetU32(swOutMt, MfNative.MfMtInterlaceMode)}");
                        D3D11Native.Release(ref swOutMt);
                    }
                    MfNative.MftOutputStreamInfo swOsi = default;
                    _ = ((delegate* unmanaged[Stdcall]<nint, uint, MfNative.MftOutputStreamInfo*, int>)(*(void***)swMft)[7])(swMft, 0, &swOsi);
                    Console.WriteLine($"  [SinkWriter MFT OSI] flags=0x{swOsi.dwFlags:X} cbSize={swOsi.cbSize}");
                    D3D11Native.Release(ref swMft);
                }

                using var conv = new GpuColorConverter(d3d11Device, d3d11Ctx);
                var bgra = D3D11Native.CreateTexture2D(d3d11Device, 1920, 1080, D3D11Native.DxgiFormatB8G8R8A8Unorm, D3D11Native.D3d11UsageDefault, D3D11Native.D3d11BindRenderTarget | D3D11Native.D3d11BindShaderResource);
                try
                {
                    var nv12 = conv.ConvertBgraToNv12(bgra, 1920, 1080, 1920, 1080);
                    for (int f = 0; f < 5; f++)
                    {
                        nint sample = 0, buf = 0;
                        D3D11Native.Check(MfNative.MFCreateSample(&sample), "Sample");
                        var iid = MfNative.IidID3D11Texture2D;
                        D3D11Native.Check(MfNative.MFCreateDXGISurfaceBuffer(&iid, nv12, 0, 0, &buf), "DXGIBuf");
                        uint ml = 0;
                        _ = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(void***)buf)[7])(buf, &ml);
                        _ = ((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(void***)buf)[6])(buf, ml);
                        _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)sample)[42])(sample, buf);
                        _ = ((delegate* unmanaged[Stdcall]<nint, long, int>)(*(void***)sample)[36])(sample, f * 166_667L);
                        _ = ((delegate* unmanaged[Stdcall]<nint, long, int>)(*(void***)sample)[38])(sample, 166_667L);
                        D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)(*(void***)sw)[6])(sw, streamIdx, sample), $"WriteSample {f}");
                        D3D11Native.Release(ref buf);
                        D3D11Native.Release(ref sample);
                    }
                    D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)sw)[11])(sw), "Finalize");
                    Console.WriteLine($"  [SinkWriter HW] SUCCESS! MP4 size={new FileInfo(tmp).Length} bytes");
                }
                finally { D3D11Native.Release(ref bgra); }
            }
            finally
            {
                D3D11Native.Release(ref inMt); D3D11Native.Release(ref outMt);
                D3D11Native.Release(ref sw); D3D11Native.Release(ref attrs); D3D11Native.Release(ref mgr);
                try { File.Delete(tmp); } catch { }
            }
        }
        catch (Exception ex) { Console.WriteLine($"  [SinkWriter HW] ERR: {ex.GetType().Name}: {ex.Message}"); }
    }

    private readonly bool _forceOutSample;
    private readonly bool _rawAvailType;

    public MfH264Encoder(nint d3d11Device, uint width, uint height, uint fps, uint bitrateBps)
        : this(d3d11Device, 0, 0, true, true, false, false, width, height, fps, bitrateBps) { }

    public MfH264Encoder(nint d3d11Device, nint d3d11Ctx, int encoderIndex, bool allowD3dZeroCopy, bool useCodecApi, bool forceOutSample, bool rawAvailType, uint width, uint height, uint fps, uint bitrateBps)
    {
        _forceOutSample = forceOutSample;
        _rawAvailType = rawAvailType;
        _width = width; _height = height; _fps = fps; _bitrate = bitrateBps;
        D3D11Native.Check(MfNative.MFStartup(MfNative.MfVersion, 0), "MFStartup");
        InitEncoder(d3d11Device, encoderIndex, allowD3dZeroCopy, useCodecApi);
    }

    private void InitEncoder(nint d3d11Device, int encoderIndex, bool allowD3dZeroCopy, bool useCodecApi)
    {
        MfNative.MftRegisterTypeInfo outInfo = new() { guidMajorType = MfNative.MfMediaTypeVideo, guidSubtype = MfNative.MfVideoFormatH264 };
        nint* activates = null; uint count = 0;
        D3D11Native.Check(MfNative.MFTEnumEx(MfNative.MftCategoryVideoEncoder, 0x1 | 0x2 | MfNative.MftEnumFlagHardware | MfNative.MftEnumFlagSortAndFilter, null, &outInfo, &activates, &count), "MFTEnumEx");
        if (count <= (uint)encoderIndex || activates == null) throw new NotSupportedException("No hardware H.264 Media Foundation encoder found.");

        try
        {
            EncoderName = MfNative.GetString(activates[encoderIndex], MfNative.MftFriendlyName);
            var mftIid = MfNative.IidIMFTransform;
            nint mftPtr = 0;
            // IMFActivate::ActivateObject is slot 33
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)activates[encoderIndex])[33])(activates[encoderIndex], &mftIid, &mftPtr), "ActivateObject");
            _mft = mftPtr;
            for (uint i = 0; i < count; i++) D3D11Native.Release(ref activates[i]);
        }
        finally { MfNative.CoTaskMemFree((nint)activates); }

        nint attrs = 0;
        // IMFTransform::GetAttributes is slot 8
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(void***)_mft)[8])(_mft, &attrs) >= 0 && attrs != 0)
        {
            try
            {
                _isAsync = MfNative.GetU32(attrs, MfNative.MfTransformAsync) != 0;
                if (_isAsync) MfNative.SetU32(attrs, MfNative.MfTransformAsyncUnlock, 1);
                _d3dAware = allowD3dZeroCopy && MfNative.GetU32(attrs, MfNative.MfSaD3d11Aware) != 0;
            }
            finally { D3D11Native.Release(ref attrs); }
        }

        if (_d3dAware)
        {
            uint token = 0; nint mgrPtr = 0;
            D3D11Native.Check(MfNative.MFCreateDXGIDeviceManager(&token, &mgrPtr), "MFCreateDXGIDeviceManager");
            _dxgiMgr = mgrPtr;
            // IMFDXGIDeviceManager::ResetDevice is slot 7
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)(*(void***)_dxgiMgr)[7])(_dxgiMgr, d3d11Device, token), "ResetDevice");
            // IMFTransform::ProcessMessage is slot 23
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)(*(void***)_mft)[23])(_mft, MfNative.MftMessageSetD3dManager, _dxgiMgr), "SetD3DManager");
        }

        SetOutputType();
        SetInputType();

        var codecIid = MfNative.IidICodecAPI;
        nint codecPtr = 0;
        if (useCodecApi && ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)_mft)[0])(_mft, &codecIid, &codecPtr) >= 0 && codecPtr != 0)
        {
            _codecApi = codecPtr;
            MfNative.SetCodecBool(_codecApi, MfNative.CodecApiLowLatencyMode, true);
            MfNative.SetCodecU32(_codecApi, MfNative.CodecApiRateControlMode, 0); // CBR
            MfNative.SetCodecU32(_codecApi, MfNative.CodecApiMeanBitrate, _bitrate);
            MfNative.SetCodecU32(_codecApi, MfNative.CodecApiGopSize, _fps * 2);
            MfNative.SetCodecU32(_codecApi, MfNative.CodecApiDefaultBCount, 0);
        }

        if (_isAsync) _evGen = D3D11Native.QueryInterface(_mft, MfNative.IidIMFMediaEventGenerator);

        uint inSid = 0, outSid = 0;
        _ = ((delegate* unmanaged[Stdcall]<nint, uint, uint*, uint, uint*, int>)(*(void***)_mft)[5])(_mft, 1, &inSid, 1, &outSid);
        MfNative.MftOutputStreamInfo osi = default;
        _ = ((delegate* unmanaged[Stdcall]<nint, uint, MfNative.MftOutputStreamInfo*, int>)(*(void***)_mft)[7])(_mft, 0, &osi);
        ulong isiFlags = 0, isiSize = 0;
        // MFT_INPUT_STREAM_INFO: hnsMaxLatency(8), dwFlags(4), cbSize(4), cbMaxLookahead(4), cbAlignment(4) = 24 bytes
        fixed (byte* pIsi = new byte[24])
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, uint, byte*, int>)(*(void***)_mft)[6])(_mft, 0, pIsi);
            isiFlags = *(uint*)(pIsi + 8);
            isiSize = *(uint*)(pIsi + 12);
        }
        Console.WriteLine($"  [MF init] idx={encoderIndex} isAsync={_isAsync} d3dAware={_d3dAware} inSid={inSid} outSid={outSid} isi.flags=0x{isiFlags:X} isi.cbSize={isiSize} osi.flags=0x{osi.dwFlags:X} osi.cbSize={osi.cbSize}");
        nint inAttrs = 0;
        if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(void***)_mft)[9])(_mft, 0, &inAttrs) >= 0 && inAttrs != 0)
        {
            uint bf = MfNative.GetU32(inAttrs, new Guid("b6bc765f-4c3b-40a4-bd51-2535b668046d")); // MF_SA_D3D11_BINDFLAGS
            uint sh = MfNative.GetU32(inAttrs, MfNative.MfSaD3d11Aware);
            uint minBuf = MfNative.GetU32(inAttrs, new Guid("eb2149d5-a006-4c33-9f25-3911675e7808"));
            Console.WriteLine($"  [MF inAttrs] bindFlags=0x{bf:X} d3dAware={sh} minBuf={minBuf}");
            D3D11Native.Release(ref inAttrs);
        }

        D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)(*(void***)_mft)[23])(_mft, MfNative.MftMessageNotifyBeginStreaming, 0), "BeginStreaming");
        D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)(*(void***)_mft)[23])(_mft, MfNative.MftMessageNotifyStartOfStream, 0), "StartOfStream");
        RefreshOutputStreamInfo();
    }

    public void RequestKeyFrame() => MfNative.SetCodecU32(_codecApi, MfNative.CodecApiForceKeyFrame, 1);

    public EncodedFrame? EncodeNv12Texture(nint nv12Texture, long timestamp100Ns, long duration100Ns, byte[]? cpuFallbackNv12 = null)
    {
        _frameNum++;
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_isAsync)
        {
            while (_needInputCount == 0) PumpNextEvent();
            _needInputCount--;
        }

        nint sample = 0, buf = 0;
        try
        {
            D3D11Native.Check(MfNative.MFCreateSample(&sample), "MFCreateSample");
            if (cpuFallbackNv12 is null)
            {
                var iidTex = MfNative.IidID3D11Texture2D;
                D3D11Native.Check(MfNative.MFCreateDXGISurfaceBuffer(&iidTex, nv12Texture, 0, 0, &buf), "MFCreateDXGISurfaceBuffer");
                uint maxLen = 0;
                D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(void***)buf)[7])(buf, &maxLen), "GetMaxLength");
                D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(void***)buf)[6])(buf, maxLen), "SetCurrentLength");
            }
            else
            {
                D3D11Native.Check(MfNative.MFCreate2DMediaBuffer(_width, _height, 0x3231564E /* NV12 */, 0, &buf), "MFCreate2DMediaBuffer");
                byte* p = null; uint ml = 0, cl = 0;
                D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)(*(void***)buf)[3])(buf, &p, &ml, &cl), "Lock");
                Marshal.Copy(cpuFallbackNv12, 0, (nint)p, Math.Min(cpuFallbackNv12.Length, (int)ml));
                _ = ((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)buf)[4])(buf);
                D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(void***)buf)[6])(buf, ml), "SetCurrentLength");
            }
            // IMFSample::AddBuffer slot 42, SetSampleTime slot 36, SetSampleDuration slot 38
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)sample)[42])(sample, buf), "AddBuffer");
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, long, int>)(*(void***)sample)[36])(sample, timestamp100Ns), "SetSampleTime");
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, long, int>)(*(void***)sample)[38])(sample, duration100Ns), "SetSampleDuration");
            // IMFTransform::ProcessInput is slot 24
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)(*(void***)_mft)[24])(_mft, 0, sample, 0), "ProcessInput");
        }
        finally
        {
            D3D11Native.Release(ref buf);
            D3D11Native.Release(ref sample);
        }

        if (_isAsync)
        {
            // Drain any pending events without blocking infinitely; return null if MFT only wants more input.
            while (_haveOutputCount == 0)
            {
                if (!PumpNextEvent(noWait: false)) break;
                if (_needInputCount > 0 && _haveOutputCount == 0)
                {
                    // Drain any immediate HaveOutput before returning null
                    while (PumpNextEvent(noWait: true)) { }
                    if (_haveOutputCount == 0) return null;
                }
            }
            if (_haveOutputCount == 0) return null;
            _haveOutputCount--;
        }
        return DrainOutput(t0);
    }

    private EncodedFrame? DrainOutput(long t0)
    {
        while (true)
        {
            bool mftProvides = !_forceOutSample && (_outFlags & 0x100 /* MFT_OUTPUT_STREAM_PROVIDES_SAMPLES */) != 0;
            if (!mftProvides && _outSample != 0)
            {
                nint ob = 0;
                if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(void***)_outSample)[40])(_outSample, 0, &ob) >= 0 && ob != 0)
                {
                    _ = ((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(void***)ob)[6])(ob, 0);
                    D3D11Native.Release(ref ob);
                }
            }
            MfNative.MftOutputDataBuffer outBuf = new() { dwStreamID = 0, pSample = mftProvides ? 0 : _outSample };
            uint status = 0;
            // IMFTransform::ProcessOutput is slot 25
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, MfNative.MftOutputDataBuffer*, uint*, int>)(*(void***)_mft)[25])(_mft, 0, 1, &outBuf, &status);
            if (outBuf.pEvents != 0) D3D11Native.Release(ref outBuf.pEvents);

            if (hr == MfNative.MfETransformStreamChange) { SetOutputType(); RefreshOutputStreamInfo(); continue; }
            if (hr == MfNative.MfETransformNeedMoreInput) return null;
            if (hr < 0) throw new InvalidOperationException($"ProcessOutput failed frame={_frameNum} hr=0x{hr:X8} outFlags=0x{_outFlags:X} isAsync={_isAsync} d3dAware={_d3dAware} needIn={_needInputCount} haveOut={_haveOutputCount}");
            if (_frameNum <= 3) Console.WriteLine($"  [MF ProcessOutput ok] f={_frameNum} hr=0x{hr:X8} status=0x{status:X} outBuf.status=0x{outBuf.dwStatus:X} outBuf.pSample=0x{outBuf.pSample:X}");

            try
            {
                var sample = outBuf.pSample;
                if (sample == 0) return null;
                long ts = 0;
                _ = ((delegate* unmanaged[Stdcall]<nint, long*, int>)(*(void***)sample)[35])(sample, &ts);
                bool isKey = MfNative.GetU32(sample, MfNative.MfSampleExtensionCleanPoint) != 0;
                nint memBuf = 0;
                // IMFSample::ConvertToContiguousBuffer is slot 41
                D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(void***)sample)[41])(sample, &memBuf), "ConvertToContiguousBuffer");
                try
                {
                    byte* pData = null; uint maxLen = 0, curLen = 0;
                    D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)(*(void***)memBuf)[3])(memBuf, &pData, &maxLen, &curLen), "Buffer.Lock");
                    try
                    {
                        var bytes = new byte[curLen];
                        Marshal.Copy((nint)pData, bytes, 0, (int)curLen);
                        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        return new EncodedFrame(bytes, isKey, ts, ms);
                    }
                    finally { _ = ((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)memBuf)[4])(memBuf); }
                }
                finally { D3D11Native.Release(ref memBuf); }
            }
            finally { if (mftProvides && outBuf.pSample != 0) D3D11Native.Release(ref outBuf.pSample); }
        }
    }

    private bool PumpNextEvent(bool noWait = false)
    {
        nint ev = 0;
        // IMFMediaEventGenerator::GetEvent is slot 3; dwFlags=1 is MF_EVENT_FLAG_NO_WAIT
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(void***)_evGen)[3])(_evGen, noWait ? 1u : 0u, &ev);
        if (noWait && hr == unchecked((int)0xC00D3E80) /* MF_E_NO_EVENTS_AVAILABLE */) return false;
        D3D11Native.Check(hr, "GetEvent");
        try
        {
            uint type = 0;
            int evHr = 0;
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(void***)ev)[33])(ev, &type), "Event.GetType");
            _ = ((delegate* unmanaged[Stdcall]<nint, int*, int>)(*(void***)ev)[35])(ev, &evHr);
            if (_frameNum <= 4) Console.WriteLine($"  [MF event f={_frameNum}] type={type} status=0x{evHr:X8}");
            if (evHr < 0) throw new InvalidOperationException($"MF Event type={type} failed status=0x{evHr:X8}");
            if (type == MfNative.MfEventNeedInput) _needInputCount++;
            else if (type == MfNative.MfEventHaveOutput) _haveOutputCount++;
            return true;
        }
        finally { D3D11Native.Release(ref ev); }
    }

    private void SetOutputType()
    {
        nint mt = 0;
        // Try GetOutputAvailableType(0, 0, &mt) first so MFT-specific attributes are preserved
        if (((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)(*(void***)_mft)[14])(_mft, 0, 0, &mt) < 0 || mt == 0)
            D3D11Native.Check(MfNative.MFCreateMediaType(&mt), "MFCreateMediaType(out)");
        try
        {
            MfNative.SetGuid(mt, MfNative.MfMtMajorType, MfNative.MfMediaTypeVideo);
            MfNative.SetGuid(mt, MfNative.MfMtSubtype, MfNative.MfVideoFormatH264);
            MfNative.SetU32(mt, MfNative.MfMtAvgBitrate, _bitrate);
            MfNative.SetU64(mt, MfNative.MfMtFrameSize, MfNative.Pack2U32(_width, _height));
            MfNative.SetU64(mt, MfNative.MfMtFrameRate, MfNative.Pack2U32(_fps, 1));
            MfNative.SetU32(mt, MfNative.MfMtInterlaceMode, 2); // Progressive
            MfNative.SetU64(mt, MfNative.MfMtPixelAspectRatio, MfNative.Pack2U32(1, 1));
            if (!_rawAvailType) MfNative.SetU32(mt, MfNative.MfMtMpeg2Profile, 66); // Base
            // IMFTransform::SetOutputType is slot 16
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)(*(void***)_mft)[16])(_mft, 0, mt, 0), "SetOutputType");
        }
        finally { D3D11Native.Release(ref mt); }
    }

    private void SetInputType()
    {
        nint mt = 0;
        for (uint idx = 0; ; idx++)
        {
            nint cand = 0;
            if (((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)(*(void***)_mft)[13])(_mft, 0, idx, &cand) < 0 || cand == 0) break;
            Guid sub = default;
            var subKey = MfNative.MfMtSubtype;
            if (((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)(*(void***)cand)[10])(cand, &subKey, &sub) >= 0 && sub == MfNative.MfVideoFormatNv12)
            {
                mt = cand;
                break;
            }
            D3D11Native.Release(ref cand);
        }
        if (mt == 0) D3D11Native.Check(MfNative.MFCreateMediaType(&mt), "MFCreateMediaType(in)");
        try
        {
            MfNative.SetGuid(mt, MfNative.MfMtMajorType, MfNative.MfMediaTypeVideo);
            MfNative.SetGuid(mt, MfNative.MfMtSubtype, MfNative.MfVideoFormatNv12);
            MfNative.SetU64(mt, MfNative.MfMtFrameSize, MfNative.Pack2U32(_width, _height));
            MfNative.SetU64(mt, MfNative.MfMtFrameRate, MfNative.Pack2U32(_fps, 1));
            MfNative.SetU32(mt, MfNative.MfMtInterlaceMode, 2);
            MfNative.SetU64(mt, MfNative.MfMtPixelAspectRatio, MfNative.Pack2U32(1, 1));
            // IMFTransform::SetInputType is slot 15
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)(*(void***)_mft)[15])(_mft, 0, mt, 0), "SetInputType");
        }
        finally { D3D11Native.Release(ref mt); }
    }

    private void RefreshOutputStreamInfo()
    {
        MfNative.MftOutputStreamInfo info = default;
        // IMFTransform::GetOutputStreamInfo is slot 7
        D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, MfNative.MftOutputStreamInfo*, int>)(*(void***)_mft)[7])(_mft, 0, &info), "GetOutputStreamInfo");
        _outFlags = info.dwFlags;
        if (((_outFlags & 0x100) == 0 || _forceOutSample) && _outSample == 0)
        {
            nint samplePtr = 0;
            D3D11Native.Check(MfNative.MFCreateSample(&samplePtr), "MFCreateSample(out)");
            _outSample = samplePtr;
            nint buf = 0;
            D3D11Native.Check(MfNative.MFCreateMemoryBuffer(Math.Max(info.cbSize, 1024u * 1024u), &buf), "MFCreateMemoryBuffer");
            _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)_outSample)[42])(_outSample, buf);
            D3D11Native.Release(ref buf);
        }
    }

    public void Dispose()
    {
        if (_mft != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)(*(void***)_mft)[23])(_mft, MfNative.MftMessageCommandFlush, 0);
        D3D11Native.Release(ref _outSample);
        D3D11Native.Release(ref _codecApi);
        D3D11Native.Release(ref _evGen);
        D3D11Native.Release(ref _mft);
        D3D11Native.Release(ref _dxgiMgr);
        _ = MfNative.MFShutdown();
    }
}
