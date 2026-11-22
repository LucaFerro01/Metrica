using System.Security.Cryptography;

namespace Metrica.Identity.Tests;

/// <summary>
/// Opzioni <c>Identity:TokenEncryption</c> (DEC-004): almeno una chiave da 32 byte in base64 e <c>CurrentKeyId</c> presente.
/// Gli errori nominano la chiave di configurazione, mai il suo valore.
/// </summary>
[Trait("Category", "TokenProtector")]
public sealed class TokenEncryptionOptionsTests
{
    private static InvalidOperationException Rejected(TokenEncryptionOptions options, DevelopmentKeyStore? store = null) =>
        Assert.Throws<InvalidOperationException>(() => TokenEncryptionKeyRing.Create(options, store));

    [Fact]
    public void ValidOptions_AreAccepted()
    {
        var ring = TokenEncryptionKeyRing.Create(TestKeys.Options("a", "b"));

        Assert.Equal("a", ring.CurrentKeyId);
    }

    [Fact]
    public void NothingConfigured_WithoutADevelopmentStore_IsRejected()
    {
        var error = Rejected(new TokenEncryptionOptions());

        Assert.Contains("Identity:TokenEncryption", error.Message);
    }

    [Fact]
    public void KeysWithoutCurrentKeyId_AreRejected()
    {
        var options = TestKeys.Options();
        options.CurrentKeyId = null;

        Assert.Contains("CurrentKeyId", Rejected(options).Message);
    }

    [Fact]
    public void CurrentKeyIdWithoutKeys_IsRejected()
    {
        var options = new TokenEncryptionOptions { CurrentKeyId = "test" };

        Assert.Contains("Keys", Rejected(options).Message);
    }

    [Fact]
    public void CurrentKeyIdNotAmongTheKeys_IsRejected()
    {
        var options = TestKeys.Options();
        options.CurrentKeyId = "altra";

        Assert.Contains("CurrentKeyId", Rejected(options).Message);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(64)]
    public void KeysThatAreNot32Bytes_AreRejected_WithoutEchoingTheValue(int length)
    {
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(length));
        var options = new TokenEncryptionOptions { CurrentKeyId = "test", Keys = { ["test"] = value } };

        var error = Rejected(options);

        Assert.Contains("32 byte", error.Message);
        Assert.Contains("test", error.Message);
        Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("questo non e' base64!")]
    [InlineData("")]
    [InlineData("   ")]
    public void KeysThatAreNotBase64_AreRejected_WithoutEchoingTheValue(string value)
    {
        var options = new TokenEncryptionOptions { CurrentKeyId = "test", Keys = { ["test"] = value } };

        var error = Rejected(options);

        Assert.Contains("base64", error.Message);
        if (value.Trim().Length > 0)
        {
            Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("chiave con spazi")]
    [InlineData("a:b")]
    [InlineData("a/b")]
    [InlineData("")]
    public void KeyIdsWithUnsafeCharacters_AreRejected(string id)
    {
        var options = new TokenEncryptionOptions { CurrentKeyId = id, Keys = { [id] = TestKeys.NewKeyBase64() } };

        Rejected(options);
    }

    [Fact]
    public void KeyIdTooLong_IsRejected()
    {
        var id = new string('k', 65);
        var options = new TokenEncryptionOptions { CurrentKeyId = id, Keys = { [id] = TestKeys.NewKeyBase64() } };

        Rejected(options);
    }

    [Fact]
    public void ADevelopmentStore_ProvidesAKey_OnlyWhenNothingIsConfigured()
    {
        var directory = TempDirectory.NewPath();
        try
        {
            var store = new DevelopmentKeyStore(directory);

            var ring = TokenEncryptionKeyRing.Create(new TokenEncryptionOptions(), store);
            var protector = new TokenProtector(ring);
            var (ciphertext, keyId) = protector.Protect("t", "c");

            Assert.Equal("dev", ring.CurrentKeyId);
            Assert.Equal("t", protector.Unprotect(ciphertext, keyId, "c"));
            Assert.Equal(32, File.ReadAllBytes(Path.Combine(directory, DevelopmentKeyStore.TokenKeyFileName)).Length);
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public void ADevelopmentStore_IsNotUsed_WhenAKeyIsConfigured()
    {
        var directory = TempDirectory.NewPath();
        var store = new DevelopmentKeyStore(directory);

        var ring = TokenEncryptionKeyRing.Create(TestKeys.Options(), store);

        Assert.Equal(TestKeys.DefaultKeyId, ring.CurrentKeyId);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void ADevelopmentStore_IsNotUsed_WhenTheConfigurationIsIncomplete()
    {
        var directory = TempDirectory.NewPath();
        var store = new DevelopmentKeyStore(directory);
        var options = new TokenEncryptionOptions { CurrentKeyId = "test" };   // manca Keys: errore, non chiave di sviluppo

        Rejected(options, store);

        Assert.False(Directory.Exists(directory));
    }
}
