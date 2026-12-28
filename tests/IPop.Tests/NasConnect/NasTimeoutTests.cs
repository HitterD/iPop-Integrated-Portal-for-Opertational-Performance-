using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.Extensions.Configuration;
using Xunit;
using Xunit.Abstractions;

namespace IPop.Tests.NasConnect;

/// A fake DSM on 127.0.0.1 behind the real NAS transport (HttpSynologyGateway.CreateHandler): pinned TLS, one
/// connection per request. Dead = the connection is never completed, like a plant whose link is down.
/// Only a NAS that starts dead has the real 3 s connect limit: a busy machine can need that long for a TLS handshake,
/// and a NAS that works must not look down because of it.
internal sealed class LoopbackNas : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _cert;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lazy<HttpClient> _http;
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _connects;

    /// The transport of a NAS that works: the real one with a connect limit no machine reaches.
    public static readonly TimeSpan PatientConnect = TimeSpan.FromSeconds(60);
    public static SocketsHttpHandler Transport(IConfiguration cfg, bool dead)
    {
        var handler = HttpSynologyGateway.CreateHandler(new NasCertificatePins(cfg));
        if (!dead) handler.ConnectTimeout = PatientConnect;
        return handler;
    }

    public volatile bool Dead;
    public TimeSpan HandshakeDelay { get; init; }
    public TimeSpan AnswerDelay { get; init; }
    /// What a download answers; without it every call answers an empty listing.
    public byte[]? File { get; init; }
    /// The JSON answer to one request (its raw text); null answers the usual one. Runs before the answer is sent.
    public Func<string, Task<string?>>? Answer { get; set; }
    private int _downloads;
    public int Downloads => Volatile.Read(ref _downloads);
    public int Connects => Volatile.Read(ref _connects);
    public IConfiguration Cfg { get; }
    public HttpSynologyGateway Gateway => new(_http.Value, Cfg);
    /// The first request has arrived in full.
    public Task Asked => _asked.Task;
    public string Url { get; }
    public string Pin { get; }

    public LoopbackNas()
    {
        using var key = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=synology", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _cert = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
        _listener.Start();
        var url = Url = $"https://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        Pin = NasCertificatePins.PinOf(_cert);
        Cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Synology:Servers:spj"] = url, ["Synology:Servers:krw"] = url, ["Synology:Servers:jtb"] = url,
            ["Synology:Servers:smg"] = url, ["Synology:Servers:ict"] = url,
            ["Synology:CertificatePins:127_0_0_1"] = Pin,
        }).Build();
        _http = new(() => new HttpClient(Transport(Cfg, Dead)) { Timeout = Timeout.InfiniteTimeSpan });
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connects);
                _ = ServeAsync(client);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            if (Dead) await Task.Delay(Timeout.Infinite, _stop.Token);
            await Task.Delay(HandshakeDelay, _stop.Token);
            await using var ssl = new SslStream(client.GetStream());
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _cert }, _stop.Token);
            var buffer = new byte[16384];
            var request = "";
            // The whole body too: a sign-in form or an uploaded file (test files are plain ASCII).
            while (!IsComplete(request))
            {
                var n = await ssl.ReadAsync(buffer, _stop.Token);
                if (n == 0) return;
                request += Encoding.UTF8.GetString(buffer, 0, n);
            }
            _asked.TrySetResult();
            await Task.Delay(AnswerDelay, _stop.Token);
            if (File is not null && request.Contains("SYNO.FileStation.Download"))
            {
                Interlocked.Increment(ref _downloads);
                await ssl.WriteAsync(Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {File.Length}\r\nConnection: close\r\n\r\n"), _stop.Token);
                await ssl.WriteAsync(File, _stop.Token);
                return;
            }
            var body = Answer is not null && await Answer(request) is { } own ? own
                : request.StartsWith("POST") ? """{"success":true,"data":{"sid":"sid"}}"""
                : """{"success":true,"data":{"total":0,"offset":0,"shares":[],"files":[]}}""";
            await ssl.WriteAsync(Encoding.UTF8.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), _stop.Token);
        }
        catch (Exception) { /* the client hung up, or the test ended */ }
    }

    private static bool IsComplete(string request)
    {
        var headers = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headers < 0) return false;
        var length = System.Text.RegularExpressions.Regex.Match(request[..headers], @"\r\nContent-Length: (\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return !length.Success || request.Length - headers - 4 >= int.Parse(length.Groups[1].Value);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        if (_http.IsValueCreated) _http.Value.Dispose();
        _cert.Dispose();
    }
}

