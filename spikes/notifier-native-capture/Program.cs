using System.Diagnostics;
using System.Runtime.InteropServices;
using CaptureSpike.Benchmark;
using CaptureSpike.Capture;
using CaptureSpike.D3D;
using CaptureSpike.Encode;
using CaptureSpike.Transport;
using CaptureSpike.Win32;
using LiveKit.Proto;

Monitors.EnablePerMonitorDpiV2();

var url = GetArg(args, "--url") ?? Environment.GetEnvironmentVariable("LIVEKIT_URL") ?? "ws://127.0.0.1:7880";
var apiKey = GetArg(args, "--key") ?? Environment.GetEnvironmentVariable("LIVEKIT_API_KEY") ?? "devkey";
var apiSecret = GetArg(args, "--secret") ?? Environment.GetEnvironmentVariable("LIVEKIT_API_SECRET") ?? "secret";
var tokenArg = GetArg(args, "--token");
var room = GetArg(args, "--room") ?? "native-capture-spike";
var seconds = int.TryParse(GetArg(args, "--seconds"), out var s) ? s : 6;
var pubOnly = args.Contains("--pub-only");

var monitors = Monitors.List();
Console.WriteLine($"Monitors ({monitors.Count}), Virtual={Monitors.VirtualBounds()}:");
foreach (var m in monitors)
    Console.WriteLine($"  [{m.Index}] {m.DeviceName} primary={m.Primary} bounds={m.Bounds}");

var encoders = MfH264Encoder.EnumerateHardwareH264Encoders();
Console.WriteLine($"Hardware H.264 MFTs ({encoders.Count}): {(encoders.Count == 0 ? "NONE" : string.Join(", ", encoders))}");

if (args.Contains("--probe")) return;

using var d3d = CreateD3D();
if (args.Contains("--mf-diag")) { MfH264Encoder.DiagnoseEncoders(d3d.Device, d3d.Ctx); return; }
if (args.Contains("--sub-only"))
{
    await using var subClient = new LiveKitSpikeClient();
    var st = tokenArg ?? LiveKitSpikeClient.CreateJwt(apiKey, apiSecret, room, "viewer-ext");
    await subClient.ConnectLoopbackSubscriberAsync(url, st);
    await Task.Delay(seconds * 1000);
    var stSnap = await subClient.GetStatsAsync();
    Console.WriteLine($"EXT-SUB: fps={stSnap.InboundFps:F1} decoded={stSnap.FramesDecoded} dropped={stSnap.FramesDropped} streamFrames/s={subClient.SubscriberFramesReceived / (double)seconds:F1}");
    return;
}
if (args.Contains("--verify-cursor"))
{
    VerifyCursorCapture(d3d.Device, d3d.Ctx, monitors[0]);
    return;
}
if (args.Contains("--sink-test"))
{
    using var conv = new GpuColorConverter(d3d.Device, d3d.Ctx);
    using var enc = new SinkWriterH264Encoder(d3d.Device, 1920, 1080, 60, 8_000_000);
    Console.WriteLine($"SinkWriterH264Encoder: '{enc.EncoderName}' hw={enc.IsHardware}");
    var bgra = D3D11Native.CreateTexture2D(d3d.Device, 1920, 1080, D3D11Native.DxgiFormatB8G8R8A8Unorm, D3D11Native.D3d11UsageDefault, D3D11Native.D3d11BindRenderTarget | D3D11Native.D3d11BindShaderResource);
    try
    {
        var nv12 = conv.ConvertBgraToNv12(bgra, 1920, 1080, 1920, 1080);
        for (int f = 0; f < 10; f++)
        {
            foreach (var ef in enc.EncodeNv12Texture(nv12, f * 166_667L, 166_667L))
                Console.WriteLine($"  frame={f} -> {ef.AnnexB.Length}B key={ef.IsKeyFrame} {ef.EncodeMs:F2}ms head={BitConverter.ToString(ef.AnnexB.Take(8).ToArray())}");
            Thread.Sleep(16);
        }
    }
    finally { D3D11Native.Release(ref bgra); }
    return;
}

