using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IPop.Infrastructure.Attachments;

/// <summary>
/// The attachment store's NAS session (service account). Sign-ins go through <see cref="SynologyAuth"/>, so
/// they obey the per-NAS brake and are logged; a refused or unanswered sign-in is remembered (negative cache)
/// so a wrong service password is not retried on every upload/download (BIGIS #55 C).
/// </summary>
public sealed class AttachmentSession(SynologySessionCache? cache = null, ILogger<AttachmentSession>? log = null, TimeProvider? clock = null)
{
    private readonly SynologySessionCache _cache = cache ?? new SynologySessionCache(clock);
    private readonly ILogger _log = (ILogger?)log ?? NullLogger.Instance;
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _sid;
    private (DateTimeOffset Until, NasFailure Failure)? _failed;

    public async Task<string> GetAsync(ISynologyGateway gw, AttachmentOptions opt, bool refresh, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_sid is not null && !refresh) return _sid;
            if (_failed is { } f && f.Until > _time.GetUtcNow())
                throw new SynoException(f.Failure.Message(), failure: f.Failure);
            if (string.IsNullOrEmpty(opt.Username))
                throw new SynoException("Attachments service account is not configured", failure: NasFailure.NoCredential);
            try
            {
                _sid = await new SynologyAuth(gw, _cache, _log)
                    .LoginAsync(opt.Server, opt.Username, opt.Password ?? "", null, SynologyAuth.Kind.Service, ct);
                _failed = null;
                return _sid;
            }
            catch (SynoException ex) when (ex.Failure != NasFailure.None)
            {
                _sid = null;
                var span = ex.Failure == NasFailure.Unreachable ? SynologySessionCache.UnreachableFor : SynologySessionCache.ServiceFailureFor;
                _failed = (_time.GetUtcNow() + span, ex.Failure);
                throw;
            }
        }
        finally { _lock.Release(); }
    }
}