/// Files while a NAS does not answer (performance findings A1, A2, A3): what people wait for, and how often the NAS is tried.
/// The waits are only printed. What is checked is what was waited for: a NAS that never completes a connection can
/// answer nobody, so "one connect, ended by the connect limit" is the whole wait, however busy the machine is.
public class NasTimeoutTests(ITestOutputHelper output)
{
    private static FileAccessService Svc(NasHarness h, LoopbackNas nas) =>
        new(new IPop.Infrastructure.Persistence.IPopDbContext(h.Tdb.Options), nas.Gateway, h.Protector, h.Cfg, h.Log, h.Cache);

    /// Signed in with the fake gateway; live = the NAS session is still remembered.
    private static async Task<Guid> User(NasHarness h, string nik, bool live, string server = "krw")
    {
        var user = h.Tdb.AddUser(nik);
        await h.Svc().SetCredentialAsync(user.Id, server, "u" + nik, "pw", default);
        if (!live) h.Cache.Remove(user.Id, server);
        h.Cache.ForgetOutcome(user.Id, server);
        return user.Id;
    }

    private async Task Fails(string what, Func<Task> call)
    {
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<SynoException>(call);
        output.WriteLine($"{what}: {sw.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal(NasFailure.Unreachable, ex.Failure);
    }

    [Fact]
    public async Task Opening_a_folder_on_a_dead_nas_waits_for_one_connect_not_one_per_request()
    {
        using var h = new NasHarness();
        using var nas = new LoopbackNas { Dead = true };
        var me = await User(h, "99501", live: false);

        await Task.WhenAll(   // what the Files page sends together
            Fails("page", () => Svc(h, nas).ListFolderPageAsync(me, "krw", "/a", 0, 500, default)),
            Fails("shares", () => Svc(h, nas).ListSharesAsync(me, "krw", default)),
            Fails("storage", () => Svc(h, nas).GetStorageInfoAsync(me, "krw", default)));
        output.WriteLine($"connects: {nas.Connects}");

        Assert.Equal(1, nas.Connects);
        Assert.True(h.Cache.HasNoConnection("krw", DateTime.UtcNow, out _));   // ended by the connect limit, not the 20 s sign-in limit
        Assert.InRange(HttpSynologyGateway.ConnectTimeout, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task People_with_a_live_session_share_one_failed_connect()
    {
        using var h = new NasHarness();
        using var nas = new LoopbackNas { Dead = true };
        var a = await User(h, "99502", live: true);
        var b = await User(h, "99503", live: true);

        await Fails("A, first click", () => Svc(h, nas).ListFolderPageAsync(a, "krw", "/a", 0, 500, default));
        await Fails("A, second click", () => Svc(h, nas).ListFolderPageAsync(a, "krw", "/b", 0, 500, default));
        await Fails("B, first click", () => Svc(h, nas).ListFolderPageAsync(b, "krw", "/a", 0, 500, default));
        output.WriteLine($"connects: {nas.Connects}");

        Assert.Equal(1, nas.Connects);   // the second click and B did not wait for a connect of their own
        Assert.Equal(SiteStates.Slow, (await Svc(h, nas).GetSiteStatusesAsync(b, default)).Single(s => s.Server == "krw").State);
    }

    [Fact]
    public async Task A_far_plant_with_a_slow_connection_still_works()
    {
        // The connection takes at least 1.5 s here, the machine may add any time. That the real limit leaves twice
        // that is checked on the limit itself.
        var farPlant = TimeSpan.FromSeconds(1.5);
        using var real = HttpSynologyGateway.CreateHandler(new NasCertificatePins(new ConfigurationBuilder().Build()));
        Assert.True(real.ConnectTimeout >= 2 * farPlant, $"connect limit {real.ConnectTimeout}");

        using var h = new NasHarness();
        using var nas = new LoopbackNas { HandshakeDelay = farPlant };
        var me = await User(h, "99504", live: false, server: "smg");

        await Svc(h, nas).ListSharesAsync(me, "smg", default);   // sign-in and listing, each on a slow connection

        Assert.Equal(2, nas.Connects);
        Assert.False(h.Cache.IsUnreachable("smg", DateTime.UtcNow));
    }

    // What the real transport throws decides who is "down": only a connection that could not be opened.

    [Fact]
    public async Task A_nas_that_accepts_but_answers_slowly_is_not_a_failed_connect()
    {
        using var nas = new LoopbackNas { AnswerDelay = Timeout.InfiniteTimeSpan };
        using var limit = new CancellationTokenSource();   // like the gateway's own 80 s limit

        var listing = nas.Gateway.ListFolderAsync("krw", "sid", "/big", limit.Token);
        await nas.Asked.WaitAsync(LoopbackNas.PatientConnect);
        limit.Cancel();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listing);

        Assert.Equal(1, nas.Connects);
        Assert.False(NasCause.IsNoConnection(ex));
    }

    [Fact]
    public async Task A_wrong_certificate_and_a_refused_port_are_failed_connects()
    {
        using var nas = new LoopbackNas();
        using var other = new HttpClient(HttpSynologyGateway.CreateHandler(new NasCertificatePins(new ConfigurationBuilder().Build())));
        var tls = await Assert.ThrowsAsync<HttpRequestException>(() => new HttpSynologyGateway(other, nas.Cfg).ListSharesAsync("krw", "sid", default));
        Assert.True(NasCause.IsNoConnection(tls));

        nas.Dispose();   // nobody listens on the port any more
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => new HttpSynologyGateway(other, nas.Cfg).ListSharesAsync("krw", "sid", default));
        Assert.True(NasCause.IsNoConnection(refused));
    }

    [Fact]
    public async Task A_big_folder_that_times_out_does_not_mark_the_nas_for_others()
    {
        using var h = new NasHarness();
        var a = await User(h, "99505", live: true);
        var b = await User(h, "99506", live: true);
        h.Gw.OnShares = (_, _, _) => throw new TaskCanceledException("our own 80 s limit");
        await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(a, "krw", default));

        h.Gw.OnShares = null;
        Assert.NotEmpty(await h.Svc().ListSharesAsync(b, "krw", default));
        Assert.False(h.Cache.IsUnreachable("krw", DateTime.UtcNow));
    }

