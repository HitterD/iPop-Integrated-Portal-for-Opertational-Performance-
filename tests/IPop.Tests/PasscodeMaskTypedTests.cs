using IPop.Application.Notifications;
using Xunit;

namespace IPop.Tests;

/// Audit 2026-12-23, S4: the whole table, then what must stay readable.
public class PasscodeMaskTypedTests
{
    private const string Zoom = "https://us02web.zoom.us/j/98765432100?pwd=";

    [Theory]
    // The table, forms that were already hidden:
    [InlineData("Passcode: 123456", "Passcode hidden")]
    [InlineData("Passcode : 123456", "Passcode hidden")]
    [InlineData("Passcode:\n123456", "Passcode hidden")]
    [InlineData("Meeting ID : 987 654 321\nPasscode : 123456", "Meeting ID : 987 654 321\nPasscode hidden")]
    [InlineData("passcodenya 123 456", "passcode hidden")]
    [InlineData("Passcode: 1234", "Passcode hidden")]
    [InlineData("Passcode: 12345", "Passcode hidden")]
    // and those that got through:
    [InlineData("passcode nya adalah 123456", "passcode hidden")]
    [InlineData("Passcode rapat: 123456", "Passcode hidden")]
    [InlineData("Passcode Zoom: 123456", "Passcode hidden")]
    [InlineData("Kode sandi: 123456", "Kode sandi hidden")]
    [InlineData("Kode akses: 123456", "Kode akses hidden")]
    [InlineData("Sandi: 123456", "Sandi hidden")]
    [InlineData("PIN: 123456", "PIN hidden")]
    [InlineData("pwd: 123456", "pwd hidden")]
    [InlineData("pass: 123456", "pass hidden")]
    [InlineData("Passcode: aB3xY9", "Passcode hidden")]
    [InlineData("Password: Santos2026!", "Password hidden!")]
    [InlineData("Passcode: 12345678", "Passcode hidden")]
    [InlineData("Passcode: 1 2 3 4 5 6", "Passcode hidden")]
    [InlineData("Passcode: 12 34 56", "Passcode hidden")]
    [InlineData(Zoom + "aB3xY9kLm.1", Zoom + "hidden")]
    // OTP and the same shapes inside a sentence:
    [InlineData("OTP: 8842", "OTP hidden")]
    [InlineData("kode OTP anda 884213, jangan dibagikan", "kode OTP hidden, jangan dibagikan")]
    [InlineData("kode verifikasi: 8842 ya", "kode verifikasi hidden ya")]
    [InlineData("PIN ATM saya: 4821 ok", "PIN hidden ok")]
    [InlineData("password wifi kantor=tamu1234 silakan", "password hidden silakan")]
    [InlineData("kata sandi server = Rahasia-9981 mohon diganti", "kata sandi hidden mohon diganti")]
    [InlineData("password is aB3xY9 for now", "password hidden for now")]
    [InlineData("*Password:* `aB3xY9`", "Password hidden")]
    [InlineData("Password: rahasia\nMeeting jam 10:00", "Password hidden\nMeeting jam 10:00")]
    [InlineData("@Sari Karawang Password (server): Santos2026", "@Sari Karawang Password hidden")]
    [InlineData("Join " + Zoom + "abc&uname=Budi now", "Join " + Zoom + "hidden&uname=Budi now")]
    [InlineData("https://ipop.test/go?u=https%3A%2F%2Fzoom.us%2Fj%2F1%3Fpwd%3DaB3x", "https://ipop.test/go?u=https%3A%2F%2Fzoom.us%2Fj%2F1%3Fpwd%3Dhidden")]
    [InlineData("https://teams.test/join?passcode=Xy12Zz", "https://teams.test/join?passcode=hidden")]
    // No ":", as in a table row that became one line:
    [InlineData("Username mia Password Santos2026 Tiket 102938", "Username mia Password hidden Tiket 102938")]
    [InlineData("password baru aB3xY9 ya", "password hidden ya")]
    // Cut by a preview:
    [InlineData("Password server: San…", "Password hidden…")]
    [InlineData("Kode akses: 4", "Kode akses hidden")]
    public void Hidden(string text, string expected) => Assert.Equal(expected, PasscodeMask.Body(text));

