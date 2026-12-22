namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Regola sui testi liberi (nomi, descrizioni, etichette): U+0000 e le surrogate non accoppiate sono rifiutate, come in <c>analytics</c>
/// (PostgreSQL non accetta NUL in <c>text</c> e <c>jsonb</c>, e una surrogata isolata non e' codificabile in UTF-8). Altri caratteri di controllo
/// restano ammessi. Le coppie di surrogate valide (emoji) sono ammesse.
/// </summary>
public static class TextRules
{
    /// <summary><c>true</c> se il testo contiene U+0000 o una surrogata alta o bassa senza la sua compagna.</summary>
    public static bool HasInvalidCharacters(string? text)
    {
        if (text is null)
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\0')
            {
                return true;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    i++;
                    continue;
                }

                return true;
            }

            if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }

        return false;
    }
}
