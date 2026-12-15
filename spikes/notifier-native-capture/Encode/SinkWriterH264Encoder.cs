using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using CaptureSpike.D3D;

namespace CaptureSpike.Encode;

[GeneratedComInterface, Guid("6ef2a660-47c0-4666-b13d-cbb717f2fa2c")]
internal unsafe partial interface IMfMediaSink
{
    [PreserveSig] int GetCharacteristics(uint* pdwCharacteristics);
    [PreserveSig] int AddStreamSink(uint dwStreamSinkIdentifier, nint pMediaType, nint* ppStreamSink);
    [PreserveSig] int RemoveStreamSink(uint dwStreamSinkIdentifier);
    [PreserveSig] int GetStreamSinkCount(uint* pcStreamSinkCount);
    [PreserveSig] int GetStreamSinkByIndex(uint dwIndex, nint* ppStreamSink);
    [PreserveSig] int GetStreamSinkById(uint dwStreamSinkIdentifier, nint* ppStreamSink);
    [PreserveSig] int SetPresentationClock(nint pPresentationClock);
    [PreserveSig] int GetPresentationClock(nint* ppPresentationClock);
    [PreserveSig] int Shutdown();
}

[GeneratedComInterface, Guid("F6696E82-74F7-4f3d-A178-8A5E09C3659F")]
internal partial interface IMfClockStateSink
{
    [PreserveSig] int OnClockStart(long hnsSystemTime, long llClockStartOffset);
    [PreserveSig] int OnClockStop(long hnsSystemTime);
    [PreserveSig] int OnClockPause(long hnsSystemTime);
    [PreserveSig] int OnClockRestart(long hnsSystemTime);
    [PreserveSig] int OnClockSetRate(long hnsSystemTime, float flRate);
}

[GeneratedComInterface, Guid("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D")]
internal unsafe partial interface IMfMediaEventGenerator
{
    [PreserveSig] int GetEvent(uint dwFlags, nint* ppEvent);
    [PreserveSig] int BeginGetEvent(nint pCallback, nint punkState);
    [PreserveSig] int EndGetEvent(nint pResult, nint* ppEvent);
    [PreserveSig] int QueueEvent(uint met, Guid* guidExtendedType, int hrStatus, nint pvValue);
}

[GeneratedComInterface, Guid("0A97B3CF-8E7C-4a3d-8F8C-0C843DC247FB")]
internal unsafe partial interface IMfStreamSink : IMfMediaEventGenerator
{
    [PreserveSig] int GetMediaSink(nint* ppMediaSink);
    [PreserveSig] int GetIdentifier(uint* pdwIdentifier);
    [PreserveSig] int GetMediaTypeHandler(nint* ppMediaTypeHandler);
    [PreserveSig] int ProcessSample(nint pSample);
    [PreserveSig] int PlaceMarker(int eMarkerType, nint pvarMarkerValue, nint pvarContextValue);
    [PreserveSig] int Flush();
}

[GeneratedComInterface, Guid("e93dcf6c-4b07-4e1e-8123-aa16ed6eadf5")]
internal unsafe partial interface IMfMediaTypeHandler
{
    [PreserveSig] int IsMediaTypeSupported(nint pMediaType, nint* ppMediaType);
    [PreserveSig] int GetMediaTypeCount(uint* pdwTypeCount);
    [PreserveSig] int GetMediaTypeByIndex(uint dwIndex, nint* ppType);
    [PreserveSig] int SetCurrentMediaType(nint pMediaType);
    [PreserveSig] int GetCurrentMediaType(nint* ppMediaType);
    [PreserveSig] int GetMajorType(Guid* pguidMajorType);
}

[GeneratedComClass]
internal sealed unsafe partial class MemStreamSink : IMfMediaEventGenerator, IMfStreamSink, IMfMediaTypeHandler, IDisposable
{
    private const int MfEInvalidMediaType = unchecked((int)0xC00D36B4);
    private readonly StrategyBasedComWrappers _wrappers;
    private readonly nint _parentSinkPtr;
    private readonly nint _selfUnknown;
    private readonly nint _eventQueue;
    private nint _currentType;
    public uint StreamId { get; set; }
    public ConcurrentQueue<EncodedFrame> OutputFrames { get; } = new();
    public long LastSubmitTimestamp { get; set; }