if (args.Contains("--local-bench"))
{
    await RunLocalCaptureEncodeBenchAsync(d3d.Device, d3d.Ctx, monitors, seconds);
    return;
}

Console.WriteLine($"\nTarget LiveKit: {url} room={room} duration={seconds}s per scenario");
if (args.Contains("--only-raw"))
{
    await RunScenarioAsync("3. WGC + livekit_ffi raw VideoSource (Monitor 1 -> 1080p60)", url, apiKey, apiSecret, tokenArg, room + "-raw-1080", seconds,
        d3d.Device, d3d.Ctx, monitors, monitorIndex: 0, allMonitors: false, useDxgi: false, preEncoded: false, outW: 1920, outH: 1080, cursorMotion: true, pubOnly);
    return;
}
await RunScenarioAsync("1. WGC + MF HW H264 (Monitor 1 -> 1080p60, cursor ON)", url, apiKey, apiSecret, tokenArg, room + "-1m-1080", seconds,
    d3d.Device, d3d.Ctx, monitors, monitorIndex: 0, allMonitors: false, useDxgi: false, preEncoded: true, outW: 1920, outH: 1080, cursorMotion: true, pubOnly);

uint natW = (uint)(monitors[0].Bounds.Width / 2 * 2);
uint natH = (uint)(monitors[0].Bounds.Height / 2 * 2);
await RunScenarioAsync($"2. WGC + MF HW H264 (Monitor 1 native {natW}x{natH}@60, cursor ON)", url, apiKey, apiSecret, tokenArg, room + "-1m-native", seconds,
    d3d.Device, d3d.Ctx, monitors, monitorIndex: 0, allMonitors: false, useDxgi: false, preEncoded: true, outW: natW, outH: natH, cursorMotion: true, pubOnly);

await RunScenarioAsync("3. WGC + livekit_ffi raw VideoSource (Monitor 1 -> 1080p60)", url, apiKey, apiSecret, tokenArg, room + "-raw-1080", seconds,
    d3d.Device, d3d.Ctx, monitors, monitorIndex: 0, allMonitors: false, useDxgi: false, preEncoded: false, outW: 1920, outH: 1080, cursorMotion: false, pubOnly);

try
{
    await RunScenarioAsync("4. DXGI Desktop Dup + MF HW H264 (Monitor 1 -> 1080p60)", url, apiKey, apiSecret, tokenArg, room + "-dxgi-1080", seconds,
        d3d.Device, d3d.Ctx, monitors, monitorIndex: 0, allMonitors: false, useDxgi: true, preEncoded: true, outW: 1920, outH: 1080, cursorMotion: true, pubOnly);
}
catch (Exception ex) { Console.WriteLine($"  DXGI skipped/unsupported in current session: {ex.Message}"); }

if (monitors.Count >= 2)
{
    await RunMonitorSwitchBenchmarkAsync(url, apiKey, apiSecret, tokenArg, room + "-switch", seconds, d3d.Device, d3d.Ctx, monitors);
    var vb = Monitors.VirtualBounds();
    uint allOutW = 1920;
    uint allOutH = (uint)((1920.0 * vb.Height / vb.Width) / 2) * 2;
    await RunScenarioAsync($"6. WGC 'All' 2-Monitor GPU Composite -> {allOutW}x{allOutH}@60 + MF HW", url, apiKey, apiSecret, tokenArg, room + "-all", seconds,
        d3d.Device, d3d.Ctx, monitors, monitorIndex: 0, allMonitors: true, useDxgi: false, preEncoded: true, outW: allOutW, outH: allOutH, cursorMotion: true, pubOnly);
}
else
{
    await RunSyntheticDualAnd1440pBenchAsync(url, apiKey, apiSecret, tokenArg, room, seconds, d3d.Device, d3d.Ctx, monitors[0]);
}

