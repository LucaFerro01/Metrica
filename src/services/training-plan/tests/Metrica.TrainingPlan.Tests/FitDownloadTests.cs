using System.Text;
using System.Text.RegularExpressions;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Nome del file scaricato (RFC 6266): mai testo dell'utente grezzo in un'intestazione. <c>filename</c> e' ASCII sicuro, <c>filename*</c> porta il nome
/// Unicode ripulito con la codifica percentuale; niente separatori di percorso, virgolette, CR, LF, punto e virgola, lunghezza limitata.
/// </summary>
[Trait("Area", "FitExport")]
public sealed partial class FitDownloadTests
{
    [GeneratedRegex("""^attachment; filename="([A-Za-z0-9._-]{5,80})"; filename\*=UTF-8''([A-Za-z0-9%._-]+)$""")]
    private static partial Regex HeaderShape();

    private static (string Ascii, string Unicode) Parse(string header)
    {
        Assert.All(header, c => Assert.InRange(c, ' ', '~'));   // solo ASCII stampabile: nessun CR, LF o controllo
        var match = HeaderShape().Match(header);
        Assert.True(match.Success, $"forma dell'intestazione inattesa: {header}");
        return (match.Groups[1].Value, Uri.UnescapeDataString(match.Groups[2].Value));
    }

    public static TheoryData<string?> HostileNames() => new()
    {
        "../../etc/passwd",
        @"..\..\windows\system32",
        @"C:\temp\file",
        "a\"b'c;d",
        "a\r\nSet-Cookie: x=1\r\n\r\n<script>",
        "tab\tnul\0end",
        "\u65e5\u672c\u8a9e\u306e\u30bf\u30a4\u30c8\u30eb",
        "caf\u00e9 \u00fcber \u00e8",
        "\u202Eexe.tif",                    // override della direzione del testo
        new string('x', 500),
        new string('\u00e8', 500),
        "",
        "   ",
        "...",
        "%00%0d%0a",
        "con",
        "NUL",
        "Lpt1",
        null,
    };

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void TheHeader_IsAlwaysAsciiSafe_AndTheNameIsBounded(string? name)
    {
        var (ascii, unicode) = Parse(FitDownload.ContentDisposition(name!, null));

        Assert.EndsWith(".fit", ascii, StringComparison.Ordinal);
        Assert.EndsWith(".fit", unicode, StringComparison.Ordinal);
        Assert.DoesNotContain("..", ascii, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"^[.\-_]", ascii);
        Assert.True(unicode.EnumerateRunes().Count() <= 60, "nome Unicode troppo lungo");
        foreach (var c in unicode)
        {
            Assert.False(char.IsControl(c) || c is '/' or '\\' or '"' or '\'' or ';' or ':' or '%' or '\u202E', $"carattere pericoloso U+{(int)c:X4}");
        }

        // niente nomi riservati di Windows con l'estensione
        Assert.DoesNotMatch(@"(?i)^(con|prn|aux|nul|com[1-9]|lpt[1-9])\.fit$", ascii);
        Assert.DoesNotMatch(@"(?i)^(con|prn|aux|nul|com[1-9]|lpt[1-9])\.fit$", unicode);
    }

    [Theory]
    [InlineData("../../etc/passwd", "etc-passwd.fit")]
    [InlineData("a\"b'c;d", "a-b-c-d.fit")]
    [InlineData("Ripetute 5x3", "Ripetute-5x3.fit")]
    [InlineData("caf\u00e9 \u00fcber", "cafe-uber.fit")]
    [InlineData("\u65e5\u672c\u8a9e", "workout.fit")]
    [InlineData("", "workout.fit")]
    [InlineData("...", "workout.fit")]
    [InlineData("con", "workout-con.fit")]
    [InlineData("a\r\nb", "a-b.fit")]
    public void TheAsciiName_IsTransliterated_OrFallsBackToWorkout(string name, string expected)
    {
        Assert.Equal(expected, Parse(FitDownload.ContentDisposition(name, null)).Ascii);
    }

    [Fact]
    public void TheUnicodeName_KeepsTheLettersOfTheUser_PercentEncoded()
    {
        var header = FitDownload.ContentDisposition("Corsa \u00e8 bella", null);

        Assert.Contains("filename*=UTF-8''Corsa-%C3%A8-bella.fit", header, StringComparison.Ordinal);
        Assert.Equal("Corsa-\u00e8-bella.fit", Parse(header).Unicode);
    }

    [Fact]
    public void ASegmentSuffix_IsAppendedBeforeTheExtension_AndNeverTruncated()
    {
        var header = FitDownload.ContentDisposition(new string('y', 500), "-2-ride");

        var (ascii, unicode) = Parse(header);
        Assert.EndsWith("-2-ride.fit", ascii, StringComparison.Ordinal);
        Assert.EndsWith("-2-ride.fit", unicode, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLongestPossibleName_StaysWithinTheHeaderShape()
    {
        var header = FitDownload.ContentDisposition(new string('\u65e5', 10_000), "-3-swim");

        Assert.True(header.Length < 700, "intestazione troppo lunga");
        Parse(header);
        Assert.Equal(header, Encoding.ASCII.GetString(Encoding.ASCII.GetBytes(header)));
    }
}
