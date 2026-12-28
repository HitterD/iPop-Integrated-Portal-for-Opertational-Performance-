using System.Text.RegularExpressions;

namespace IPop.Application.Notifications;

/// Passcodes, passwords, PINs and OTPs the way people type them in chat, mail and comments (audit 2026-12-23, S4).
/// Three shapes: a name, at most two words, ":" or "=" and any value; a name followed by bare digits; a value in a URL.
public static partial class PasscodeMask
{
    // "pass word": notifications stored before #332 have a blank where a tag stood inside the word. "pass code" only before ":"
    // ("pass code review" is work).
    // Names nobody uses for anything else, short ones that are also a verb or a score, and "sandi", also a first name: chat history
    // starts with "Sandi Pratama: ...", so only a few known words may stand between it and the value.
    private const string Clear = @"pass(?:code|word|wd)|pass (?:word|code(?=[ \t]*[:=]))|pwd|kata sandi|kode (?:sandi|akses|masuk|otp|verifikasi|keamanan|rahasia|pin)|(?:access|security|verification|one[- ]time) code";
    private const string Short = @"otp|pin|pass";
    private const string Named = Before + "(?:(?<n>" + Clear + "|" + Short + ")" + After + Words + "|(?<n>sandi)" + After + Known + ")";
    private const string Known = KnownWord + "{0,2}(?:" + Mentions + KnownWord + "{0,2})?";
    private const string KnownWord = @"(?:[ \t]+(?:rapat|meeting|zoom|teams|wifi|room|ruang|baru|new|saya|anda|kamu|kita|your|my|the|nya|ini|itu|is|adalah|untuk|for))";
    private const string Before = @"(?<![\p{L}\p{N}?&#;%/=.@])[*_~`]{0,3}";
    private const string After = @"(?:nya)?(?![\p{L}\p{N}])";
    // "Passcode rapat Zoom:". Not when the words say the number is something else.
    private const string Words = AnyWord + "{0,2}(?:" + Mentions + AnyWord + "{0,2})?";
    private const string AnyWord = @"(?:[ \t]+\(?" + NotOther + @"\p{L}[\p{L}\p{N}-]{0,19}\)?)";
    private const string NotOther = @"(?!(?:tiket|ticket|nomor|no|number|telepon|telp|hp|phone|tanggal|tgl|date|jam|sampai|until|berlaku|valid|invoice|faktur|harga|total|biaya|lokasi|location|map|order|po)\b)";
    // "OTP @Budi Santoso 771204": people mentioned between the name and the value, as shown (up to five words; where a name ends
    // cannot be seen) or as stored in chat ("@[Budi Santoso](u:id)", see MentionPrinter).
    private const string Token = @"@\[[^\[\]\r\n]{1,200}\]\([a-z]{1,8}(?::[0-9a-f-]{36})?\)";
    private const string Person = "(?:" + Token + @"|(?>@\p{L}[\p{L}\p{N}_.,'’-]{0,29}" + WordEnd + @"(?:[ \t]+(?!(?:is|adalah|ialah|yaitu)\b)" + NotOther + @"\p{L}[\p{L}.,'’-]{0,29}" + WordEnd + "){0,4}))";
    private const string WordEnd = @"(?![\p{L}\p{N}])";
    private const string Mentions = @"(?:[\s,(*_~`-]{1,4}(?:(?:untuk|utk|buat|dari|dr|ke|milik|punya|for|from|to|by)[ \t]+)?" + Person + @"\)?){1,2}";
    private const string Colon = @"[*_~`\s]{0,4}(?:[:=]|(?<=\s)(?:is|adalah|ialah|yaitu)(?=\s))[\s*_~`""'(\[]{0,6}";
    private const string Close = @"[*_~`""')\]]{0,3}";
    // 4-10 digits in any grouping, but not a date and not the start of an amount or a longer number (phone).
    private const string Digits = @"(?![0-9]{1,2}[-/.][0-9]{1,2}[-/.](?:19|20)[0-9]{2})(?!(?:19|20)[0-9]{2}-[0-9]{2}-)[0-9](?:[ \t\u00a0-]{0,3}[0-9]){3,9}(?![0-9]|[.,:/][0-9])";
    // Letters or signs together with a digit: "aB3xY9", "Santos2026!".
    private const string Mixed = @"(?!" + Token + @"|https?:|rp\.?[0-9]|idr|usd)(?=[^\s<>]*[0-9])(?=[^\s<>]*[^\s<>0-9.,:/()\[\]-])[^\s<>]{3,63}[^\s<>.,;:!?)\]*_~`""']";

    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static Regex? typed;
    private static Regex Typed() => typed ??= new(Named + Colon + "(?:" + Person + @"[\s,:=*_~`(-]{1,4})?(?:" + Digits + "|" + Mixed + ")" + Close, Opt | Built);

    /// No ":": only a few harmless words may stand between, and passcode/password need exactly six digits, or letters and digits
    /// together ("password Santos2026", also what a table row becomes in a preview).
    private static Regex? typedBare;
    private static Regex TypedBare() => typedBare ??= new(Before + @"(?:(?<n>" + Clear + ")" + After + Plain + @"[0-9]{3}[ \t-]{0,3}[0-9]{3}|(?<n>" + Clear + ")" + After + Plain + @"(?=[^\s<>]*\p{L})(?=[^\s<>]{6})" + Mixed + @"|(?<n>sandi|" + Short + "|kode (?:sandi|akses|otp|verifikasi|pin))" + After + Plain + @"[0-9]{4,8})(?![0-9]|[.,:/][0-9])" + Close, Opt | Built);
    private const string Plain = "(?:" + Known + @"[ \t*_~`(]{1,4}|" + KnownWord + "{0,2}" + Mentions + KnownWord + @"{0,2}[\s,*_~`(-]{1,4})";

