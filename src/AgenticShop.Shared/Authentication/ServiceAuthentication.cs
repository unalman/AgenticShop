using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace AgenticShop.Shared.Authentication;

/// <summary>
/// JWT bearer authentication and the two authorization rules every service shares: a fallback
/// policy that requires a signed-in user, and an administrator policy keyed on Cognito group
/// membership. Registered once here because the traps below fail quietly, and a per-service copy
/// would let one service forget one of them.
/// </summary>
/// <remarks>
/// <para>
/// Amazon Cognito issues the tokens; no service stores a password or builds a login endpoint.
/// Local runs, the kind cluster and the tests use the same code with a symmetric signing key
/// instead of Cognito's RS256 — the validation pipeline is identical, only the key source differs.
/// </para>
/// <para>
/// <b>Cognito access tokens carry no <c>aud</c> claim</b>, so audience validation is off. In its
/// place, <c>OnTokenValidated</c> rejects any token whose <c>client_id</c> is not the configured
/// client or whose <c>token_use</c> is not <c>access</c> — without that check an ID token, which
/// has neither field, would be accepted as an access token.
/// </para>
/// <para>
/// <b><c>MapInboundClaims</c> is false</b>, or the handler renames <c>sub</c> to
/// <c>http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier</c> and every reader of
/// the owner claim silently finds nothing. The role claim is <c>cognito:groups</c>, whose array
/// values become one claim per group, so <c>RequireRole("admin")</c> is membership of that group.
/// </para>
/// <para>
/// Configuration is read inside the options callback, not at registration: a value captured while
/// services are being registered is frozen before <c>WebApplicationFactory</c> applies its
/// overrides — the trap <c>docs/ARCHITECTURE.md</c> §5.4 records for the connection string.
/// </para>
/// </remarks>
public static class ServiceAuthentication
{
    /// <summary>Requires membership of the Cognito group <c>admin</c>.</summary>
    public const string AdminPolicyName = "Admin";

    public const string SubjectClaimType = "sub";
    public const string GroupsClaimType = "cognito:groups";
    public const string ClientIdClaimType = "client_id";
    public const string TokenUseClaimType = "token_use";

    public const string AdminGroupName = "admin";
    public const string AccessTokenUse = "access";

    public const string IssuerKey = "Auth:Issuer";
    public const string ClientIdKey = "Auth:ClientId";
    public const string SigningKeyKey = "Auth:SigningKey";

    /// <summary>An HS256 key shorter than this is brute-forceable; the local placeholder exceeds it.</summary>
    public const int MinimumSigningKeyBytes = 32;

    public static IServiceCollection AddServiceAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                var issuer = configuration[IssuerKey];
                var clientId = configuration[ClientIdKey];
                var signingKey = configuration[SigningKeyKey];

                options.MapInboundClaims = false;

                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = issuer,
                    ValidateIssuer = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,

                    // Cognito access tokens have no aud; the client_id/token_use check below is
                    // what replaces audience validation.
                    ValidateAudience = false,

                    RoleClaimType = GroupsClaimType,
                    NameClaimType = SubjectClaimType
                };

                if (!string.IsNullOrWhiteSpace(signingKey))
                {
                    // Local, kind and tests: one symmetric key, no metadata request. Authority is
                    // deliberately not set, so nothing dials the issuer for a signing key that
                    // does not exist there.
                    options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.HmacSha256];
                    options.TokenValidationParameters.IssuerSigningKey =
                        new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));
                }
                else
                {
                    // Cognito: RS256 only, keys from the issuer's OpenID metadata.
                    options.Authority = issuer;
                    options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
                }

                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        var principal = context.Principal;
                        var tokenClientId = principal?.FindFirst(ClientIdClaimType)?.Value;
                        var tokenUse = principal?.FindFirst(TokenUseClaimType)?.Value;

                        if (tokenClientId != clientId || tokenUse != AccessTokenUse)
                        {
                            context.Fail(
                                "The token is not an access token for this client.");
                        }

                        return Task.CompletedTask;
                    }
                };
            });

        services.AddAuthorization(options =>
        {
            // Deny by default: a forgotten endpoint is closed, not open. Public endpoints opt out
            // with AllowAnonymous. A side effect accepted with this: an unknown URL without a
            // token answers 401 rather than 404.
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();

            options.AddPolicy(AdminPolicyName, policy => policy.RequireRole(AdminGroupName));
        });

        return services;
    }

    /// <summary>
    /// Fails at startup rather than on the first request, naming the key that is missing or
    /// malformed — the same contract as the services' <c>RequireConnectionString</c>. Called after
    /// <c>Build()</c> so it validates the merged configuration the options callback will read.
    /// </summary>
    public static void RequireAuthSettings(
        IConfiguration configuration,
        IHostEnvironment environment,
        ILoggerFactory loggerFactory)
    {
        var issuer = configuration[IssuerKey];
        if (string.IsNullOrWhiteSpace(issuer))
        {
            throw new InvalidOperationException(
                $"{IssuerKey} is required. Set it in configuration or Auth__Issuer as an environment variable.");
        }

        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri)
            || (issuerUri.Scheme != Uri.UriSchemeHttps && issuerUri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException(
                $"{IssuerKey} must be an absolute http(s) URL, such as " +
                "https://cognito-idp.<region>.amazonaws.com/<pool id>.");
        }

        var clientId = configuration[ClientIdKey];
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new InvalidOperationException(
                $"{ClientIdKey} is required. Set it in configuration or Auth__ClientId as an environment variable.");
        }

        var signingKey = configuration[SigningKeyKey];
        if (!string.IsNullOrWhiteSpace(signingKey))
        {
            if (Encoding.UTF8.GetByteCount(signingKey) < MinimumSigningKeyBytes)
            {
                throw new InvalidOperationException(
                    $"{SigningKeyKey} must be at least {MinimumSigningKeyBytes} bytes when set.");
            }

            if (!environment.IsDevelopment())
            {
                var logger = loggerFactory.CreateLogger(typeof(ServiceAuthentication));
                logger.LogWarning(
                    "Auth:SigningKey is set outside Development: tokens are validated with a symmetric " +
                    "local key, not Cognito. This is not a real deployment.");
            }
        }
    }
}
