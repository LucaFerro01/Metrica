using System.Text;

namespace Metrica.Identity.Tests;

/// <summary>
/// Cifratura dei token di terzi (DEC-004, REQ-012): AES-256-GCM con nonce casuale, contesto come dati associati, formato
/// <c>nonce(12) || tag(16) || testo cifrato</c>. Nessun container: sono test puri.
/// </summary>
[Trait("Category", "TokenProtector")]
public sealed class TokenProtectorTests
{
    private const string Context = "strava:11111111-2222-3333-4444-555555555555:access";
    private const string Secret = "tok_segretissimo_di_prova_0123456789";

    [Theory]
    [InlineData(Secret)]
    [InlineData("x")]
    [InlineData("àèìòù ✓ token con caratteri non ASCII 日本語")]
    public void ProtectThenUnprotect_ReturnsTheOriginalText(string plaintext)
    {
        var protector = TestKeys.Protector();

        var (ciphertext, keyId) = protector.Protect(plaintext, Context);

        Assert.Equal(plaintext, protector.Unprotect(ciphertext, keyId, Context));
    }

    [Fact]
    public void ProtectThenUnprotect_WorksForALongToken()
    {
        var protector = TestKeys.Protector();
        var plaintext = new string('a', 100_000);

        var (ciphertext, keyId) = protector.Protect(plaintext, Context);

        Assert.Equal(plaintext, protector.Unprotect(ciphertext, keyId, Context));
    }

    [Fact]
    public void Protect_UsesTheCurrentKeyId_AndTheDocumentedLayout()
    {
        var protector = TestKeys.Protector(TestKeys.Options("k-corrente", "k-vecchia"));

        var (ciphertext, keyId) = protector.Protect(Secret, Context);

        Assert.Equal("k-corrente", keyId);
        // nonce 12 + tag 16 + testo cifrato della stessa lunghezza del testo in chiaro (GCM e' un cifrario a flusso).
        Assert.Equal(12 + 16 + Encoding.UTF8.GetByteCount(Secret), ciphertext.Length);
    }

    [Fact]
    public void Protect_TwiceTheSameText_GivesDifferentCiphertextsAndDifferentNonces()
    {
        var protector = TestKeys.Protector();

        var first = protector.Protect(Secret, Context).Ciphertext;
        var second = protector.Protect(Secret, Context).Ciphertext;

        Assert.NotEqual(first, second);
        Assert.NotEqual(first[..12], second[..12]);   // nonce casuale a ogni cifratura
    }

    [Fact]
    public void Protect_ManyTimes_NeverRepeatsANonce()
    {
        var protector = TestKeys.Protector();

        var nonces = Enumerable.Range(0, 2000)
            .Select(_ => Convert.ToHexString(protector.Protect("t", Context).Ciphertext.AsSpan(0, 12)))
            .ToHashSet();

        Assert.Equal(2000, nonces.Count);
    }