    public MemStreamSink(StrategyBasedComWrappers wrappers, nint parentSinkPtr, nint initialType)
    {
        _wrappers = wrappers;
        _parentSinkPtr = parentSinkPtr;
        nint eq = 0;
        D3D11Native.Check(MfNative.MFCreateEventQueue(&eq), "MFCreateEventQueue");
        _eventQueue = eq;
        _currentType = initialType;
        AddRef(_currentType);
        _selfUnknown = _wrappers.GetOrCreateComInterfaceForObject(this, CreateComInterfaceFlags.None);
    }

    public nint QueryInterface(Guid iid)
    {
        nint res = 0;
        _ = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)_selfUnknown)[0])(_selfUnknown, &iid, &res);
        return res;
    }

    private static void AddRef(nint p) { if (p != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)p)[1])(p); }

    public void QueueSimpleEvent(uint met)
    {
        var g = Guid.Empty;
        _ = ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, int, nint, int>)(*(void***)_eventQueue)[7])(_eventQueue, met, &g, 0, 0);
    }

    public void Shutdown() => _ = ((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)_eventQueue)[9])(_eventQueue);

    public int GetEvent(uint flags, nint* ppEv) => ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(void***)_eventQueue)[3])(_eventQueue, flags, ppEv);
    public int BeginGetEvent(nint cb, nint st) => ((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)(*(void***)_eventQueue)[4])(_eventQueue, cb, st);
    public int EndGetEvent(nint res, nint* ppEv) => ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(void***)_eventQueue)[5])(_eventQueue, res, ppEv);
    public int QueueEvent(uint met, Guid* ext, int hr, nint pv) => ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, int, nint, int>)(*(void***)_eventQueue)[7])(_eventQueue, met, ext, hr, pv);

    public int GetMediaSink(nint* pp) { AddRef(_parentSinkPtr); *pp = _parentSinkPtr; return 0; }
    public int GetIdentifier(uint* pdw) { *pdw = StreamId; return 0; }
    public int GetMediaTypeHandler(nint* pp) { *pp = QueryInterface(typeof(IMfMediaTypeHandler).GUID); return 0; }
    public int ProcessSample(nint pSample)
    {
        if (pSample == 0) return 0;
        long ts = 0;
        _ = ((delegate* unmanaged[Stdcall]<nint, long*, int>)(*(void***)pSample)[35])(pSample, &ts);
        bool isKey = MfNative.GetU32(pSample, MfNative.MfSampleExtensionCleanPoint) != 0;
        nint memBuf = 0;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(void***)pSample)[41])(pSample, &memBuf) >= 0 && memBuf != 0)
        {
            try
            {
                byte* pData = null; uint ml = 0, cl = 0;
                if (((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)(*(void***)memBuf)[3])(memBuf, &pData, &ml, &cl) >= 0 && cl > 0)
                {
                    try
                    {
                        var bytes = new byte[cl];
                        Marshal.Copy((nint)pData, bytes, 0, (int)cl);
                        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - LastSubmitTimestamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        OutputFrames.Enqueue(new EncodedFrame(bytes, isKey, ts, Math.Max(0, ms)));
                    }
                    finally { _ = ((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)memBuf)[4])(memBuf); }
                }
            }
            finally { D3D11Native.Release(ref memBuf); }
        }
        QueueSimpleEvent(305); // MEStreamSinkRequestSample
        return 0;
    }
    public int PlaceMarker(int eMarkerType, nint pv, nint ctx)
    {
        var g = Guid.Empty;
        _ = ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, int, nint, int>)(*(void***)_eventQueue)[7])(_eventQueue, 306, &g, 0, ctx);
        return 0;
    }
    public int Flush() => 0;

    public int IsMediaTypeSupported(nint pMt, nint* ppMt)
    {
        if (ppMt != null) *ppMt = 0;
        if (pMt == 0) return unchecked((int)0x80004003);
        Guid sub = default; var k = MfNative.MfMtSubtype;
        if (((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)(*(void***)pMt)[10])(pMt, &k, &sub) >= 0 && sub == MfNative.MfVideoFormatH264)
            return 0;
        return MfEInvalidMediaType;
    }
    public int GetMediaTypeCount(uint* pc) { *pc = 1; return 0; }
    public int GetMediaTypeByIndex(uint idx, nint* pp) { if (idx != 0) return unchecked((int)0xC00D36B9); AddRef(_currentType); *pp = _currentType; return 0; }
    public int SetCurrentMediaType(nint pMt) { D3D11Native.Release(ref _currentType); _currentType = pMt; AddRef(_currentType); return 0; }
    public int GetCurrentMediaType(nint* pp) { AddRef(_currentType); *pp = _currentType; return 0; }
    public int GetMajorType(Guid* pGuid) { *pGuid = MfNative.MfMediaTypeVideo; return 0; }

    public void Dispose()
    {
        Shutdown();
        D3D11Native.Release(ref _currentType);
        var eq = _eventQueue; D3D11Native.Release(ref eq);
        var u = _selfUnknown; D3D11Native.Release(ref u);
    }
}

