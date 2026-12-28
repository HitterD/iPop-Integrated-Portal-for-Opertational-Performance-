using IPop.Application.Files;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Files;

// Service account: chat/mail attachments and other system files on the ICT NAS.
public partial class FileAccessService
{
    private string? ServiceUser => cfg["Synology:ServiceAccount:Username"]?.Trim();
    private string? ServicePass => cfg["Synology:ServiceAccount:Password"];

    public string? ServiceServer
    {
        get
        {
            var s = cfg["Synology:ServiceAccount:Server"]?.Trim();
            return string.IsNullOrWhiteSpace(s) ? null : s.ToLowerInvariant();
        }
    }

    public bool HasServiceAccount =>
        !string.IsNullOrWhiteSpace(ServiceUser) &&
        !string.IsNullOrWhiteSpace(ServicePass) &&
        !string.IsNullOrWhiteSpace(ServiceServer);

    public Task<Stream> DownloadAsServiceAsync(string path, CancellationToken ct)
        => WithServiceSid((srv, sid, c) => gateway.DownloadAsync(srv, sid, path, c), ct);

    public Task UploadAsServiceAsync(string dir, string filename, Stream content, CancellationToken ct)
    {
        // A session-expired retry must resend from the same place, not from the drained end.
        var start = content.CanSeek ? content.Position : -1;
        return WithServiceSid(async (srv, sid, c) =>
        {
            if (start >= 0) content.Position = start;
            await gateway.UploadAsync(srv, sid, dir, filename, content, c);
            return true;
        }, ct);
    }

    public Task DeleteAsServiceAsync(string path, CancellationToken ct)
        => WithServiceSid(async (srv, sid, c) =>
        {
            await gateway.DeleteAsync(srv, sid, path, c);
            return true;
        }, ct);

    private async Task<T> WithServiceSid<T>(Func<string, string, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var server = ServiceServer
            ?? throw new SynoException("No Synology service account configured", failure: NasFailure.NoCredential);

        var sid = await GetServiceSidAsync(server, ct);
        try { return await SynologyAuth.GuardAsync(server, () => action(server, sid, ct), ct); }
        catch (SynoException ex) when (ex.IsSessionExpired)
        {
            _sessions.ServiceSid = null;
            var fresh = await GetServiceSidAsync(server, ct);
            return await SynologyAuth.GuardAsync(server, () => action(server, fresh, ct), ct);
        }
    }

    private async Task<string> GetServiceSidAsync(string server, CancellationToken ct)
    {
        if (_sessions.ServiceSid is { } cached) return cached;
        // Negative cache: a wrong service password is not retried on every upload/download (BIGIS #55 C).
        if (_sessions.TryGetServiceFailure(out var known))
            throw new SynoException(known.Message(), failure: known);

        // One login at a time: a burst of attachment reads on a cold service session would
        // otherwise open a Synology session per request.
        await _sessions.ServiceLock.WaitAsync(ct);
        try
        {
            if (_sessions.ServiceSid is { } raced) return raced;
            if (_sessions.TryGetServiceFailure(out var racedFailure))
                throw new SynoException(racedFailure.Message(), failure: racedFailure);

            var user = ServiceUser;
            var pass = ServicePass;
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
                throw new SynoException("Synology service account is not configured", failure: NasFailure.NoCredential);

            try
            {
                var sid = await Auth.LoginAsync(server, user, pass, null, SynologyAuth.Kind.Service, ct);
                _sessions.ClearServiceFailure();
                _sessions.ServiceSid = sid;
                return sid;
            }
            catch (SynoException ex) when (!ex.IsAuthFailure && ex.Failure != NasFailure.None)
            {
                _sessions.RecordServiceFailure(ex.Failure);
                throw;
            }
            catch (SynoException ex) when (ex.IsAuthFailure)
            {
                _sessions.RecordServiceFailure(ex.Failure);
                log.LogError("Synology service account rejected by server '{Server}' ({Failure}). Chat attachments cannot be stored on the NAS until this is fixed.", server, ex.Failure);
                throw;
            }
        }
        finally { _sessions.ServiceLock.Release(); }
    }

}
