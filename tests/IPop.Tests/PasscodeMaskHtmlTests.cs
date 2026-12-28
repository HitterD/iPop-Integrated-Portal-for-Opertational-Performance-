using System.Diagnostics;
using IPop.Application.Notifications;
using Xunit;

namespace IPop.Tests;

/// Values the markup rules let through (found by Mail during PR #332): invisible characters inside the name, definition lists,
/// a name above its value without ":", and the text of title and alt.
public class PasscodeMaskHtmlTests
{
    [Theory]
    [InlineData("pass&shy;code: 483920", "pass&shy;code hidden")]
    [InlineData("<p>pass\u00ADcode: 483920</p>", "<p>pass\u00ADcode hidden</p>")]
    [InlineData("<p>pass\u200Bword: aB3xY9 ok</p>", "<p>pass\u200Bword hidden ok</p>")]
    [InlineData("<p>P&#8203;IN: 4821</p>", "<p>P&#8203;IN hidden</p>")]
    [InlineData("<p>OTP&#xFEFF;: 48&zwj;21&zwnj;93</p>", "<p>OTP&#xFEFF; hidden&zwj;&zwnj;</p>")]
    [InlineData("<p>kata\u2060 sandi: rahasia</p>", "<p>kata\u2060 sandi hidden</p>")]
    public void Invisible_characters_do_not_split_a_name_or_a_value(string html, string expected) => Assert.Equal(expected, PasscodeMask.Html(html));

    [Theory]
    [InlineData("<dl><dt>PIN</dt><dd>4821</dd></dl>", "<dl><dt>PIN</dt><dd> hidden</dd></dl>")]
    [InlineData("<dl>\n<dt>User</dt>\n<dd>mia</dd>\n<dt><b>Password</b></dt>\n<dd>Santos2026</dd>\n</dl>", "<dl>\n<dt>User</dt>\n<dd>mia</dd>\n<dt><b>Password</b></dt>\n<dd> hidden</dd>\n</dl>")]
    [InlineData("<dl><div><dt>Kata sandi:</dt><dd><p>rahasia</p></dd></div></dl>", "<dl><div><dt>Kata sandi hidden</dt><dd><p></p></dd></div></dl>")]
    public void Definition_lists_read_like_a_table_row(string html, string expected) => Assert.Equal(expected, PasscodeMask.Html(html));

    [Theory]
    [InlineData("<p>PIN</p><p>4821</p>", "<p>PIN</p><p> hidden</p>")]
    [InlineData("<div><b>Your PIN</b></div><div>&nbsp;</div><div>4821</div>", "<div><b>Your PIN</b></div><div>&nbsp;</div><div> hidden</div>")]
    [InlineData("<h2>Kode OTP Anda</h2><p><b>483 920</b></p><p>Berlaku 5 menit</p>", "<h2>Kode OTP hidden</h2><p><b></b></p><p>Berlaku 5 menit</p>")]
    [InlineData("Password baru<br>Santos2026<br>Salam", "Password hidden<br><br>Salam")]
    [InlineData("<ul><li>Password</li><li>aB3xY9</li></ul>", "<ul><li>Password</li><li> hidden</li></ul>")]
    [InlineData("<tr><td><p>PIN</p></td><td><p>4821</p></td></tr>", "<tr><td><p>PIN</p></td><td><p> hidden</p></td></tr>")]
    [InlineData("<tr><td><p>Password</p></td><td><p>rahasia</p></td></tr>", "<tr><td><p>Password</p></td><td><p> hidden</p></td></tr>")]   // as Word writes a table
    public void A_value_alone_under_its_name(string html, string expected) => Assert.Equal(expected, PasscodeMask.Html(html));

