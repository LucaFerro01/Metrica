using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Metrica.TrainingPlan.Core.Tests;

public sealed partial class IcsWriterTests
{
    private const string Product = "-//Metrica//Training Plan//IT";

    private static readonly string[] ExpectedEventProperties =
        ["UID", "DTSTAMP", "DTSTART", "DTEND", "SUMMARY", "DESCRIPTION", "TRANSP"];

    private static IcsEvent Ev(string id, string title = "Fondo lento", int day = 10, string? notes = null) =>
        new(id, new DateOnly(2026, 3, day), title, Notes: notes);

    private static IcsComponent Read(params IcsEvent[] events) => IcsTestReader.Parse(IcsWriter.Write(events, Product));

    private static string Summary(IcsComponent ev) =>
        IcsTestReader.Unescape(ev.Properties.Single(p => p.Name == "SUMMARY").RawValue);

    private static string Description(IcsComponent ev) =>
        IcsTestReader.Unescape(ev.Properties.Single(p => p.Name == "DESCRIPTION").RawValue);

    private static void AssertStructure(IcsComponent cal, int expectedEvents)
    {
        Assert.Equal("VCALENDAR", cal.Name);
        Assert.Equal(["VERSION", "PRODID", "CALSCALE", "METHOD"], cal.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(expectedEvents, cal.Children.Count);
        foreach (var ev in cal.Children)
        {
            Assert.Equal("VEVENT", ev.Name);
            Assert.Empty(ev.Children);
            Assert.Equal(ExpectedEventProperties.Order(StringComparer.Ordinal), ev.Properties.Select(p => p.Name).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Header_HasMandatoryCalendarProperties_Utf8WithoutBom_Crlf()
    {
        var bytes = IcsWriter.Write([Ev("a")], Product);
        var text = new UTF8Encoding(false, true).GetString(bytes);

        Assert.StartsWith("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:" + Product + "\r\nCALSCALE:GREGORIAN\r\nMETHOD:PUBLISH\r\n", text);
        Assert.EndsWith("END:VEVENT\r\nEND:VCALENDAR\r\n", text);
        AssertStructure(IcsTestReader.Parse(bytes), 1);
    }

    [Fact]
    public void Event_IsAllDay_WithDataDerivedStampAndNextDayEnd()
    {
        var ev = Read(new IcsEvent("w1", new DateOnly(2026, 12, 31), "Corsa")).Children.Single();
        string P(string n) => ev.Properties.Single(p => p.Name == n).RawValue;
        string Pp(string n) => ev.Properties.Single(p => p.Name == n).Params;

        Assert.Equal("VALUE=DATE", Pp("DTSTART"));
        Assert.Equal("20261231", P("DTSTART"));
        Assert.Equal("VALUE=DATE", Pp("DTEND"));
        Assert.Equal("20270101", P("DTEND"));
        Assert.Equal("20261231T000000Z", P("DTSTAMP"));
        Assert.Equal("TRANSPARENT", P("TRANSP"));
    }

    [Fact]
    public void NullOrEmptyEvents_GiveValidCalendarWithZeroEvents()
    {
        AssertStructure(IcsTestReader.Parse(IcsWriter.Write(null!, Product)), 0);
        AssertStructure(IcsTestReader.Parse(IcsWriter.Write([], Product)), 0);
    }

    [Fact]
    public void NullEventInList_IsRejected() =>
        Assert.Throws<ArgumentException>(() => IcsWriter.Write([Ev("a"), null!], Product));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a;b")]
    [InlineData("a,b")]
    [InlineData("a\\b")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("a\0b")]
    [InlineData("a\u007Fb")]
    [InlineData("caff\u00E8")]
    public void ProductId_InvalidIsRejected(string? productId) =>
        Assert.Throws<ArgumentException>(() => IcsWriter.Write([Ev("a")], productId!));

    [Fact]
    public void ProductId_LengthLimitIs60()
    {
        IcsWriter.Write([], new string('P', 60));
        Assert.Throws<ArgumentException>(() => IcsWriter.Write([], new string('P', 61)));
    }

    // ---- Iniezione ----

    public static TheoryData<string, string> HostileTitles => new()
    {
        { "Fondo\r\nATTENDEE:mailto:x", "Fondo\nATTENDEE:mailto:x" },
        { "Fondo\nEND:VEVENT\nBEGIN:VEVENT", "Fondo\nEND:VEVENT\nBEGIN:VEVENT" },
        { "Fondo\rEND:VCALENDAR", "Fondo\nEND:VCALENDAR" },
        { "Fondo;X-EVIL=1", "Fondo;X-EVIL=1" },
        { "Fondo:X-EVIL:1", "Fondo:X-EVIL:1" },
        { "\"Fondo\" \"lento\"", "\"Fondo\" \"lento\"" },
        { "a\0b\u007Fc\u2028d\u2029e\u0085f", "abcdef" },
        { "a\u202Eb\u2066c\u2069d\u200Be\u200Ff\uFEFFg\u202Ah", "abcdefgh" },
        { "a\u001Bb\u0001c", "abc" },
        { "a\tb", "a b" },
        { "a\uD800b", "a\uFFFDb" },
        { "a\uDC00", "a\uFFFD" },
        { "\uD83D", "\uFFFD" },
        { "\uD83D\uD83D\uDE00", "\uFFFD\uD83D\uDE00" },
    };

    [Theory]
    [MemberData(nameof(HostileTitles))]
    public void HostileTitle_DoesNotChangeStructure_AndIsSanitized(string title, string expected)
    {
        var cal = Read(Ev("e1", title), Ev("e2", "Secondo", 11));

        AssertStructure(cal, 2);
        Assert.Equal(expected, Summary(cal.Children[0]));
        Assert.Equal("Secondo", Summary(cal.Children[1]));
        Assert.DoesNotContain(cal.Children.SelectMany(c => c.Properties), p => p.Name is "ATTENDEE" or "X-EVIL" or "ORGANIZER");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\0\u0001\u0002")]
    [InlineData("\r\n\r\n")]
    [InlineData("\u202E\u200B\uFEFF")]
    public void EmptyOrControlOnlyTitle_UsesSafeDefault(string title) =>
        Assert.Equal("Allenamento", Summary(Read(Ev("a", title)).Children.Single()));

    [Fact]
    public void NullTitle_UsesSafeDefault() =>
        Assert.Equal("Allenamento", Summary(Read(Ev("a", null!)).Children.Single()));

    [Fact]
    public void HostileNotes_CannotInjectLines()
    {
        var cal = Read(Ev("a", "T", notes: "x\r\nATTENDEE:mailto:y\nEND:VEVENT\n;X-A=1,\\\0\u202E"));
        AssertStructure(cal, 1);
        Assert.EndsWith("Note: x\nATTENDEE:mailto:y\nEND:VEVENT\n;X-A=1,\\", Description(cal.Children.Single()));
    }

    [Fact]
    public void HostileId_NeverAppearsInUid()
    {
        var hostile = "x\r\nATTENDEE:mailto:y;z";
        var cal = Read(Ev(hostile));
        AssertStructure(cal, 1);
        var uid = cal.Children.Single().Properties.Single(p => p.Name == "UID").RawValue;
        Assert.Matches(UidRegex(), uid);
        Assert.DoesNotContain("ATTENDEE", uid);
    }

    // ---- Round trip ----

    [Theory]
    [InlineData("Fondo lento")]
    [InlineData("Ripetute; 6x1000, recupero 2'")]
    [InlineData("Percorso C:\\gare\\2026")]
    [InlineData("Caff\u00E8 perch\u00E9 \u00E0\u00E8\u00EC\u00F2\u00F9 \u20AC")]
    [InlineData("Corsa \U0001F3C3 e nuoto \U0001F3CA")]
    [InlineData("\\;,\\n")]
    public void BenignTitle_RoundTrips(string title) =>
        Assert.Equal(title, Summary(Read(Ev("a", title)).Children.Single()));

    // ---- Ripiegamento ----

    [Theory]
    [InlineData("\u00E8")] // 2 ottetti
    [InlineData("\u20AC")] // 3 ottetti
    [InlineData("\U0001F600")] // 4 ottetti
    [InlineData("a")]
    [InlineData(";")] // 2 ottetti dopo l'escape
    public void LongText_FoldsAtOctetBoundaries_NeverSplittingCharacters(string unit)
    {
        for (var prefix = 0; prefix <= 5; prefix++)
        {
            var title = new string('x', prefix) + string.Concat(Enumerable.Repeat(unit, 50));
            var bytes = IcsWriter.Write([Ev("a", title)], Product);
            var cal = IcsTestReader.Parse(bytes); // verifica <= 75 ottetti, UTF-8 rigoroso per riga, CRLF
            AssertStructure(cal, 1);
            Assert.Equal(title, Summary(cal.Children.Single()));
        }
    }

    [Fact]
    public void LongNotes_FoldWithLeadingSpaceCountedInLimit()
    {
        var notes = string.Concat(Enumerable.Repeat("\u00E8\u20AC\U0001F600", 600));
        var bytes = IcsWriter.Write([Ev("a", "T", notes: notes)], Product);
        var physical = IcsTestReader.PhysicalLines(bytes);
        Assert.Contains(physical, l => l.StartsWith(' '));
        Assert.All(physical, l => Assert.True(Encoding.UTF8.GetByteCount(l) <= 75));
        var cal = IcsTestReader.Parse(bytes);
        var d = Description(cal.Children.Single());
        Assert.StartsWith("Note: ", d);
        Assert.Equal(notes[..IcsWriter.MaxNotesLength], d["Note: ".Length..]);
    }

    // ---- Limiti ----

    [Fact]
    public void Title_IsTruncatedToLimit()
    {
        Assert.Equal(WorkoutLimits.MaxNameLength, IcsWriter.MaxTitleLength);
        var s = Summary(Read(Ev("a", new string('a', 500))).Children.Single());
        Assert.Equal(new string('a', IcsWriter.MaxTitleLength), s);
    }

    [Fact]
    public void Truncation_DoesNotSplitSurrogatePairs()
    {
        var title = new string('a', IcsWriter.MaxTitleLength - 1) + "\U0001F600" + "zzz";
        Assert.Equal(new string('a', IcsWriter.MaxTitleLength - 1), Summary(Read(Ev("a", title)).Children.Single()));
    }

    [Fact]
    public void Truncation_DoesNotSplitTextElements()
    {
        var title = new string('a', IcsWriter.MaxTitleLength - 1) + "e\u0301" + "zzz";
        Assert.Equal(new string('a', IcsWriter.MaxTitleLength - 1), Summary(Read(Ev("a", title)).Children.Single()));
    }

    [Fact]
    public void Notes_AreTruncatedToLimit()
    {
        var cal = Read(Ev("a", "T", notes: new string('n', 10_000)));
        var d = Description(cal.Children.Single());
        Assert.Equal("Note: " + new string('n', IcsWriter.MaxNotesLength), d);
    }

    [Fact]
    public void SanitizeText_RemovesAndTruncates()
    {
        Assert.Equal("ab", IcsWriter.SanitizeText("a\0b", 10));
        Assert.Equal("ab", IcsWriter.SanitizeText("abc", 2));
        Assert.Equal(string.Empty, IcsWriter.SanitizeText(null, 2));
        Assert.Equal("a\nb", IcsWriter.SanitizeText("a\r\nb", 10));
        Assert.Equal("a\nb", IcsWriter.SanitizeText("a\rb", 10));
    }

    // ---- UID, determinismo, ordine ----

    [Fact]
    public void Uid_IsStable_AndIndependentOfTitleAndDate()
    {
        static string Uid(IcsEvent e) =>
            IcsTestReader.Parse(IcsWriter.Write([e], Product)).Children.Single().Properties.Single(p => p.Name == "UID").RawValue;

        var a = Uid(Ev("workout-1", "Uno", 1));
        var b = Uid(Ev("workout-1", "Due", 20));
        var c = Uid(Ev("workout-2", "Uno", 1));

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.Matches(UidRegex(), a);
        Assert.DoesNotContain("workout", a);
        // SHA-256(UTF-8 "workout-1"), primi 16 ottetti: cambiare la derivazione romperebbe i calendari gia' importati.
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("workout-1"u8.ToArray()).AsSpan(0, 16)) + "@metrica", a);
    }

    [Fact]
    public void SameInput_GivesIdenticalBytes_AlsoWhenShuffled()
    {
        var events = Enumerable.Range(0, 40)
            .Select(i => new IcsEvent("id-" + (i % 13), new DateOnly(2026, 1 + i % 3, 1 + i % 5), "T" + i,
                (WorkoutSport)(i % 4), 3600 + i * 60, 10000 + i, 50 + i, i % 2 == 0 ? "n" + i : null))
            .ToList();
        var first = IcsWriter.Write(events, Product);
        Assert.Equal(first, IcsWriter.Write(events, Product));

        var rnd = new Random(1234);
        for (var k = 0; k < 20; k++)
        {
            var shuffled = events.OrderBy(_ => rnd.Next()).ToList();
            Assert.Equal(first, IcsWriter.Write(shuffled, Product));
        }
    }

    [Fact]
    public void Events_AreOrderedByDateThenId()
    {
        var cal = Read(Ev("b", "B", 5), Ev("z", "Z", 4), Ev("a", "A", 5), Ev("B", "Maiuscola", 5));
        Assert.Equal(["Z", "Maiuscola", "A", "B"], cal.Children.Select(Summary).ToArray());
    }

    [Fact]
    public void DuplicateIds_KeepBoth_WithDistinctDeterministicUids()
    {
        var events = new[] { Ev("dup", "Primo", 2), Ev("dup", "Secondo", 3), Ev("dup", "Terzo", 4), Ev("other") };
        var cal = Read(events);
        var uids = cal.Children.Select(c => c.Properties.Single(p => p.Name == "UID").RawValue).ToList();

        Assert.Equal(4, cal.Children.Count);
        Assert.Equal(4, uids.Distinct().Count());
        Assert.All(uids, u => Assert.Matches(UidRegex(), u));
        Assert.Equal(IcsWriter.Write(events, Product), IcsWriter.Write(events.Reverse().ToArray(), Product));

        // Il primo (in ordine) ha l'UID base: come se non ci fossero duplicati.
        var single = Read(Ev("dup", "Primo", 2)).Children.Single().Properties.Single(p => p.Name == "UID").RawValue;
        Assert.Equal(single, uids[0]);
    }

    // ---- Descrizione e cultura ----

    [Fact]
    public void Description_ListsSportDurationDistanceLoadAndNotes()
    {
        var ev = new IcsEvent("a", new DateOnly(2026, 3, 1), "Fondo", WorkoutSport.Run, 5400, 10500, 85.4, "ciao");
        Assert.Equal("Sport: Corsa\nDurata: 1:30\nDistanza: 10.5 km\nCarico pianificato: 85 TSS\nNote: ciao",
            Description(Read(ev).Children.Single()));
    }

    [Fact]
    public void Description_OmitsMissingOrNonsensicalValues()
    {
        var ev = new IcsEvent("a", new DateOnly(2026, 3, 1), "Fondo", null, double.NaN, double.PositiveInfinity, -3, null);
        var cal = Read(ev);
        AssertStructure(cal, 1);
        Assert.Equal(string.Empty, Description(cal.Children.Single()));
    }

    [Fact]
    public void Description_DurationFormatsHoursAndPaddedMinutes()
    {
        string D(double s) => Description(Read(new IcsEvent("a", new DateOnly(2026, 3, 1), "T", null, s)).Children.Single());
        Assert.Equal("Durata: 0:05", D(300));
        Assert.Equal("Durata: 2:00", D(7200));
        Assert.Equal("Durata: 10:07", D(36420));
    }

    [Theory]
    [InlineData("it-IT")]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public void Output_DoesNotDependOnCulture(string culture)
    {
        var events = new[]
        {
            new IcsEvent("I", new DateOnly(2026, 3, 1), "Indirizzo IIII", WorkoutSport.Ride, 5430, 10500.5, 85.5, "ilI"),
            new IcsEvent("i", new DateOnly(2026, 3, 2), "Fondo", WorkoutSport.Swim, 600, 1234, 12.3, null),
        };
        var invariant = WithCulture(CultureInfo.InvariantCulture, () => IcsWriter.Write(events, Product));
        var other = WithCulture(CultureInfo.GetCultureInfo(culture), () => IcsWriter.Write(events, Product));
        Assert.Equal(invariant, other);
    }

    private static byte[] WithCulture(CultureInfo culture, Func<byte[]> action)
    {
        var old = CultureInfo.CurrentCulture;
        var oldUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = old;
            CultureInfo.CurrentUICulture = oldUi;
        }
    }

    // ---- Date ----

    [Fact]
    public void ExtremeDates_AreHandled()
    {
        var min = Read(new IcsEvent("a", DateOnly.MinValue, "T")).Children.Single();
        Assert.Equal("00010101", min.Properties.Single(p => p.Name == "DTSTART").RawValue);
        Assert.Equal("00010102", min.Properties.Single(p => p.Name == "DTEND").RawValue);

        // 9999-12-31 non ha un giorno successivo: DTEND e' omesso (RFC 5545: evento di giorno intero di un giorno).
        var max = Read(new IcsEvent("a", DateOnly.MaxValue, "T")).Children.Single();
        Assert.Equal("99991231", max.Properties.Single(p => p.Name == "DTSTART").RawValue);
        Assert.DoesNotContain(max.Properties, p => p.Name == "DTEND");
    }

    [GeneratedRegex("^[0-9a-f]{32}(-[0-9]+)?@metrica$")]
    private static partial Regex UidRegex();
}
