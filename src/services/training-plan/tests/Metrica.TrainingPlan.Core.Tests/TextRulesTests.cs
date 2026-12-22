namespace Metrica.TrainingPlan.Core.Tests;

/// <summary>Regola sui testi liberi: NUL e surrogate non accoppiate sono rifiutati, le coppie valide (emoji) e gli altri caratteri no.</summary>
public sealed class TextRulesTests
{
    [Theory]
    [InlineData("a\0b")]
    [InlineData("\0")]
    public void NulAndUnpairedSurrogates_AreInvalid(string text) => Assert.True(TextRules.HasInvalidCharacters(text));

    /// <summary>Le surrogate isolate non passano dai dati di una Theory (xUnit le sostituisce): si provano qui.</summary>
    [Fact]
    public void UnpairedSurrogates_AreInvalid()
    {
        foreach (var text in new[] { "a\uD800b", "\uD800", "a\uDC00b", "\uDC00\uD800", "\uD83D\uD83D\uDE00", "x\uD83C" })
        {
            Assert.True(TextRules.HasInvalidCharacters(text));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ripetute 5x1000")]
    [InlineData("àèìòù – ß")]
    [InlineData("tab\there\r\nnewline")]
    [InlineData("corsa 🏃 veloce")]
    [InlineData("🏃🏃")]
    public void OtherTexts_AreValid(string text) => Assert.False(TextRules.HasInvalidCharacters(text));

    [Fact]
    public void NullIsNotInvalid() => Assert.False(TextRules.HasInvalidCharacters(null));

    [Fact]
    public void StepLabels_WithInvalidCharacters_AreInvalidType_OnTheLabelField()
    {
        foreach (var label in new[] { "a\0b", "a\uD800b", "a\uDC00b" })
        {
            var document = Samples.Run(new WorkoutStep(StepKind.Work, StepDuration.Time(60), null, null, label));
            Samples.AssertSingle(Samples.Check(document), "nodes[0].label", ValidationErrorTypes.InvalidType);
        }

        Assert.Empty(Samples.Check(Samples.Run(new WorkoutStep(StepKind.Work, StepDuration.Time(60), null, null, "ok 🏃"))));
    }

    [Fact]
    public void TheLengthErrorWinsOverTheCharacterError_AndNamesAreChecked()
    {
        var tooLong = new string('x', WorkoutLimits.MaxLabelLength) + "\0";
        Samples.AssertSingle(
            Samples.Check(Samples.Run(new WorkoutStep(StepKind.Work, StepDuration.Time(60), null, null, tooLong))),
            "nodes[0].label", ValidationErrorTypes.OutOfRange);
        Samples.AssertSingle(Samples.Check(Samples.RunDocument(), "a\0b"), "name", ValidationErrorTypes.InvalidType);
    }
}