    [Theory]
    [InlineData("Tiket 123456 sudah selesai")]
    [InlineData("No. tiket: 2026-00123")]
    [InlineData("Reset password tiket 102938")]
    [InlineData("Reset password tiket: 102938")]
    [InlineData("Password reset untuk tiket #102938 selesai")]
    [InlineData("Rapat 24/12/2026 10:00 di Kalosi")]
    [InlineData("Password berlaku sampai 24/12/2026")]
    [InlineData("Password berlaku sampai: 2026-12-24")]
    [InlineData("PIN: 24-12-2026 terakhir diganti")]
    [InlineData("Total: Rp 1.250.000 untuk 3 PO")]
    [InlineData("Invoice 123456 Rp125.000")]
    [InlineData("Biaya reset PIN: Rp50.000 per kartu")]
    [InlineData("Telp: 081234567890")]
    [InlineData("Lupa password? Hubungi 0215551234")]
    [InlineData("Lupa PIN: 081234567890 (ICT)")]
    [InlineData("Pin lokasi: 0215551234")]
    [InlineData("Meeting ID: 987 654 321")]
    [InlineData("Password changed by 120 people")]
    [InlineData("Password: wajib 8 karakter")]
    [InlineData("Password 2FA aktif")]
    [InlineData("Password 24/12/2026 diganti")]
    [InlineData("Password #102938 selesai")]
    [InlineData("Password: minimal 8 karakter")]
    [InlineData("Password expired 2026-12-24")]
    [InlineData("Sandi: ok, besok jam 10")]
    [InlineData("Sandi Pratama: 5000 pcs siap kirim")]
    [InlineData("shipping: 123456, compass: 123456")]
    [InlineData("Tolong pin 3 pesan ini")]
    [InlineData("Passcode dikirim jam 10:30 ke 25 orang")]
    [InlineData("https://ipop.test/news?p=123456&page=2")]
    public void Left_alone(string text) => Assert.Equal(text, PasscodeMask.Body(text));

    [Theory]
    [InlineData("Undangan: Zoom, passcode rapat: 123456", "Undangan: Zoom, passcode hidden")]
    [InlineData("Budi Password: 2026 · Tim IT", "Budi Password hidden · Tim IT")]
    [InlineData("New passcode: 2026", "New passcode: 2026")]
    [InlineData("New passcode: Password: Workshop", "New passcode: Password: Workshop")]
    [InlineData("Sandi Pratama · 12 new messages", "Sandi Pratama · 12 new messages")]
    public void Titles(string text, string expected) => Assert.Equal(expected, PasscodeMask.Title(text));

    [Theory]
    [InlineData("[poll]{\"Question\":\"PIN: 123456?\",\"Options\":[\"a\"]}")]
    [InlineData("[forwarded] [poll]{\"Question\":\"PIN: 123456?\"}")]
    [InlineData("[note]{\"title\":\"Password: aB3xY9\"}")]
    public void Poll_and_note_cards_stay_whole(string card) => Assert.Equal(card, PasscodeMask.Message(card));

    [Theory]
    [InlineData("[IT] PIN: 4821", "[IT] PIN hidden")]
    [InlineData("[forwarded] Password: aB3xY9", "[forwarded] Password hidden")]
    [InlineData("{server} Password: aB3xY9", "{server} Password hidden")]
    [InlineData("Password: aB3xY9", "Password hidden")]
    [InlineData(null, "")]
    public void Any_other_message_is_text(string? text, string expected) => Assert.Equal(expected, PasscodeMask.Message(text));

    // ── Gaps found in the review of #285 ──

    private const string Budi = "@[Budi Santoso](u:12345678-1234-1234-1234-123456789012)";

    /// Someone mentioned between the name and the value, as shown and as stored in chat (what the Notifier's message list gets).
    [Theory]
    [InlineData("passcode {0} 483920", "passcode hidden")]
    [InlineData("password {0}: Santos2026", "password hidden")]
    [InlineData("OTP {0} 771204", "OTP hidden")]
    [InlineData("OTP {0} 771204 ya", "OTP hidden ya")]
    [InlineData("PIN {0}\n4821", "PIN hidden")]
    [InlineData("passcode zoom {0} 483 920", "passcode hidden")]
    [InlineData("passcode untuk {0} adalah 483920", "passcode hidden")]
    [InlineData("password wifi buat {0}, @Sari: Santos2026", "password hidden")]
    [InlineData("password {0} Santos2026 ya", "password hidden ya")]
    [InlineData("password {0}: rahasia", "password hidden")]
    [InlineData("password {0}: rahasia ya", "password hidden ya")]
    [InlineData("password {0} is 4839", "password hidden")]
    [InlineData("passcode: {0} 483920", "passcode hidden")]
    [InlineData("password: {0} Santos2026", "password hidden")]
    [InlineData("passcode {0} 483…", "passcode hidden…")]
    public void A_mention_does_not_let_the_value_through(string text, string expected)
    {
        foreach (var who in new[] { "@Budi Santoso", "@budi", "@M. Budi Santoso-Putra", Budi })
            Assert.Equal(expected, PasscodeMask.Body(string.Format(text, who)));
    }