static async Task RunScenarioAsync(
    string title, string url, string key, string secret, string? tokenOverride, string roomName, int seconds,
    nint device, nint ctx, IReadOnlyList<MonitorInfo> monitors, int monitorIndex, bool allMonitors, bool useDxgi,
    bool preEncoded, uint outW, uint outH, bool cursorMotion, bool pubOnly)
{
    Console.WriteLine($"\n=== {title} ===");
    using var motion = new MotionWindow(allMonitors ? monitors[0].Bounds : monitors[monitorIndex].Bounds, cursorMotion);
    using var conv = new GpuColorConverter(device, ctx);
    using var wgc = useDxgi ? null : new WgcCapturer(device, ctx);
    using var dxgi = useDxgi ? new DxgiCapturer(device, ctx) : null;
    using var enc = preEncoded ? new SinkWriterH264Encoder(device, outW, outH, 60, 8_000_000) : null;
    if (enc is not null) Console.WriteLine($"  Encoder: {enc.EncoderName} (hw={enc.IsHardware})");

    await using var lk = new LiveKitSpikeClient();
    var pubToken = tokenOverride ?? LiveKitSpikeClient.CreateJwt(key, secret, roomName, "host-spike");
    var subToken = tokenOverride ?? LiveKitSpikeClient.CreateJwt(key, secret, roomName, "viewer-spike");
    await lk.ConnectPublisherAsync(url, pubToken, preEncoded, (int)outW, (int)outH, 8_000_000, 60);
    if (tokenOverride is null && !pubOnly) await lk.ConnectLoopbackSubscriberAsync(url, subToken);

    if (useDxgi) dxgi!.StartMonitor(monitors[monitorIndex]);
    else if (allMonitors) wgc!.StartAll(monitors, captureCursor: true);
    else wgc!.StartMonitor(monitors[monitorIndex], captureCursor: true);

    var proc = Process.GetCurrentProcess();
    // Warmup until first frame arrives
    var warmSw = Stopwatch.StartNew();
    nint firstTex = 0; uint fw = 0, fh = 0;
    while (warmSw.ElapsedMilliseconds < 3000)
    {
        if (useDxgi ? dxgi!.TryAcquireNextFrame(16, out firstTex, out _) : wgc!.TryAcquireFrameTexture(out firstTex, out fw, out fh))
            break;
        await Task.Delay(5);
    }
    Console.WriteLine($"  First frame in {warmSw.ElapsedMilliseconds} ms ({(useDxgi ? $"{dxgi!.Width}x{dxgi.Height}" : $"{fw}x{fh}")})");

    var cpuStart = proc.TotalProcessorTime;
    var sw = Stopwatch.StartNew();
    long pushed = 0, keyframes = 0, totalBytes = 0;
    double sumEncodeMs = 0, maxEncodeMs = 0, sumFrameMs = 0;
    byte[]? rawBuf = preEncoded ? null : new byte[outW * outH * 3 / 2];
    var nextFrameTick = 0.0;
    const double frameIntervalMs = 1000.0 / 60.0;
    _ = WinMm.TimeBeginPeriod(1);
    try
    {
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            double elapsed = sw.Elapsed.TotalMilliseconds;
            if (elapsed < nextFrameTick)
            {
                double rem = nextFrameTick - elapsed;
                if (rem > 2.0) Thread.Sleep((int)rem - 1);
                else Thread.SpinWait(200);
                continue;
            }
            nextFrameTick += frameIntervalMs;
            if (nextFrameTick < elapsed) nextFrameTick = elapsed + frameIntervalMs;

        var fSw = Stopwatch.StartNew();
        nint tex = 0; uint inW = 0, inH = 0;
        bool ok = useDxgi ? dxgi!.TryAcquireNextFrame(0, out tex, out _) : wgc!.TryAcquireFrameTexture(out tex, out inW, out inH);
        if (!ok || tex == 0) continue;
        if (useDxgi) { inW = dxgi!.Width; inH = dxgi.Height; }

        var nv12 = conv.ConvertBgraToNv12(tex, inW, inH, outW, outH);
        long tsUs = sw.ElapsedTicks * 1_000_000L / Stopwatch.Frequency;
        if (preEncoded)
        {
            if (lk.PollKeyframeRequested()) enc!.RequestKeyFrame();
            foreach (var ef in enc!.EncodeNv12Texture(nv12, tsUs * 10, 166_667))
            {
                lk.PushEncodedFrame(ef.AnnexB, (int)outW, (int)outH, ef.IsKeyFrame, tsUs);
                pushed++;
                totalBytes += ef.AnnexB.Length;
                if (ef.IsKeyFrame) keyframes++;
                sumEncodeMs += ef.EncodeMs;
                if (ef.EncodeMs > maxEncodeMs) maxEncodeMs = ef.EncodeMs;
            }
        }
        else
        {
            conv.ReadbackToByteArray(nv12, outW, outH, D3D11Native.DxgiFormatNv12, rawBuf!);
            lk.PushRawFrame(rawBuf!, (int)outW, (int)outH, VideoBufferType.Nv12, tsUs);
            pushed++;
        }
        sumFrameMs += fSw.Elapsed.TotalMilliseconds;
        }
    }
    finally { _ = WinMm.TimeEndPeriod(1); }

    var wallSec = sw.Elapsed.TotalSeconds;
    var cpuPct = (proc.TotalProcessorTime - cpuStart).TotalSeconds / (wallSec * Environment.ProcessorCount) * 100.0;
    var stats = await lk.GetStatsAsync();
    long capCount = useDxgi ? dxgi!.FramesCaptured : wgc!.TotalFramesArrived;
    double mbps = totalBytes * 8.0 / wallSec / 1_000_000.0;
    Console.WriteLine($"  Capture: {capCount / wallSec:F1} unique fps | Pushed: {pushed / wallSec:F1} fps | Total pipeline frame time avg={sumFrameMs / Math.Max(1, pushed):F2} ms");
    if (preEncoded)
        Console.WriteLine($"  MF HW Encode: avg={sumEncodeMs / Math.Max(1, pushed):F2} ms max={maxEncodeMs:F2} ms | Bitrate={mbps:F2} Mbps | Keyframes={keyframes}");
    Console.WriteLine($"  LiveKit Outbound: fps={stats.OutboundFps:F1} encoded={stats.FramesEncoded} impl='{stats.EncoderImpl}' powerEff={stats.PowerEfficient} qualLim='{stats.QualityLimitation}' rtt={stats.RttMs:F2} ms");
    Console.WriteLine($"  LiveKit Subscriber: fps={stats.InboundFps:F1} decoded={stats.FramesDecoded} dropped={stats.FramesDropped} streamFrames/s={lk.SubscriberFramesReceived / wallSec:F1}");
    Console.WriteLine($"  Process: CPU={cpuPct:F2}% (of {Environment.ProcessorCount} logical cores) | WorkingSet={proc.WorkingSet64 / (1024.0 * 1024.0):F1} MB");
}