    /// Digits stuck to the name: "PIN4821", "Passcode483920". Not a product or ticket code, a file name or part of a longer code,
    /// nor the next one in a row of those ("SKU PIN4821, PIN4822").
    private static Regex? glued;
    private static Regex Glued() => glued ??= new(Before + @"(?<!\b(?:tiket|ticket|produk|product|barang|item|part|sku|model|tipe|type|seri|file|dokumen|invoice|po)[ \t:#]{1,3}(?:(?:pin|otp)[0-9]{4,8}[ \t]*(?:[,/&]|dan|and)[ \t]*){0,5})(?<n>passcode|password|pin|otp)(?:nya)?(?:[0-9]{3}[ -][0-9]{3}|[0-9]{4,8})(?![\p{L}\p{N}]|[.,:/_-][\p{L}\p{N}])" + Close, Opt | Built);

    /// Letters only ("Password: rahasia"). Alone on its line, or in the quote of a ticket toast (“…”), any word but a few is a value.
    /// With more text behind it, or on the next line, it is one too unless it starts an ordinary sentence (Sentence).
    private static Regex? typedWord;
    private static Regex TypedWord() => typedWord ??= new(Before + "(?<n>" + Clear + ")" + After + Words + @"[*_~`\s]{0,4}[:=](?:[ \t*_~`""'(\[]{0,6}(?!(?:hidden|required|wajib|expired|salah|wrong|invalid|changed|reset|lupa|baru|nanti|tba)\b)" + Letters + @"{4,64}(?=[ \t]*(?:\r?$|”))"
        + @"|(?>[\s*_~`""'(\[]{0,6})(?:" + Token + @"[\s,:=*_~`(-]{1,4})?(?!" + Token + "|" + Sentence + ")(?:" + Letters + @"{4,64}(?=[\s”]|$)|" + Letters + "{1,64}(?=…)))", Opt | RegexOptions.Multiline | Built);
    private const string Letters = @"[^\s<>0-9:/…”]";
    private const string Sentence = @"(?:hidden|required|wajib|expired|salah|wrong|invalid|changed|reset|lupa|baru|nanti|tba|sudah|belum|tidak|jangan|harus|akan|sedang|masih|bisa|mohon|tolong|silakan|silahkan|hubungi|tanya|minta|cek|lihat|klik|pilih|gunakan|pakai|simpan|ubah|ganti|diganti|dikirim|berlaku|pastikan|minimal|maksimal|minimum|maximum|must|should|please|contact|call|ask|check|see|click|use|choose|keep|never|always|make|cara|kapan|untuk|yang|dari|dengan|atau|how|when|what|your|user|username|email|meeting|link|nama|name|salam|hormat|terima|makasih|thanks|thank|regards)(?=[\s.,;!?]|$)";

    /// Cut short by a preview: whatever of the value is left at the very end.
    private static Regex? typedCut;
    private static Regex TypedCut() => typedCut ??= new("(?:" + Before + "(?<n>" + Clear + ")" + After + Words + Colon + @"[^\s<>…”]{1,64}?|" + Named + Colon + @"[0-9][0-9 -]{0,9}|" + Before + "(?<n>" + Clear + "|" + Short + ")" + After + KnownWord + "{0,2}" + Mentions + KnownWord + @"{0,2}[\s,*_~`(-]{1,4}[0-9][0-9 -]{0,9}(?=\s*(?:…|\.\.\.)))(?=\s*(?:…|\.\.\.)\s*(?:$|”)|”|\s*\z)", Opt | Built);

    /// https://us02web.zoom.us/j/…?pwd=…, also encoded inside another address.
    private static Regex? urlValue;
    private static Regex UrlValue() => urlValue ??= new(@"(?<=(?:[?&#;]|%(?:25)*(?:3F|26|23))(?:pwd|passcode|password|passwd|pass|pin|otp)(?:=|%(?:25)*3D))[^\s&#<>""']+", Opt | Built);

    /// wholeText: a preview cut short may end in half a value. meetingName: ours, a word in it is no value ("New passcode: Password: Workshop").
    private static string TypedValues(string text, bool wholeText, bool meetingName = false)
    {
        // Each rule is only tried on a text with a character it cannot match without. A link field is masked piece by piece, and
        // trying them all on every ",Passcode hidden " was nearly all of its time.
        if (HasDigit(text)) text = Typed().Replace(text, "${n} hidden");
        if (HasDigit(text)) text = TypedBare().Replace(text, "${n} hidden");
        if (HasDigit(text)) text = Glued().Replace(text, "${n} hidden");
        if (!meetingName && text.AsSpan().ContainsAny(':', '=')) text = TypedWord().Replace(text, "${n} hidden");
        return wholeText && CutNeeds().IsMatch(text) ? TypedCut().Replace(text, "${n} hidden") : text;
    }

    private static bool HasDigit(string text) => text.AsSpan().ContainsAnyInRange('0', '9');

    /// What every match of TypedCut holds: a digit, or what Colon accepts. Keep it in step with those two.
    private static Regex? cutNeeds;
    private static Regex CutNeeds() => cutNeeds ??= new(@"[0-9:=]|\s(?:is|adalah|ialah|yaitu)\s", Opt | Built);

    /// A chat message as the Notifier may show it. Poll and note cards are JSON, not text, and stay as they are.
    public static string Message(string? content) =>
        IPop.Application.Chat.ChatPreviewText.IsCard(content) ? content! : Body(content);
}
