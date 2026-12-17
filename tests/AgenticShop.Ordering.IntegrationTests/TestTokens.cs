using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace AgenticShop.Ordering.IntegrationTests;

/// <summary>
/// Real signed HS256 tokens for the local Development configuration — the same issuer, client and
/// published placeholder key the services read from appsettings.Development.json.
/// </summary>
/// <remarks>
/// Deliberately not a fake authentication handler: a fake would skip the signature, issuer,
/// lifetime and client_id/token_use checks, which is everything the authentication tests exist to
/// prove. The tokens here go through the real JwtBearer pipeline over HTTP.
/// </remarks>
internal static class TestTokens
{
    internal const string Issuer = "https://agenticshop.local";
    internal const string ClientId = "agenticshop-local";
    internal const string SigningKey = "local_only_dev_signing_key_0123456789abcdef";

    /// <summary>The subject the fixtures' default client and seeded rows share.</summary>
    internal const string DefaultSubject = "test-customer";

    private static readonly JwtSecurityTokenHandler Handler = new();

    internal static string Mint(
        string? subject = DefaultSubject,
        bool admin = false,
        string? issuer = Issuer,
        string? clientId = ClientId,
        string? tokenUse = "access",
        DateTimeOffset? expires = null,
        string? signingKey = SigningKey,
        bool unsigned = false)
    {
        var claims = new List<Claim>();

        if (subject is not null)
        {
            claims.Add(new Claim("sub", subject));
        }

        if (clientId is not null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        if (tokenUse is not null)
        {
            claims.Add(new Claim("token_use", tokenUse));
        }

        if (admin)
        {
            claims.Add(new Claim("cognito:groups", "admin"));
        }

        var now = DateTime.UtcNow;
        var expiry = (expires ?? DateTimeOffset.UtcNow.AddMinutes(60)).UtcDateTime;

        // An expired token needs its notBefore in the past too: the constructor refuses
        // expires < notBefore (IDX12401), and a token that cannot be constructed proves nothing.
        var notBefore = expiry < now ? expiry.AddMinutes(-5) : now.AddMinutes(-5);

        // No audience: a Cognito access token carries no aud, and the local token must exercise the
        // same shape — the client_id/token_use check is what replaces audience validation.
        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: null,
            claims: claims,
            notBefore: notBefore,
            expires: expiry,
            signingCredentials: unsigned
                ? null
                : new SigningCredentials(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey!)),
                    SecurityAlgorithms.HmacSha256));

        return Handler.WriteToken(token);
    }
}