static async Task RunMonitorSwitchBenchmarkAsync(
    string url, string key, string secret, string? tokenOverride, string roomName, int seconds,
    nint device, nint ctx, IReadOnlyList<MonitorInfo> monitors)
{
    Console.WriteLine("\n=== 5. WGC Monitor 1 <-> Monitor 2 Switch Benchmark ===");
    using var motion = new MotionWindow(monitors[1].Bounds, moveCursor: true);
    using var wgc = new WgcCapturer(device, ctx);
    using var conv = new GpuColorConverter(device, ctx);
    using var enc = new SinkWriterH264Encoder(device, 1920, 1080, 60, 8_000_000);
    await using var lk = new LiveKitSpikeClient();
    var pubToken = tokenOverride ?? LiveKitSpikeClient.CreateJwt(key, secret, roomName, "host-switch");
    await lk.ConnectPublisherAsync(url, pubToken, true, 1920, 1080, 8_000_000, 60);

    wgc.StartMonitor(monitors[0], true);
    await Task.Delay(500);

    var swSwitch = Stopwatch.StartNew();
    wgc.StartMonitor(monitors[1], true);
    nint tex = 0; uint w = 0, h = 0;
    while (!wgc.TryAcquireFrameTexture(out tex, out w, out h) && swSwitch.ElapsedMilliseconds < 2000) Thread.Sleep(1);
    var switch1To2Ms = swSwitch.Elapsed.TotalMilliseconds;
    Console.WriteLine($"  Switch Mon1 -> Mon2 first frame: {switch1To2Ms:F2} ms ({w}x{h})");

    var sw = Stopwatch.StartNew();
    long frames = 0;
    while (sw.Elapsed.TotalSeconds < Math.Min(4, seconds))
    {
        if (wgc.TryAcquireFrameTexture(out tex, out w, out h))
        {
            var nv12 = conv.ConvertBgraToNv12(tex, w, h, 1920, 1080);
            foreach (var ef in enc.EncodeNv12Texture(nv12, sw.ElapsedTicks * 10_000_000L / Stopwatch.Frequency, 166_667))
            { lk.PushEncodedFrame(ef.AnnexB, 1920, 1080, ef.IsKeyFrame, sw.ElapsedTicks * 1_000_000L / Stopwatch.Frequency); frames++; }
        }
        Thread.Sleep(15);
    }
    Console.WriteLine($"  Monitor 2 steady stream: {frames / sw.Elapsed.TotalSeconds:F1} fps");

    swSwitch.Restart();
    wgc.StartMonitor(monitors[0], true);
    while (!wgc.TryAcquireFrameTexture(out tex, out w, out h) && swSwitch.ElapsedMilliseconds < 2000) Thread.Sleep(1);
    Console.WriteLine($"  Switch Mon2 -> Mon1 first frame: {swSwitch.Elapsed.TotalMilliseconds:F2} ms ({w}x{h})");
}