[GeneratedComClass]
internal sealed unsafe partial class MemH264Sink : IMfMediaSink, IMfClockStateSink, IDisposable
{
    private const int MfENoClock = unchecked((int)0xC00D36D7);

    private readonly StrategyBasedComWrappers _wrappers = new();
    private readonly nint _selfUnknown;
    private readonly MemStreamSink _stream;
    private nint _clock;
    private bool _shutdown;
    public ConcurrentQueue<EncodedFrame> OutputFrames => _stream.OutputFrames;
    public long LastSubmitTimestamp { get => _stream.LastSubmitTimestamp; set => _stream.LastSubmitTimestamp = value; }

    public MemH264Sink(nint initialH264Type)
    {
        _selfUnknown = _wrappers.GetOrCreateComInterfaceForObject(this, CreateComInterfaceFlags.None);
        var sinkPtr = QuerySelf(typeof(IMfMediaSink).GUID);
        _stream = new MemStreamSink(_wrappers, sinkPtr, initialH264Type);
        D3D11Native.Release(ref sinkPtr);
    }

    public nint UnknownPtr => _selfUnknown;

    private static void AddRef(nint p) { if (p != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)p)[1])(p); }

    private nint QuerySelf(Guid iid)
    {
        nint res = 0;
        _ = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)_selfUnknown)[0])(_selfUnknown, &iid, &res);
        return res;
    }

    public int GetCharacteristics(uint* pdwCharacteristics) { *pdwCharacteristics = 0x1 | 0x2 | 0x4; return 0; }
    public int AddStreamSink(uint id, nint mt, nint* pp)
    {
        _stream.StreamId = id;
        if (mt != 0) _ = _stream.SetCurrentMediaType(mt);
        *pp = _stream.QueryInterface(typeof(IMfStreamSink).GUID);
        return 0;
    }
    public int RemoveStreamSink(uint id) => unchecked((int)0x80004001);
    public int GetStreamSinkCount(uint* pc) { *pc = 1; return 0; }
    public int GetStreamSinkByIndex(uint idx, nint* pp) { if (idx != 0) return unchecked((int)0x80070057); *pp = _stream.QueryInterface(typeof(IMfStreamSink).GUID); return 0; }
    public int GetStreamSinkById(uint id, nint* pp) { if (id != _stream.StreamId) return unchecked((int)0xC00D36B3); *pp = _stream.QueryInterface(typeof(IMfStreamSink).GUID); return 0; }
    public int SetPresentationClock(nint pClock)
    {
        if (_clock != 0)
        {
            var selfClk = QuerySelf(typeof(IMfClockStateSink).GUID);
            _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)_clock)[12])(_clock, selfClk);
            D3D11Native.Release(ref selfClk);
            D3D11Native.Release(ref _clock);
        }
        _clock = pClock;
        if (_clock != 0)
        {
            AddRef(_clock);
            var selfClk = QuerySelf(typeof(IMfClockStateSink).GUID);
            _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)_clock)[11])(_clock, selfClk);
            D3D11Native.Release(ref selfClk);
        }
        else
        {
            _stream.QueueSimpleEvent(301);
            _stream.QueueSimpleEvent(305);
        }
        return 0;
    }
    public int GetPresentationClock(nint* pp) { if (_clock == 0) { *pp = 0; return MfENoClock; } AddRef(_clock); *pp = _clock; return 0; }
    public int Shutdown()
    {
        if (!_shutdown) { _shutdown = true; _stream.Shutdown(); }
        return 0;
    }

    public int OnClockStart(long t, long off) { _stream.QueueSimpleEvent(301); _stream.QueueSimpleEvent(305); return 0; }
    public int OnClockStop(long t) { _stream.QueueSimpleEvent(302); return 0; }
    public int OnClockPause(long t) { _stream.QueueSimpleEvent(303); return 0; }
    public int OnClockRestart(long t) { _stream.QueueSimpleEvent(301); _stream.QueueSimpleEvent(305); return 0; }
    public int OnClockSetRate(long t, float r) => 0;

    public void Dispose()
    {
        Shutdown();
        _stream.Dispose();
        D3D11Native.Release(ref _clock);
        var u = _selfUnknown; D3D11Native.Release(ref u);
    }
}

