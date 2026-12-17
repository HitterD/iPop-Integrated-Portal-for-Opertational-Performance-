using System.Security.Cryptography;
using System.Text;

namespace IPop.Tests;

/// A stable user id per test NIK: the Mail client compares people by user id, but these tests (and their
/// expectations) are written with readable NIK-style names.
internal static class MailIds
{
    public static Guid Of(string nik) => new(MD5.HashData(Encoding.UTF8.GetBytes("mail-test:" + nik.ToUpperInvariant())));

    /// What the client sends for a person: the user id as a string.
    public static string Key(string nik) => Of(nik).ToString();
}