static async Task RunLocalCaptureEncodeBenchAsync(nint device, nint ctx, IReadOnlyList<MonitorInfo> monitors, int seconds)
{
    Console.WriteLine($"\n=== Local WGC + GPU NV12 + MF HW H264 Benchmark ({seconds}s, no network) ===");
    using var motion = new MotionWindow(monitors[0].Bounds, moveCursor: true);
    using var wgc = new WgcCapturer(device, ctx);
    using var conv = new GpuColorConverter(device, ctx);
    using var enc = new SinkWriterH264Encoder(device, 1920, 1080, 60, 8_000_000);
    Console.WriteLine($"  Encoder: {enc.EncoderName} (hw={enc.IsHardware})");
    wgc.StartMonitor(monitors[0], captureCursor: true);
    var warmSw = Stopwatch.StartNew();
    nint tex = 0; uint w = 0, h = 0;
    while (warmSw.ElapsedMilliseconds < 3000 && !wgc.TryAcquireFrameTexture(out tex, out w, out h)) await Task.Delay(5);
    Console.WriteLine($"  First frame in {warmSw.ElapsedMilliseconds} ms ({w}x{h})");
    var proc = Process.GetCurrentProcess();
    var cpu0 = proc.TotalProcessorTime;
    var sw = Stopwatch.StartNew();
    long encoded = 0, keys = 0, bytes = 0;
    double sumEncMs = 0, sumPipeMs = 0;
    double nextTick = 0;
    _ = WinMm.TimeBeginPeriod(1);
    try
    {
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            double e = sw.Elapsed.TotalMilliseconds;
            if (e < nextTick)
            {
                double rem = nextTick - e;
                if (rem > 2.0) Thread.Sleep((int)rem - 1);
                else Thread.SpinWait(200);
                continue;
            }
            nextTick += 1000.0 / 60.0;
            if (nextTick < e) nextTick = e + 1000.0 / 60.0;
            var fSw = Stopwatch.StartNew();
            if (!wgc.TryAcquireFrameTexture(out tex, out w, out h) || tex == 0) continue;
            var nv12 = conv.ConvertBgraToNv12(tex, w, h, 1920, 1080);
            long ts100 = sw.ElapsedTicks * 10_000_000L / Stopwatch.Frequency;
            foreach (var ef in enc.EncodeNv12Texture(nv12, ts100, 166_667))
            {
                encoded++; bytes += ef.AnnexB.Length; if (ef.IsKeyFrame) keys++; sumEncMs += ef.EncodeMs;
            }
            sumPipeMs += fSw.Elapsed.TotalMilliseconds;
        }
    }
    finally { _ = WinMm.TimeEndPeriod(1); }
    var wall = sw.Elapsed.TotalSeconds;
    var cpu = (proc.TotalProcessorTime - cpu0).TotalSeconds / (wall * Environment.ProcessorCount) * 100.0;
    Console.WriteLine($"  WGC unique={wgc.TotalFramesArrived / wall:F1} fps | Encoded={encoded / wall:F1} fps | Pipe avg={sumPipeMs / Math.Max(1, encoded):F2} ms | Enc avg={sumEncMs / Math.Max(1, encoded):F2} ms | Bitrate={bytes * 8.0 / wall / 1e6:F2} Mbps | Keys={keys} | CPU={cpu:F2}% | RAM={proc.WorkingSet64 / 1048576.0:F1} MB");
}

