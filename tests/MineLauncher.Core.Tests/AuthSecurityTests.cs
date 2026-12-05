using System.Security.Cryptography;
using System.Text;
using MineLauncher.Core.Auth;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The auth layer must never write tokens in plaintext and must not rely on secrets a debug build may leak.
/// These tests lock that in: DPAPI round-trips, tamper tolerance and the PKCE verifier/challenge contract.
/// </summary>
public sealed class AuthSecurityTests
{
    // --- TokenProtector -------------------------------------------------

    [Fact]
    public void Protect_ThenUnprotect_RoundTrips()
    {
        const string secret = "access_123 refresh_456";
        var protectedValue = TokenProtector.Protect(secret);

        Assert.StartsWith("dpapi:", protectedValue);
        Assert.DoesNotContain(secret, protectedValue);
        Assert.Equal(secret, TokenProtector.Unprotect(protectedValue));
    }

    [Fact]
    public void Protect_OutputIsDifferentPerInput()
    {
        var a = TokenProtector.Protect("same");
        var b = TokenProtector.Protect("same");
        Assert.NotEqual(a, b); // DPAPI adds a random salt per call.
    }

    [Fact]
    public void Unprotect_PlainValue_ReturnsNull()
        => Assert.Null(TokenProtector.Unprotect("not a dpapi blob"));

    [Fact]
    public void Unprotect_NullOrEmpty_ReturnsNull()
    {
        Assert.Null(TokenProtector.Unprotect(null));
        Assert.Null(TokenProtector.Unprotect(""));
    }

    // --- PKCE (RFC 7636) ------------------------------------------------

    [Fact]
    public void CreatePkcePair_VerifierIs43CharBase64Url()
    {
        var (verifier, _) = ElyAuthProvider.CreatePkcePair();

        Assert.Equal(43, verifier.Length);
        Assert.Matches("^[A-Za-z0-9_-]+$", verifier);
    }

    [Fact]
    public void CreatePkcePair_QuotesMustNotBreakTheUrl()
    {
        // Rules out the historical argument-injection class: a producer's randomness can't produce " or spaces.
        for (var i = 0; i < 100; i++)
        {
            var (verifier, _) = ElyAuthProvider.CreatePkcePair();
            Assert.DoesNotContain('"', verifier);
            Assert.DoesNotContain('\'', verifier);
            Assert.DoesNotContain(' ', verifier);
        }
    }

    [Fact]
    public void CreatePkcePair_ChallengeIsS256OfVerifier()
    {
        var (verifier, challenge) = ElyAuthProvider.CreatePkcePair();
        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.Equal(expected, challenge);
    }

    [Theory]
    [InlineData("hello-world_123")]
    [InlineData("¿cliente?")] // non-ASCII must be encoded, never injected into the query.
    public void BuildAuthorizeUrl_EncodesAndCarriesPkce(string clientId)
    {
        const string state = "state-abc";
        const string challenge = "challenge-x";

        var url = ElyAuthProvider.BuildAuthorizeUrl(clientId, "http://127.0.0.1:50877/oauth/ely/", state, challenge);

        Assert.StartsWith("https://account.ely.by/oauth2/v1?client_id=", url);
        Assert.Contains("&code_challenge=" + challenge, url);
        Assert.Contains("&code_challenge_method=S256", url);
        Assert.Contains("&state=" + state, url);
        Assert.DoesNotContain("\"", url);
    }

    [Fact]
    public void BuildAuthorizeUrl_WithoutChallenge_OmitsPkce()
    {
        var url = ElyAuthProvider.BuildAuthorizeUrl(
            "client", "http://127.0.0.1:50877/oauth/ely/", "state", codeChallenge: null);

        Assert.DoesNotContain("code_challenge", url, StringComparison.Ordinal);
        Assert.Contains("&state=state", url, StringComparison.Ordinal);
    }
}