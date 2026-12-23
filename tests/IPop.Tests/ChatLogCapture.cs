using System.Reflection;
using IPop.Application.Files;
using Microsoft.Extensions.Logging;

namespace IPop.Tests;

/// Everything a sink could store, from every category: the rendered line, each structured value and the exception.
internal sealed class ChatLogCapture : ILoggerProvider
{
    public readonly System.Collections.Concurrent.ConcurrentQueue<(string Category, string Text)> Lines = new();
    public ILogger CreateLogger(string categoryName) => new ChatLogger(this, categoryName);
    public string[] Chat() => Lines.Where(l => l.Category == "ChatEndpoints" || l.Category.StartsWith("IPop.", StringComparison.Ordinal)).Select(l => l.Text).ToArray();
    public void Dispose() { }
}

internal sealed class ChatLogger(ChatLogCapture capture, string category) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
    {
        var values = state is IEnumerable<KeyValuePair<string, object?>> kv ? string.Join(" ", kv.Select(p => $"{p.Key}={p.Value}")) : "";
        capture.Lines.Enqueue((category, $"{formatter(state, ex)} {values} {ex}"));
    }
}

/// The NAS as chat sees it through IFileAccessService: a service account whose upload or delete fails the way the test says.
public class ChatLogNas : DispatchProxy
{
    private bool _hasAccount;
    private Func<string, string, Exception>? _upload;
    private Func<string, Exception>? _delete;

    public static IFileAccessService Fake(bool hasAccount = true, Func<string, string, Exception>? upload = null, Func<string, Exception>? delete = null)
    {
        var proxy = Create<IFileAccessService, ChatLogNas>();
        var nas = (ChatLogNas)(object)proxy;
        (nas._hasAccount, nas._upload, nas._delete) = (hasAccount, upload, delete);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
    {
        "get_HasServiceAccount" => _hasAccount,
        "get_ServiceServer" => "spj",
        nameof(IFileAccessService.UploadAsServiceAsync) => Task.FromException(_upload!((string)args![0]!, (string)args[1]!)),
        nameof(IFileAccessService.DeleteAsServiceAsync) => Task.FromException(_delete!((string)args![0]!)),
        _ => throw new NotSupportedException(method.Name),
    };
}