static void VerifyCursorCapture(nint device, nint ctx, MonitorInfo monitor)
{
    Console.WriteLine("\n=== Cursor Capture Verification (WGC IsCursorCaptureEnabled=true) ===");
    using var motion = new MotionWindow(monitor.Bounds, moveCursor: false);
    using var wgc = new WgcCapturer(device, ctx);
    using var conv = new GpuColorConverter(device, ctx);
    wgc.StartMonitor(monitor, captureCursor: true);

    Thread.Sleep(200);
    MoveCursorTo(monitor.Bounds.Left + 220, monitor.Bounds.Top + 220);
    Thread.Sleep(150);
    if (!wgc.TryAcquireFrameTexture(out var tex1, out var w, out var h)) { Console.WriteLine("  No WGC frame"); return; }
    var buf1 = new byte[w * h * 4];
    conv.ReadbackToByteArray(tex1, w, h, D3D11Native.DxgiFormatB8G8R8A8Unorm, buf1);

    MoveCursorTo(monitor.Bounds.Left + 340, monitor.Bounds.Top + 220);
    Thread.Sleep(150);
    if (!wgc.TryAcquireFrameTexture(out var tex2, out w, out h)) { Console.WriteLine("  No WGC frame 2"); return; }
    var buf2 = new byte[w * h * 4];
    conv.ReadbackToByteArray(tex2, w, h, D3D11Native.DxgiFormatB8G8R8A8Unorm, buf2);

    int diffAtPos1 = CountPatchDiff(buf1, buf2, (int)w, 220 - 16, 220 - 16, 48, 48);
    int diffAtPos2 = CountPatchDiff(buf1, buf2, (int)w, 340 - 16, 220 - 16, 48, 48);
    Console.WriteLine($"  Cursor patch pixel diffs: oldPos={diffAtPos1} px, newPos={diffAtPos2} px -> {(diffAtPos1 > 10 && diffAtPos2 > 10 ? "PASS (cursor composited accurately)" : "CHECK (occluded or static)")}");
}