    [Fact]
    public void Ciphertext_DoesNotContainThePlaintext()
    {
        var protector = TestKeys.Protector();

        var (ciphertext, _) = protector.Protect(Secret, Context);

        Assert.True(ciphertext.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Secret)) < 0);
    }

    [Fact]
    public void Unprotect_AfterTamperingWithAnyByte_Fails_InNonceTagAndBody()
    {
        var protector = TestKeys.Protector();
        var (ciphertext, keyId) = protector.Protect("token-breve", Context);

        for (var i = 0; i < ciphertext.Length; i++)
        {
            var tampered = (byte[])ciphertext.Clone();
            tampered[i] ^= 0x01;

            Assert.Throws<TokenProtectionException>(() => protector.Unprotect(tampered, keyId, Context));
        }
    }

    [Fact]
    public void Unprotect_WithADifferentContext_Fails()
    {
        var protector = TestKeys.Protector();
        var (ciphertext, keyId) = protector.Protect(Secret, "strava:utente-a:access");

        Assert.Throws<TokenProtectionException>(() => protector.Unprotect(ciphertext, keyId, "strava:utente-b:access"));
        Assert.Throws<TokenProtectionException>(() => protector.Unprotect(ciphertext, keyId, "strava:utente-a:refresh"));
        Assert.Equal(Secret, protector.Unprotect(ciphertext, keyId, "strava:utente-a:access"));
    }

    [Fact]
    public void Unprotect_WithAnUnknownKeyId_Fails()
    {
        var protector = TestKeys.Protector();
        var (ciphertext, _) = protector.Protect(Secret, Context);

        Assert.Throws<TokenProtectionException>(() => protector.Unprotect(ciphertext, "sconosciuta", Context));
        Assert.Throws<TokenProtectionException>(() => protector.Unprotect(ciphertext, "", Context));
    }

    [Fact]
    public void Unprotect_WithAnotherKeyMaterialUnderTheSameId_Fails()
    {
        var (ciphertext, keyId) = TestKeys.Protector().Protect(Secret, Context);
        var other = TestKeys.Protector();   // stessa sigla, materiale diverso

        Assert.Throws<TokenProtectionException>(() => other.Unprotect(ciphertext, keyId, Context));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    [InlineData(27)]
    public void Unprotect_OfATruncatedValue_Fails(int length)
    {
        var protector = TestKeys.Protector();
        var (ciphertext, keyId) = protector.Protect(Secret, Context);

        Assert.Throws<TokenProtectionException>(() => protector.Unprotect(ciphertext[..length], keyId, Context));
    }

    [Fact]
    public void Unprotect_OfAValueWithTheTailCutOffOrExtended_Fails()
    {
        var protector = TestKeys.Protector();
        var (ciphertext, keyId) = protector.Protect(Secret, Context);

        Assert.Throws<TokenProtectionException>(() => protector.Unprotect(ciphertext[..^1], keyId, Context));
        Assert.Throws<TokenProtectionException>(() => protector.Unprotect([.. ciphertext, 0], keyId, Context));
    }

    [Fact]
    public void Errors_NeverContainThePlaintextTheContextOrTheKey()
    {
        var options = TestKeys.Options();
        var protector = TestKeys.Protector(options);
        var (ciphertext, keyId) = protector.Protect(Secret, Context);
        var tampered = (byte[])ciphertext.Clone();
        tampered[^1] ^= 0xFF;

        var failures = new[]
        {
            Record.Exception(() => protector.Unprotect(tampered, keyId, Context)),
            Record.Exception(() => protector.Unprotect(ciphertext, keyId, "altro-contesto-riservato")),
            Record.Exception(() => protector.Unprotect(ciphertext, "chiave-ignota", Context)),
            Record.Exception(() => protector.Unprotect(ciphertext[..5], keyId, Context)),
        };

        foreach (var failure in failures)
        {
            var text = Assert.IsType<TokenProtectionException>(failure).ToString();
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
            Assert.DoesNotContain(Context, text, StringComparison.Ordinal);
            Assert.DoesNotContain("altro-contesto-riservato", text, StringComparison.Ordinal);
            Assert.DoesNotContain(options.Keys[keyId], text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Protect_RejectsEmptyArguments()
    {
        var protector = TestKeys.Protector();

        Assert.ThrowsAny<ArgumentException>(() => protector.Protect("", Context));
        Assert.ThrowsAny<ArgumentException>(() => protector.Protect(Secret, ""));
        Assert.ThrowsAny<ArgumentException>(() => protector.Protect(null!, Context));
    }

    [Fact]
    public void KeyRotation_OldDataStillDecrypts_AndNewDataUsesTheNewKey()
    {
        var old = TestKeys.Options("v1");
        var (oldCiphertext, oldKeyId) = TestKeys.Protector(old).Protect(Secret, Context);

        var rotated = new TokenEncryptionOptions
        {
            CurrentKeyId = "v2",
            Keys = new Dictionary<string, string>(old.Keys) { ["v2"] = TestKeys.NewKeyBase64() },
        };
        var protector = TestKeys.Protector(rotated);

        Assert.Equal("v1", oldKeyId);
        Assert.Equal(Secret, protector.Unprotect(oldCiphertext, oldKeyId, Context));
        Assert.Equal("v2", protector.Protect(Secret, Context).KeyId);
    }

    [Fact]
    public async Task ParallelUse_IsSafe()
    {
        var protector = TestKeys.Protector();

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            for (var n = 0; n < 200; n++)
            {
                var text = $"token-{i}-{n}";
                var (ciphertext, keyId) = protector.Protect(text, Context);
                Assert.Equal(text, protector.Unprotect(ciphertext, keyId, Context));
            }
        })));
    }
}