    [Theory]
    [InlineData("<p title=\"PIN: 4821\">Halo</p>", "<p title=\"PIN hidden\">Halo</p>")]
    [InlineData("<img src=\"x.png\" ALT = 'Password: aB3xY9'>", "<img src=\"x.png\" ALT = 'Password hidden'>")]
    [InlineData("<img alt=\"R&amp;D pass&shy;code: 483920 &quot;ok&quot;\">", "<img alt=\"R&amp;D pass&shy;code hidden &quot;ok&quot;\">")]
    [InlineData("<a title=PIN:4821 href=x>y</a>", "<a title=\"PIN hidden\" href=x>y</a>")]     // unquoted, "hidden" would be an attribute of its own
    [InlineData("<a title=\"https://z.us/j/1?pwd=aB3\">y</a>", "<a title=\"https://z.us/j/1?pwd=hidden\">y</a>")]
    public void Title_and_alt_are_text_too(string html, string expected) => Assert.Equal(expected, PasscodeMask.Html(html));

    /// Review of #340: "title=" inside another value got quotes of its own, and what followed became a live attribute.
    [Theory]
    [InlineData("<a class=\"a title=PIN:4821 onmouseover=alert(1) b\">x</a>")]
    [InlineData("<a href=\"https://x.test/ title=PIN:4821 onmouseover=alert(1) b\">x</a>")]
    [InlineData("<a style=\"color:red; title=PIN:4821 onmouseover=alert(1) b\">x</a>")]
    [InlineData("<img src=\"a.png alt=PIN:4821 onerror=alert(1) b\">")]
    [InlineData("<a class='a title=\"PIN: 4821\" b'>x</a>")]
    [InlineData("<a class=a/title=PIN:4821 b>x</a>")]
    [InlineData("<a class = \"a title=PIN:4821 onmouseover=alert(1)\">x</a>")]
    [InlineData("<a x=1 =title=PIN:4821>x</a>")]
    [InlineData("<style>a[title=PIN:4821 b]{}</style>")]
    public void Title_inside_another_attribute_is_left_alone(string html) => Assert.Equal(html, PasscodeMask.Html(html));

    /// The new text never holds the quote it stands in.
    [Theory]
    [InlineData("<p title=\"<b title=PIN:4821 onmouseover=alert(1) x>\">y</p>", "<p title=\"<b title=&quot;PIN hidden&quot; onmouseover=alert(1) x>\">y</p>")]
    [InlineData("<a title=PIN:4821;a\"b\" onclick=x>y</a>", "<a title=\"PIN hidden;a&quot;b&quot;\" onclick=x>y</a>")]
    [InlineData("<a class=\"b\"title='PIN: 4821'alt=\"OTP: 771204\"/>", "<a class=\"b\"title='PIN hidden'alt=\"OTP hidden\"/>")]
    public void A_masked_title_stays_inside_its_quotes(string html, string expected) => Assert.Equal(expected, PasscodeMask.Html(html));

    /// Known cost of the rule: a word with digits alone under "Password" looks just like a value.
    [Theory]
    [InlineData("Office365")]
    [InlineData("Windows11")]
    [InlineData("ISO27001")]
    public void A_product_name_alone_under_Password_is_hidden_too(string word) =>
        Assert.Equal("<p>Password</p><p> hidden</p>", PasscodeMask.Html($"<p>Password</p><p>{word}</p>"));

    [Theory]
    [InlineData("<p>Kopi\u00ADsusu 4821 \U0001F468\u200D\U0001F469\u200D\U0001F467</p>")]
    [InlineData("<dl><dt>Password policy</dt><dd>Minimal 8 karakter</dd><dt>Lantai</dt><dd>4821</dd></dl>")]
    [InlineData("<p>PIN</p><p>Datang ke ICT lantai 2</p>")]
    [InlineData("<p>Password</p><p>24/12/2026</p>")]
    [InlineData("<p>Password</p><p>Windows 11 minta kata sandi baru</p>")]
    [InlineData("<p>Password</p><p>081234567890</p>")]
    [InlineData("<p>OTP</p><p>Rp1.250.000</p>")]
    [InlineData("<p>Reset password tiket</p><p>102938</p>")]
    [InlineData("<p>Tolong tempel pin</p><p>4821 lembar</p>")]
    [InlineData("<h3>Lupa password</h3><p>COVID-19</p>")]
    [InlineData("<p>Kapasitas</p><p>4821</p>")]
    [InlineData("<img alt=\"Foto 4821 & kopi\" title='Lantai: 4821' src=\"a.png\">")]
    [InlineData("<p data-title=\"PIN: 4821\" class=\"title\">Halo</p>")]
    public void Ordinary_markup_stays(string html) => Assert.Equal(html, PasscodeMask.Html(html));

