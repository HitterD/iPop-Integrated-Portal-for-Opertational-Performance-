using System.Net;
using System.Text.RegularExpressions;
using IPop.Application.Notifications;

namespace IPop.Web.Services;

/// A mail body as plain text with its paragraphs, for the preview on /notifications. The mail API's own bodyText puts
/// everything on one line. The result is text, never markup: nothing in it is rendered or fetched.
public static partial class MailPreviewText
{
    public const int MaxLength = 3000;
    /// No more markup than this is read: the preview shows a few thousand characters of it.
    public const int MaxHtml = 100_000;
    /// An opening block tag: a new line, unless the text already stands on one.
    private const char Open = '\u0001';

    [GeneratedRegex(@"<(style|script|head)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Hidden();
    [GeneratedRegex(@"<br\s*/?>|</(div|li|tr|h[1-6])\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex LineEnd();
    [GeneratedRegex(@"</(p|blockquote|table|ul|ol)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphEnd();
    [GeneratedRegex(@"<(div|p|pre|table|ul|ol|h[1-6]|blockquote)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockStart();
    [GeneratedRegex(@"</t[dh]\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex CellEnd();
    [GeneratedRegex(@"\u0001(?:[^\S\n]*\u0001)*")]
    private static partial Regex Opens();
    [GeneratedRegex(@"(\n[^\S\n]*)\u0001")]
    private static partial Regex OpenOnNewLine();
    [GeneratedRegex(@"<li\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItem();
    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();
    [GeneratedRegex(@"[^\S\n]+")]
    private static partial Regex Blanks();
    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex Gaps();
    // "Password" (or "Your PIN", "Kata sandi:") alone on its line and the value alone on the next: the one-line rules of
    // PasscodeMask do not see that they belong together. A value has a digit, so "Password" above a word stays.
    [GeneratedRegex(@"^((?:\S+[^\S\n]+){0,2}[*_~`]*(?:pass(?:code|word|wd)?|pwd|sandi|otp|pin|kode (?:sandi|akses|masuk|otp|verifikasi|keamanan|rahasia|pin))(?:nya)?[*_~`]*[^\S\n]*[:=]?[^\S\n]*\n+)(?:[0-9]{3}[ -][0-9]{3}|(?=\S*[0-9])\S{4,64})$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ValueOnNextLine();

    /// The text with passcodes and passwords hidden, and as written. Hidden in the markup first: there a name and its
    /// value are still seen as belonging together across tags, lines and table cells (PasscodeMask.Html).
    public static (string Masked, string Original) Both(string? html, int maxLength = MaxLength)
    {
        var clean = Clean(html);
        return (ValueOnNextLine().Replace(From(PasscodeMask.Html(clean), maxLength), "$1hidden"), From(clean, maxLength));
    }

    private static string Clean(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = Hidden().Replace(html, " ");
        if (text.Length <= MaxHtml) return text;
        var end = text.LastIndexOf('>', MaxHtml - 1);
        return text[..(end > 0 ? end + 1 : MaxHtml)];
    }

    /// <param name="maxLength">Where the text is cut, with "…". Markup past <see cref="MaxHtml"/> is not read at all.</param>
    public static string From(string? html, int maxLength = MaxLength)
    {
        // Source line breaks mean nothing in HTML; only the tags decide where a line ends.
        var text = Clean(html).Replace('\r', ' ').Replace('\n', ' ').Replace(Open, ' ');
        text = CellEnd().Replace(text, " ");
        text = BlockStart().Replace(text, Open.ToString());
        text = ListItem().Replace(text, "• ");
        text = ParagraphEnd().Replace(text, "\n\n");
        text = LineEnd().Replace(text, "\n");
        text = OpenOnNewLine().Replace(Opens().Replace(text, Open.ToString()), "$1").Replace(Open, '\n');
        text = WebUtility.HtmlDecode(Tag().Replace(text, ""));
        text = string.Join('\n', Blanks().Replace(text, " ").Split('\n').Select(l => l.Trim()));
        text = Gaps().Replace(text, "\n\n").Trim();
        return text.Length <= maxLength ? text : text[..(char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength)].TrimEnd() + "…";
    }
}