    [Fact]
    public async Task A_running_transfer_keeps_trying_and_its_success_ends_the_mark()
    {
        using var h = new NasHarness();
        var me = await User(h, "99507", live: true);
        h.Cache.MarkUnreachable("krw", DateTime.UtcNow, "timeout", noConnection: true);
        await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(me, "krw", default));

        await using (await h.Svc().DownloadAsync(me, "krw", "/a/b.txt", default)) { }

        Assert.NotEmpty(await h.Svc().ListSharesAsync(me, "krw", default));
    }

    [Theory]
    [InlineData("http_403")]   // the sign-in page is blocked by a proxy
    [InlineData("timeout")]    // DSM took the connection but the sign-in did not answer
    public async Task A_sign_in_problem_does_not_stop_people_with_a_live_session(string cause)
    {
        using var h = new NasHarness();
        var me = await User(h, "99508", live: true);
        h.Cache.MarkUnreachable("krw", DateTime.UtcNow, cause);

        Assert.NotEmpty(await h.Svc().ListSharesAsync(me, "krw", default));
        Assert.True(h.Cache.IsUnreachable("krw", DateTime.UtcNow));   // new sign-ins still wait it out
    }

    /// Runs OnPause when the random pause starts, and ends the pause at once.
    private sealed class PauseClock : TimeProvider
    {
        public Action? OnPause;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            OnPause?.Invoke();
            return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), period);
        }
    }

    [Fact]
    public async Task A_sign_in_waiting_its_random_pause_sees_the_nas_go_down_and_the_brake_is_not_fed()
    {
        var clock = new PauseClock();
        using var h = new NasHarness(new SynologySessionCache(clock, maxLoginJitter: TimeSpan.FromDays(10)));
        var me = await User(h, "99509", live: false);
        h.Gw.Logins.Clear();
        h.Cache.BeginStoredSignIn("krw");   // someone else is signing in, so this one pauses
        clock.OnPause = () => h.Cache.MarkUnreachable("krw", DateTime.UtcNow, "timeout", noConnection: true);   // someone else's attempt

        var ex = await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(me, "krw", default));

        Assert.Equal(NasFailure.Unreachable, ex.Failure);
        Assert.Empty(h.Gw.Logins);
        Assert.Equal(0, h.Cache.Brake.RecentFailures("krw"));
    }

    [Fact]
    public async Task The_attachment_nas_uses_the_same_connect_limit()
    {
        using var nas = new LoopbackNas { Dead = true };
        var opt = new IPop.Infrastructure.Attachments.AttachmentOptions { Server = "ict", Username = "svc", Password = "pw" };

        var cache = new SynologySessionCache();

        await Fails("attachment sign-in", () =>
            new IPop.Infrastructure.Attachments.AttachmentSession(cache).GetAsync(nas.Gateway, opt, refresh: false, default));

        Assert.Equal(1, nas.Connects);
        Assert.True(cache.HasNoConnection("ict", DateTime.UtcNow, out _));   // the connect limit, not the 20 s sign-in limit
    }
}