    // ── Every text: digits stuck to the name, and "pass word" as stored before #332 ──

    [Theory]
    [InlineData("PIN4821", "PIN hidden")]
    [InlineData("Passcode483920, jam 10", "Passcode hidden, jam 10")]
    [InlineData("Pakai password123456 ya", "Pakai password hidden ya")]
    [InlineData("OTP483 920.", "OTP hidden.")]
    [InlineData("Rapat, pass word: rahasia", "Rapat, pass word hidden")]
    [InlineData("pass word: rahasia Salam", "pass word hidden Salam")]
    [InlineData("pass code: rahasia", "pass code hidden")]
    [InlineData("pass code: 483920 Salam", "pass code hidden Salam")]
    public void Glued_digits_and_split_names(string text, string expected)
    {
        Assert.Equal(expected, PasscodeMask.Body(text));
        Assert.Equal(expected, PasscodeMask.Title(text));
        Assert.Equal(expected, PasscodeMask.Html(text));
    }

    [Theory]
    [InlineData("Tiket PIN4821 selesai")]
    [InlineData("Kode produk PIN4821 dan part OTP2026")]
    [InlineData("SKU PIN4821, PIN4822 dan PIN4823")]
    [InlineData("PIN4821-A, PIN4821B, SPIN4821, PIN-4821A")]
    [InlineData("password2026.xlsx")]
    [InlineData("OTP20261228001, PIN12, pin4x4")]
    [InlineData("281026-ORD-0012 dan INV4821")]
    [InlineData("https://x.test/PIN4821")]
    [InlineData("Tolong pass code review: done")]
    [InlineData("pass word document ke Budi")]
    public void Codes_and_ordinary_words_stay(string text)
    {
        Assert.Equal(text, PasscodeMask.Body(text));
        Assert.Equal(text, PasscodeMask.Title(text));
        Assert.Equal(text, PasscodeMask.Html(text));
    }

    [Theory]
    [InlineData("PIN4821")]
    [InlineData("PIN4821 ")]
    [InlineData("pass word ")]
    [InlineData("tiket PIN")]
    [InlineData("&shy;")]
    [InlineData("\u200B")]
    [InlineData("pass&shy;code: ")]
    [InlineData("<dt>PIN<dd>")]
    [InlineData("<dd>")]
    [InlineData("<p>PIN</p>")]
    [InlineData("<p>PIN</p><p>4821 </p>")]
    [InlineData("<p>your kode password baru saya</p>")]
    [InlineData("<br>password\u00A0*")]
    [InlineData("<p title=\"PIN: 4821\">")]
    [InlineData("<p title='")]
    [InlineData("<p title=\"<a title='<b title=")]
    [InlineData(" title=")]
    [InlineData("<a title ")]
    [InlineData("x=\"title=PIN:4821 \" ")]
    [InlineData("title=PIN:4821 ")]
    [InlineData("SKU PIN4821, PIN4822, ")]
    public void Hostile_markup_is_quick(string piece)
    {
        foreach (var size in new[] { 4_000, 20_000, 100_000 })
            foreach (var (start, end) in new[] { ("", ""), ("<p title=\"", "\">"), ("<p ", ">") })
            {
                var html = start + string.Concat(Enumerable.Repeat(piece, size / piece.Length + 1)) + end;
                var watch = Stopwatch.StartNew();
                PasscodeMask.Html(html);
                PasscodeMask.Body(html);
                PasscodeMask.Title(html);
                var limit = size > 20_000 ? LoadTest.Limit : TimeSpan.FromSeconds(2);
                Assert.True(watch.Elapsed < limit, $"{size} {start}{piece}: {watch.Elapsed}");
            }
    }
}