    [Theory]
    [InlineData("password:\nrahasia\nthanks", "password hidden\nthanks")]
    [InlineData("password:\r\n\r\nrahasia\r\nthanks", "password hidden\r\nthanks")]
    [InlineData("password: rahasia ya", "password hidden ya")]
    [InlineData("Password wifi: kopisusu untuk lantai 2", "Password hidden untuk lantai 2")]
    [InlineData("kata sandi = rahasia, jangan dibagikan", "kata sandi hidden jangan dibagikan")]
    [InlineData("password: " + Budi + " rahasia", "password hidden")]
    public void Letters_with_more_text_after_them(string text, string expected) => Assert.Equal(expected, PasscodeMask.Body(text));

    [Theory]
    [InlineData("<p>password:<br>rahasia<br>thanks</p>", "<p>password hidden<br><br>thanks</p>")]
    [InlineData("<p>OTP <b>@Budi Santoso</b> 771204</p>", "<p>OTP hidden<b></b></p>")]
    public void The_same_in_markup(string html, string expected) => Assert.Equal(expected, PasscodeMask.Html(html));

    [Theory]
    [InlineData("Wifi password: rahasia", "Wifi password hidden")]
    [InlineData("Wifi password: rahasia · 12 new messages", "Wifi password hidden · 12 new messages")]
    [InlineData("Mention in Wifi password: rahasia", "Mention in Wifi password hidden")]
    [InlineData("Wifi password: ra…", "Wifi password hidden…")]
    [InlineData("OTP @Budi Santoso 771204", "OTP hidden")]
    public void Titles_hide_letters_too(string text, string expected) => Assert.Equal(expected, PasscodeMask.Title(text));

    [Theory]
    [InlineData("password @Budi Santoso tiket 102938")]
    [InlineData("Reset password " + Budi + " tiket 102938 selesai")]
    [InlineData("password " + Budi + " sudah diganti")]
    [InlineData("password: " + Budi + " tolong cek")]
    [InlineData("password: @[Budi](u:12345678-1234-1234-1234-123456789012)\ntolong cek")]
    [InlineData("password @[Budi](u:12345678-1234-1234-1234-123456789012) sudah diganti")]
    [InlineData("@Budi Santoso tolong reset password tiket 102938")]
    [InlineData("Lupa password: hubungi ICT di lantai 2")]
    [InlineData("Lupa password:\nHubungi ICT")]
    [InlineData("Password: sudah diganti kemarin")]
    [InlineData("Ganti password:\n\nTerima kasih,\nBudi")]
    [InlineData("Password policy: gunakan huruf besar")]
    [InlineData("OTP @Budi Santoso sudah dikirim ke 25 orang")]
    public void Ordinary_sentences_stay(string text)
    {
        Assert.Equal(text, PasscodeMask.Body(text));
        Assert.Equal(text, PasscodeMask.Title(text));
        Assert.Equal(text, PasscodeMask.Html(text));
    }

    /// Unclear, so hidden: either could be the value itself.
    [Theory]
    [InlineData("tolong reset password: nanti", "tolong reset password hidden")]
    [InlineData("Pin 2026", "Pin hidden")]
    public void When_in_doubt_it_is_hidden(string text, string expected) => Assert.Equal(expected, PasscodeMask.Body(text));

    [Theory]
    [InlineData("password @a b c d e ")]
    [InlineData("password @a, @b ")]
    [InlineData("password @")]
    [InlineData("OTP @Budi Santoso ")]
    [InlineData("password baru untuk @Budi Santoso adalah ")]
    [InlineData("password: " + Budi + " ")]
    [InlineData("password " + Budi)]
    [InlineData("password @[")]
    [InlineData("password:\n")]
    [InlineData("password: aaaa/")]
    [InlineData("password:\n@a b c d e f")]
    [InlineData("@a ")]
    [InlineData("@[a](u")]
    [InlineData("a, ")]
    public void Hostile_mentions_and_lines_are_quick(string piece)
    {
        foreach (var size in new[] { 4_000, 20_000, 100_000 })
            foreach (var start in new[] { "", "password @", "password " })
            {
                var text = start + string.Concat(Enumerable.Repeat(piece, size / piece.Length + 1));
                foreach (var (name, run) in new (string, Func<string?, string>)[] { ("body", PasscodeMask.Body), ("html", PasscodeMask.Html), ("title", PasscodeMask.Title) })
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    run(text);
                    var limit = size > 20_000 ? LoadTest.Limit : TimeSpan.FromSeconds(2);
                    Assert.True(watch.Elapsed < limit, $"{name} {size} {start}{piece}: {watch.Elapsed}");
                }
            }
    }

    [Fact]
    public void A_long_hostile_text_is_quick()
    {
        var text = string.Concat(Enumerable.Repeat("password a b ( * ", 240)) + string.Concat(Enumerable.Repeat("1 ", 200));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) PasscodeMask.Body(text);
        Assert.True(watch.Elapsed < LoadTest.Limit, watch.Elapsed.ToString());
    }
}