/// Hardware H.264 encoder via IMFSinkWriter + custom in-memory IMFMediaSink (zero disk I/O, zero-copy GPU NV12).
internal sealed unsafe class SinkWriterH264Encoder : IDisposable
{
    private readonly MemH264Sink _sink;
    private readonly nint _sw;
    private readonly nint _dxgiMgr;
    private readonly nint _mft;
    private readonly nint _codecApi;
    private readonly uint _streamIdx;

    public string EncoderName { get; } = "";
    public bool IsHardware { get; }

    public SinkWriterH264Encoder(nint d3d11Device, uint width, uint height, uint fps, uint bitrateBps)
    {
        D3D11Native.Check(MfNative.MFStartup(MfNative.MfVersion, 0), "MFStartup");
        nint outMt = 0, inMt = 0, attrs = 0;
        try
        {
            D3D11Native.Check(MfNative.MFCreateMediaType(&outMt), "OutMT");
            MfNative.SetGuid(outMt, MfNative.MfMtMajorType, MfNative.MfMediaTypeVideo);
            MfNative.SetGuid(outMt, MfNative.MfMtSubtype, MfNative.MfVideoFormatH264);
            MfNative.SetU32(outMt, MfNative.MfMtAvgBitrate, bitrateBps);
            MfNative.SetU64(outMt, MfNative.MfMtFrameSize, MfNative.Pack2U32(width, height));
            MfNative.SetU64(outMt, MfNative.MfMtFrameRate, MfNative.Pack2U32(fps, 1));
            MfNative.SetU32(outMt, MfNative.MfMtInterlaceMode, 2);
            MfNative.SetU64(outMt, MfNative.MfMtPixelAspectRatio, MfNative.Pack2U32(1, 1));
            MfNative.SetU32(outMt, MfNative.MfMtMpeg2Profile, 66); // Constrained/Base

            _sink = new MemH264Sink(outMt);

            uint token = 0; nint mgr = 0;
            D3D11Native.Check(MfNative.MFCreateDXGIDeviceManager(&token, &mgr), "DXGIMgr");
            _dxgiMgr = mgr;
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)(*(void***)_dxgiMgr)[7])(_dxgiMgr, d3d11Device, token), "ResetDev");

            D3D11Native.Check(MfNative.MFCreateAttributes(&attrs, 4), "MFCreateAttributes");
            MfNative.SetU32(attrs, new Guid("a634a91c-822b-41b9-a494-4de4643612b0"), 1); // MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS
            MfNative.SetU32(attrs, new Guid("f34b9093-05e0-4b16-993d-3e2a2cde6ad3"), 1); // MF_LOW_LATENCY
            var d3dMgrKey = new Guid("ec822da2-e1e9-4b29-a0d8-563c719f5269"); // MF_SINK_WRITER_D3D_MANAGER
            _ = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint, int>)(*(void***)attrs)[27])(attrs, &d3dMgrKey, _dxgiMgr);

            nint sw = 0;
            D3D11Native.Check(MfNative.MFCreateSinkWriterFromMediaSink(_sink.UnknownPtr, attrs, &sw), "CreateSinkWriterFromMediaSink");
            _sw = sw;

            _streamIdx = 0; // Fixed stream 0 already exists on MemH264Sink

            D3D11Native.Check(MfNative.MFCreateMediaType(&inMt), "InMT");
            MfNative.SetGuid(inMt, MfNative.MfMtMajorType, MfNative.MfMediaTypeVideo);
            MfNative.SetGuid(inMt, MfNative.MfMtSubtype, MfNative.MfVideoFormatNv12);
            MfNative.SetU64(inMt, MfNative.MfMtFrameSize, MfNative.Pack2U32(width, height));
            MfNative.SetU64(inMt, MfNative.MfMtFrameRate, MfNative.Pack2U32(fps, 1));
            MfNative.SetU32(inMt, MfNative.MfMtInterlaceMode, 2);
            MfNative.SetU64(inMt, MfNative.MfMtPixelAspectRatio, MfNative.Pack2U32(1, 1));
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)(*(void***)_sw)[4])(_sw, _streamIdx, inMt, 0), "SetInputMediaType");
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)_sw)[5])(_sw), "BeginWriting");

            nint swMft = 0; var gNull = Guid.Empty; var gMft = MfNative.IidIMFTransform;
            if (((delegate* unmanaged[Stdcall]<nint, uint, Guid*, Guid*, nint*, int>)(*(void***)_sw)[12])(_sw, _streamIdx, &gNull, &gMft, &swMft) >= 0 && swMft != 0)
            {
                _mft = swMft;
                nint swAttrs = 0;
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(void***)_mft)[8])(_mft, &swAttrs) >= 0 && swAttrs != 0)
                {
                    IsHardware = MfNative.GetU32(swAttrs, MfNative.MfSaD3d11Aware) != 0;
                    EncoderName = MfNative.GetString(swAttrs, MfNative.MftFriendlyName);
                    if (string.IsNullOrEmpty(EncoderName)) EncoderName = IsHardware ? "MF Hardware H.264 (D3D11)" : "MF Software H.264";
                    D3D11Native.Release(ref swAttrs);
                }
                var codecIid = MfNative.IidICodecAPI; nint cPtr = 0;
                if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)_mft)[0])(_mft, &codecIid, &cPtr) >= 0 && cPtr != 0)
                {
                    _codecApi = cPtr;
                    MfNative.SetCodecBool(_codecApi, MfNative.CodecApiLowLatencyMode, true);
                    MfNative.SetCodecU32(_codecApi, MfNative.CodecApiRateControlMode, 0);
                    MfNative.SetCodecU32(_codecApi, MfNative.CodecApiMeanBitrate, bitrateBps);
                    MfNative.SetCodecU32(_codecApi, MfNative.CodecApiGopSize, fps * 2);
                    MfNative.SetCodecU32(_codecApi, MfNative.CodecApiDefaultBCount, 0);
                }
            }
            else EncoderName = "MF SinkWriter H.264";
        }
        finally
        {
            D3D11Native.Release(ref inMt);
            D3D11Native.Release(ref outMt);
            D3D11Native.Release(ref attrs);
        }
    }

    public void RequestKeyFrame() => MfNative.SetCodecU32(_codecApi, MfNative.CodecApiForceKeyFrame, 1);

    public List<EncodedFrame> EncodeNv12Texture(nint nv12Texture, long timestamp100Ns, long duration100Ns)
    {
        nint sample = 0, buf = 0;
        try
        {
            D3D11Native.Check(MfNative.MFCreateSample(&sample), "MFCreateSample");
            var iidTex = MfNative.IidID3D11Texture2D;
            D3D11Native.Check(MfNative.MFCreateDXGISurfaceBuffer(&iidTex, nv12Texture, 0, 0, &buf), "MFCreateDXGISurfaceBuffer");
            uint ml = 0;
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(void***)buf)[7])(buf, &ml), "GetMaxLength");
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(void***)buf)[6])(buf, ml), "SetCurrentLength");
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)sample)[42])(sample, buf), "AddBuffer");
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, long, int>)(*(void***)sample)[36])(sample, timestamp100Ns), "SetSampleTime");
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, long, int>)(*(void***)sample)[38])(sample, duration100Ns), "SetSampleDuration");
            _sink.LastSubmitTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)(*(void***)_sw)[6])(_sw, _streamIdx, sample), "WriteSample");
        }
        finally
        {
            D3D11Native.Release(ref buf);
            D3D11Native.Release(ref sample);
        }

        for (int i = 0; i < 40 && _sink.OutputFrames.IsEmpty; i++) Thread.Sleep(0);
        var list = new List<EncodedFrame>(1);
        while (_sink.OutputFrames.TryDequeue(out var frame))
            list.Add(frame);
        return list;
    }

    public void Dispose()
    {
        if (_sw != 0) _ = ((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)_sw)[11])(_sw);
        var c = _codecApi; D3D11Native.Release(ref c);
        var m = _mft; D3D11Native.Release(ref m);
        var s = _sw; D3D11Native.Release(ref s);
        var d = _dxgiMgr; D3D11Native.Release(ref d);
        _sink.Dispose();
        _ = MfNative.MFShutdown();
    }
}