static int CountPatchDiff(byte[] a, byte[] b, int stridePx, int x0, int y0, int pw, int ph)
{
    int diff = 0;
    for (int y = Math.Max(0, y0); y < y0 + ph; y++)
    for (int x = Math.Max(0, x0); x < x0 + pw; x++)
    {
        int idx = (y * stridePx + x) * 4;
        if (idx + 3 >= a.Length) continue;
        if (Math.Abs(a[idx] - b[idx]) + Math.Abs(a[idx + 1] - b[idx + 1]) + Math.Abs(a[idx + 2] - b[idx + 2]) > 15) diff++;
    }
    return diff;
}

static void MoveCursorTo(int x, int y) => _ = WinMm.SetCursorPos(x, y);

static async Task RunSyntheticDualAnd1440pBenchAsync(
    string url, string key, string secret, string? tokenOverride, string roomBase, int seconds,
    nint device, nint ctx, MonitorInfo mon)
{
    Console.WriteLine("\n=== Synthetic 1440p & 2-Monitor 'All' Composite (4480x1440 GPU -> 1920x616@60) ===");
    using var motion = new MotionWindow(mon.Bounds, moveCursor: true);
    using var wgc = new WgcCapturer(device, ctx);
    using var conv = new GpuColorConverter(device, ctx);
    wgc.StartMonitor(mon, captureCursor: true);
    nint firstTex = 0; uint fw = 0, fh = 0;
    for (int i = 0; i < 60 && !wgc.TryAcquireFrameTexture(out firstTex, out fw, out fh); i++) await Task.Delay(10);

    // 1) 1440p@60 GPU upscale + MF HW H264 + LiveKit publish
    await RunGpuCompositeLiveKitAsync("5a. 2560x1440@60 GPU + MF HW H264 + LiveKit", url, key, secret, tokenOverride, roomBase + "-1440", seconds,
        device, ctx, wgc, conv, compW: 0, compH: 0, outW: 2560, outH: 1440);
    // 2) Simulated 2-Monitor "All" (4480x1440 virtual desktop GPU composite -> 1920x616@60)
    await RunGpuCompositeLiveKitAsync("5b. Simulated 'All' 2-Monitor (4480x1440 GPU -> 1920x616@60) + LiveKit", url, key, secret, tokenOverride, roomBase + "-all-sim", seconds,
        device, ctx, wgc, conv, compW: 4480, compH: 1440, outW: 1920, outH: 616);
}

