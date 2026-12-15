using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiveKit.Proto;
using LiveKit.Rtc;

namespace CaptureSpike.Transport;

internal sealed record LiveKitStatsSnapshot(
    double OutboundFps,
    ulong FramesEncoded,
    ulong FramesSent,
    ulong BytesSent,
    string EncoderImpl,
    bool PowerEfficient,
    string QualityLimitation,
    double AvgEncodeMs,
    double RttMs,
    double InboundFps,
    ulong FramesDecoded,
    ulong FramesDropped);

/// Connects publisher (and optional loopback subscriber) rooms to LiveKit via Livekit.Rtc.Dotnet (Apache-2.0).
internal sealed class LiveKitSpikeClient : IAsyncDisposable
{
    public Room PublisherRoom { get; } = new();
    public Room SubscriberRoom { get; } = new();
    private EncodedVideoSource? _encodedSource;
    private VideoSource? _rawSource;
    private LocalVideoTrack? _track;
    private RemoteVideoTrack? _remoteTrack;
    private long _subFramesReceived;
    private CancellationTokenSource? _subCts;
    private Task? _subTask;

    public long SubscriberFramesReceived => Interlocked.Read(ref _subFramesReceived);
    public double LastSubscriberLatencyMs { get; private set; }

    public static string CreateJwt(string apiKey, string apiSecret, string room, string identity)
    {
        var now = DateTimeOffset.UtcNow;
        var header = Base64Url(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""));
        var payloadObj = new Dictionary<string, object>
        {
            ["iss"] = apiKey,
            ["sub"] = identity,
            ["name"] = identity,
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(30).ToUnixTimeSeconds(),
            ["video"] = new Dictionary<string, object>
            {
                ["room"] = room,
                ["roomJoin"] = true,
                ["canPublish"] = true,
                ["canSubscribe"] = true,
                ["canPublishData"] = true,
            }
        };
        var payload = Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObj)));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiSecret));
        var sig = Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{header}.{payload}")));
        return $"{header}.{payload}.{sig}";
    }

    public async Task ConnectPublisherAsync(string url, string token, bool preEncoded, int width, int height, uint maxBitrateBps, uint maxFps)
    {
        await PublisherRoom.ConnectAsync(url, token, new LiveKit.Rtc.RoomOptions { AutoSubscribe = false });
        if (preEncoded)
        {
            _encodedSource = new EncodedVideoSource(width, height);
            _track = LocalVideoTrack.Create("screen", _encodedSource);
        }
        else
        {
            _rawSource = new VideoSource(width, height, isScreencast: true);
            _track = LocalVideoTrack.Create("screen", _rawSource);
        }

        var opts = new LiveKit.Rtc.TrackPublishOptions
        {
            Source = TrackSource.SourceScreenshare,
            VideoCodec = VideoCodec.H264,
            Simulcast = false,
            DegradationPreference = DegradationPreference.MaintainFramerate,
            VideoEncoding = new VideoEncodingOptions { MaxBitrate = maxBitrateBps, MaxFramerate = maxFps },
        };
        if (preEncoded) opts.VideoEncoder = VideoEncoderBackend.EncoderBackendPreEncoded;
        await PublisherRoom.LocalParticipant!.PublishTrackAsync(_track, opts);
    }

    public async Task ConnectLoopbackSubscriberAsync(string url, string token)
    {
        _subCts = new CancellationTokenSource();
        var trackReady = new TaskCompletionSource<RemoteVideoTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        SubscriberRoom.TrackSubscribed += (_, e) =>
        {
            if (e.Track is RemoteVideoTrack vt) trackReady.TrySetResult(vt);
        };
        await SubscriberRoom.ConnectAsync(url, token, new LiveKit.Rtc.RoomOptions { AutoSubscribe = true });

        _subTask = Task.Run(async () =>
        {
            var vt = await trackReady.Task.WaitAsync(_subCts.Token);
            _remoteTrack = vt;
            using var stream = new VideoStream(vt, VideoBufferType.Bgra, 2);
            await foreach (var ev in stream.WithCancellation(_subCts.Token))
            {
                Interlocked.Increment(ref _subFramesReceived);
            }
        }, _subCts.Token);
    }

    public void PushEncodedFrame(byte[] annexB, int width, int height, bool isKey, long timestampUs)
    {
        var frameType = isKey ? EncodedFrameType.EncodedFrameKey : EncodedFrameType.EncodedFrameDelta;
        _encodedSource?.CaptureFrame(new EncodedVideoFrame(annexB, width, height, VideoCodec.H264, frameType, timestampUs));
    }

    public bool PollKeyframeRequested() => _encodedSource?.TakeFeedback().KeyframeRequested == true;

    public void PushRawFrame(byte[] pixels, int width, int height, VideoBufferType bufferType, long timestampUs)
    {
        var frame = new VideoFrame(width, height, bufferType, pixels);
        _rawSource?.CaptureFrame(frame, timestampUs, VideoRotation._0);
    }

    public async Task<LiveKitStatsSnapshot> GetStatsAsync()
    {
        double outFps = 0, avgEncodeMs = 0, rttMs = 0, inFps = 0;
        ulong framesEnc = 0, framesSent = 0, bytesSent = 0, framesDec = 0, framesDrop = 0;
        string encImpl = "", qualLim = "";
        bool powerEff = false;

        if (_track is not null)
        {
            var pubStats = await _track.GetStatsAsync();
            foreach (var s in pubStats)
            {
                if (s.StatsCase == LiveKit.Proto.RtcStats.StatsOneofCase.OutboundRtp)
                {
                    var o = s.OutboundRtp.Outbound;
                    outFps = o.FramesPerSecond;
                    framesEnc = o.FramesEncoded;
                    framesSent = o.FramesSent;
                    bytesSent = s.OutboundRtp.Sent?.BytesSent ?? 0;
                    encImpl = o.EncoderImplementation ?? "";
                    powerEff = o.PowerEfficientEncoder;
                    qualLim = o.QualityLimitationReason.ToString();
                    avgEncodeMs = framesEnc > 0 ? (o.TotalEncodeTime * 1000.0) / framesEnc : 0;
                }
                else if (s.StatsCase == LiveKit.Proto.RtcStats.StatsOneofCase.RemoteInboundRtp)
                {
                    var ri = s.RemoteInboundRtp.RemoteInbound;
                    if (ri.HasRoundTripTime)
                        rttMs = ri.RoundTripTime * 1000.0;
                }
            }
        }

        if (_remoteTrack is not null)
        {
            var subStats = await _remoteTrack.GetStatsAsync();
            foreach (var s in subStats)
            {
                if (s.StatsCase == LiveKit.Proto.RtcStats.StatsOneofCase.InboundRtp)
                {
                    var i = s.InboundRtp.Inbound;
                    inFps = i.FramesPerSecond;
                    framesDec = i.FramesDecoded;
                    framesDrop = i.FramesDropped;
                }
            }
        }

        return new LiveKitStatsSnapshot(outFps, framesEnc, framesSent, bytesSent, encImpl, powerEff, qualLim, avgEncodeMs, rttMs, inFps, framesDec, framesDrop);
    }

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async ValueTask DisposeAsync()
    {
        _subCts?.Cancel();
        if (_subTask is not null) { try { await _subTask; } catch { } }
        _subCts?.Dispose();
        _encodedSource?.Dispose();
        _rawSource?.Dispose();
        await PublisherRoom.DisconnectAsync();
        await SubscriberRoom.DisconnectAsync();
        PublisherRoom.Dispose();
        SubscriberRoom.Dispose();
    }
}
