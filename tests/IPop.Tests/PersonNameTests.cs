using Xunit;
using IPop.Application;

namespace IPop.Tests;

public class PersonNameTests
{
    [Theory]
    [InlineData("GO SONNY GOZALI", "Go Sonny Gozali")]
    [InlineData("M. KHUBAN MUSAFA", "M. Khuban Musafa")]
    [InlineData("ACHMAD HALIM KD", "Achmad Halim KD")]
    [InlineData("SITI-AISYAH  PUTRI", "Siti-Aisyah Putri")]
    [InlineData("Bagas Arif", "Bagas Arif")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void Display_title_cases_capitals_only(string? raw, string expected) =>
        Assert.Equal(expected, PersonName.Display(raw));

    [Theory]
    [InlineData("GO SONNY GOZALI", "Go Sonny")]
    [InlineData("M. KHUBAN MUSAFA", "Khuban Musafa")]
    [InlineData("MOH. ADI", "Adi")]
    [InlineData("R. AKHMAD KUSUMO YUDO", "Akhmad Kusumo")]
    [InlineData("MUHAMMAD AHZA NUUR WAHYU", "Muhammad Ahza")]
    [InlineData("Beny", "Beny")]
    [InlineData("M.", "M.")]
    [InlineData(null, "")]
    public void Short_is_first_two_words_after_prefix(string? raw, string expected) =>
        Assert.Equal(expected, PersonName.Short(raw));

    [Theory]
    [InlineData("A. MUIN SYAHPUTRA", "Muin")]
    [InlineData("A MUIN SYAHPUTRA", "Muin")]          // an initial typed without its dot
    [InlineData("M. R. HIDAYAT", "Hidayat")]
    [InlineData("M.R. HIDAYAT", "Hidayat")]
    [InlineData("M.RIZKY PRATAMA", "M.Rizky")]        // the name is glued to the initial
    [InlineData("MOH. ADI", "Adi")]
    [InlineData("A. MU'IN SYAHPUTRA", "Mu'in")]
    [InlineData("'IZZUDDIN AL FARUQ", "'Izzuddin")]  // the apostrophe is how the name is spelled
    [InlineData("' AHMAD FAUZI", "Ahmad")]           // a stray mark on its own is not a name
    [InlineData("Beny", "Beny")]
    [InlineData("A. M.", "A. M.")]                   // only initials: better whole than one letter
    [InlineData("YUDI PRASETYO", "Yudi")]          // HRIS capitals read as a name
    [InlineData("KD ACHMAD HALIM", "KD")]           // a two-letter word is a name
    [InlineData("A. SITI-AISYAH", "Siti-Aisyah")]
    [InlineData("O'NEIL", "O'Neil")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void First_is_the_first_word_that_is_a_name(string? raw, string expected) =>
        Assert.Equal(expected, PersonName.First(raw));
}
