// News composer page: parameters, form state and autosave state (split out of NewsCompose.razor).
using IPop.Web.Components.News;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using System.Net.Http.Json;
using AppDtos = IPop.Application.News;

namespace IPop.Web.Pages;

public partial class NewsCompose
{
    /// Set on /news/{Id:guid}/edit: the live post this composer revises. Never changes: NewsComposePage makes a new composer per post.
    [Parameter] public Guid? Id { get; set; }

    private const int MaxFiles = 10;
    private const long MaxFileBytes = 25L * 1024 * 1024;
    private const long MaxInlineImageBytes = 5L * 1024 * 1024;
    private const long MaxInlineVideoBytes = 100L * 1024 * 1024;
    private static readonly HashSet<string> ImageExts = [".png", ".jpg", ".jpeg", ".gif", ".webp"];

    // ── Draft identity + form ────────────────────────────────────────────────────
    private Guid? draftId;
    private int baseVersion;
    private int? baseContentVersion;
    private bool IsRevision => Id is not null;
    private bool loading = true;
    private string? loadError;

    private string title = "";
    private string body = "";
    /// The stored text of a plain-text post, until the author edits it: saved back as it is, not as html.
    private string? plainBody;
    private string formType = "news";
    private bool formRequiresAck;
    private DateTime? formAckDueAt;
    private bool pinOn;
    private bool scheduleOn;
    private DateTime? publishAt;
    private string coverMode = "auto";
    private Guid? coverMediaId;
    private readonly List<NewsComposerAttachment> attachments = [];
    private readonly List<AppDtos.NewsTargetInput> formTargets = [];
    private string targetKind = "";
    private string targetValue = "";
    private readonly Dictionary<string, string> userNames = new(StringComparer.OrdinalIgnoreCase);
    private bool ackAgain;
    private string? ackAgainHint;
    private string? postStatus;

    // ── Autosave ─────────────────────────────────────────────────────────────────
    private NewsSaveState saveState = NewsSaveState.Idle;
    private DateTime? lastSavedAt;
    private bool conflict;
    private bool conflictCopy;
    private bool dirty;
    private bool inflight;
    private bool disposed;
    private string? saveError;
    private int generation;
    /// One-shot: the author already approved leaving (Back, or the nav prompt), so the next
    /// LocationChanging must pass without asking a second time.
    private bool navigationApproved;
    /// Bumped on every user edit (and on a conflict reload). A save only clears `dirty` when this is
    /// unchanged from what it captured — so an edit made mid-save is never marked saved by the older response.
    private int editSeq;
    private readonly SemaphoreSlim saveGate = new(1, 1);
    private System.Threading.Timer? debounce;

    // ── Capability + UI ──────────────────────────────────────────────────────────
    private bool canManage;
    private bool previewOpen;
    private NewsPreviewDevice device = NewsPreviewDevice.Desktop;
    private bool PublishBusy;
    private bool coverUploading;
    private string? previewHtml;
    private string? previewError;

    /// All form editing is frozen while a conflict is unresolved or a publish is in flight.
    private bool Locked => conflict || PublishBusy;

    /// Nothing may be published before the post arrived and the editor really shows it.
    private bool BodyReady => !loading && loadError is null && draftId is not null && rte?.Holds(body) == true;

    // ── Media ────────────────────────────────────────────────────────────────────
    private readonly Dictionary<Guid, string> mediaUrls = [];
    private readonly Dictionary<Guid, NewsComposerMediaRef> mediaRefs = [];

    private ElementReference titleRef;
    private NewsRichEditor? rte;
    private int uploadsInFlight;
    private DotNetObjectReference<NewsCompose>? selfRef;
    private IJSObjectReference? guardModule;
    private bool dropsInstalled;
    private CancellationTokenSource? lifetimeCts;

    private const string AttachAccept = ".pdf,.doc,.docx,.xls,.xlsx,.ppt,.pptx,.csv,.txt,.png,.jpg,.jpeg";

    /// A file handed over by the JS drop/pick bridge (Blazor's DragEventArgs carries names only).
    public sealed record DroppedFile(string Name, string ContentType, byte[] Data);

    private string AuthorName => Auth.Me?.Name ?? "You";
    private string Initials => string.Concat(AuthorName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w[0]).Take(2)).ToUpperInvariant();
}
