using System.Net;
using IPop.Web.Services;
using Microsoft.JSInterop;
using Xunit;

namespace IPop.Tests;

/// A tab whose refresh token was refused used to delete the stored token unconditionally. Tabs share localStorage:
/// when another tab stored its freshly rotated token after this tab's last look (slow answer, busy WASM thread),
/// the refused tab wiped the good token and the other tab was signed out at its next refresh, 15 minutes later.
[Collection(nameof(RefreshRetryDelaysCollection))]
public class AuthStaleTabClearTests
{
    /// localStorage of one browser; after <paramref name="lateStoreAfterReads"/> reads, "another tab" stores its token.
    private sealed class LateOtherTabJs(int lateStoreAfterReads) : IJSRuntime
    {
        public readonly Dictionary<string, string> Local = new() { ["ipop.refresh"] = "refresh-0" };
        private int reads;

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        {
            object? result = null;
            switch (identifier)
            {
                case "localStorage.getItem":
                    result = Local.TryGetValue((string)args![0]!, out var v) ? v : null;
                    if (++reads == lateStoreAfterReads) Local["ipop.refresh"] = "refresh-other-tab";
                    break;
                case "localStorage.setItem": Local[(string)args![0]!] = (string)args[1]!; break;
                case "localStorage.removeItem": Local.Remove((string)args![0]!); break;
            }
            return ValueTask.FromResult((T)result!);
        }

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<T>(identifier, args);
    }

    private sealed class RefuseRefresh : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
    }

    [Fact]
    public async Task A_refused_tab_does_not_delete_the_token_another_tab_stored_meanwhile()
    {
        var saved = AuthState.RefreshRetryDelays;
        AuthState.RefreshRetryDelays = [TimeSpan.Zero];
        try
        {
            // Reads: 1 = the token to refresh, 2 = "did another tab rotate?", 3 = the look again after 300 ms.
            var js = new LateOtherTabJs(lateStoreAfterReads: 3);
            var tab = new AuthState(new HttpClient(new RefuseRefresh()) { BaseAddress = new Uri("http://localhost/") }, js);

            Assert.False(await tab.TryRestoreAsync());

            Assert.Equal("refresh-other-tab", js.Local.GetValueOrDefault("ipop.refresh"));
        }
        finally { AuthState.RefreshRetryDelays = saved; }
    }
}