static async Task RunGpuCompositeLiveKitAsync(
    string title, string url, string key, string secret, string? tokenOverride, string roomName, int seconds,
    nint device, nint ctx, WgcCapturer wgc, GpuColorConverter conv, uint compW, uint compH, uint outW, uint outH)
{
    Console.WriteLine($"\n=== {title} ===");
    nint compTex = compW > 0 ? D3D11Native.CreateTexture2D(device, compW, compH, D3D11Native.DxgiFormatB8G8R8A8Unorm, D3D11Native.D3d11UsageDefault, D3D11Native.D3d11BindRenderTarget | D3D11Native.D3d11BindShaderResource) : 0;
    try
    {
        using var enc = new SinkWriterH264Encoder(device, outW, outH, 60, 10_000_000);
        await using var lk = new LiveKitSpikeClient();
        var pubToken = tokenOverride ?? LiveKitSpikeClient.CreateJwt(key, secret, roomName, "host-comp");
        await lk.ConnectPublisherAsync(url, pubToken, true, (int)outW, (int)outH, 10_000_000, 60);

        var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        long pushed = 0, bytes = 0; double sumEncMs = 0, sumPipeMs = 0, nextTick = 0;
        _ = WinMm.TimeBeginPeriod(1);
        try
        {
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                double e = sw.Elapsed.TotalMilliseconds;
                if (e < nextTick) { double rem = nextTick - e; if (rem > 2.0) Thread.Sleep((int)rem - 1); else Thread.SpinWait(200); continue; }
                nextTick += 1000.0 / 60.0;
                if (nextTick < e) nextTick = e + 1000.0 / 60.0;

                var fSw = Stopwatch.StartNew();
                if (!wgc.TryAcquireFrameTexture(out var tex, out var w, out var h) || tex == 0) continue;
                nint src = tex; uint swW = w, swH = h;
                if (compTex != 0)
                {
                    CompositeTwo(ctx, compTex, tex);
                    src = compTex; swW = compW; swH = compH;
                }
                var nv12 = conv.ConvertBgraToNv12(src, swW, swH, outW, outH);
                long tsUs = sw.ElapsedTicks * 1_000_000L / Stopwatch.Frequency;
                if (lk.PollKeyframeRequested()) enc.RequestKeyFrame();
                foreach (var ef in enc.EncodeNv12Texture(nv12, tsUs * 10, 166_667))
                {
                    lk.PushEncodedFrame(ef.AnnexB, (int)outW, (int)outH, ef.IsKeyFrame, tsUs);
                    pushed++; bytes += ef.AnnexB.Length; sumEncMs += ef.EncodeMs;
                }
                sumPipeMs += fSw.Elapsed.TotalMilliseconds;
            }
        }
        finally { _ = WinMm.TimeEndPeriod(1); }

        var wall = sw.Elapsed.TotalSeconds;
        var cpu = (proc.TotalProcessorTime - cpuStart).TotalSeconds / (wall * Environment.ProcessorCount) * 100.0;
        var stats = await lk.GetStatsAsync();
        Console.WriteLine($"  Pushed: {pushed / wall:F1} fps | Pipe avg={sumPipeMs / Math.Max(1, pushed):F2} ms | Enc avg={sumEncMs / Math.Max(1, pushed):F2} ms | Bitrate={bytes * 8.0 / wall / 1e6:F2} Mbps");
        Console.WriteLine($"  LiveKit Outbound: fps={stats.OutboundFps:F1} encoded={stats.FramesEncoded} qualLim='{stats.QualityLimitation}' | Publisher CPU={cpu:F2}% RAM={proc.WorkingSet64 / 1048576.0:F1} MB");
    }
    finally { D3D11Native.Release(ref compTex); }
}

static unsafe void CompositeTwo(nint ctx, nint compTex, nint tex)
{
    D3D11Native.CopySubresourceRegion(ctx, compTex, 0, 0, tex);
    D3D11Native.CopySubresourceRegion(ctx, compTex, 2560, 147, tex);
}

static D3dHolder CreateD3D()
{
    unsafe
    {
        nint dev = 0, ctx = 0;
        uint fl = 0;
        uint flags = D3D11Native.D3d11CreateDeviceBgraSupport | D3D11Native.D3d11CreateDeviceVideoSupport;
        D3D11Native.Check(D3D11Native.D3D11CreateDevice(0, D3D11Native.D3dDriverTypeHardware, 0, flags, null, 0, D3D11Native.D3d11SdkVersion, &dev, &fl, &ctx), "D3D11CreateDevice");
        D3D11Native.EnableMultithreadProtection(dev);
        return new D3dHolder(dev, ctx);
    }
}

static string? GetArg(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static class WinMm
{
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint period);
    [DllImport("user32.dll")] public static extern int SetCursorPos(int x, int y);
    public static uint TimeBeginPeriod(uint p) => timeBeginPeriod(p);
    public static uint TimeEndPeriod(uint p) => timeEndPeriod(p);
}

sealed class D3dHolder(nint device, nint ctx) : IDisposable
{
    public nint Device { get; private set; } = device;
    public nint Ctx { get; private set; } = ctx;
    public void Dispose()
    {
        var c = Ctx; D3D11Native.Release(ref c); Ctx = 0;
        var d = Device; D3D11Native.Release(ref d); Device = 0;
    }
}
