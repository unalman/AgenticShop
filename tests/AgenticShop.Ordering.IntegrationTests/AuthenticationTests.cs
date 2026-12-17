using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgenticShop.Ordering.Endpoints;
using AgenticShop.Shared.Middleware;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AgenticShop.Ordering.IntegrationTests;

/// <summary>
/// Authentication over real HTTP with real signed tokens — no fake handler. The access rule under
/// test: placement needs a signed-in user (any user, not an admin — Ordering has no admin
/// endpoint), and the order's owner is the token's sub.
/// </summary>
[Collection("Ordering API")]
public sealed class AuthenticationTests(OrderingApiFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<HttpResponseMessage> PlaceAsync(string? token, Guid? productId = null)
    {
        using var client = fixture.CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders")
        {
            Content = JsonContent.Create(new
            {
                lines = new[] { new { productId = productId ?? Guid.NewGuid(), quantity = 1 } }
            })
        };

        message.Headers.Add(OrderEndpoints.IdempotencyKeyHeader, Guid.NewGuid().ToString("N"));

        if (token is not null)
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(message);
    }

    [Fact]
    public async Task NoTokenIs401()
    {
        var response = await PlaceAsync(token: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnExpiredTokenIs401()
    {
        var token = TestTokens.Mint(expires: DateTimeOffset.UtcNow.AddHours(-1));

        var response = await PlaceAsync(token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ATokenSignedWithTheWrongKeyIs401()
    {
        var token = TestTokens.Mint(signingKey: "local_only_a_different_key_0123456789abcdef");

        var response = await PlaceAsync(token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ATokenFromTheWrongIssuerIs401()
    {
        var token = TestTokens.Mint(issuer: "https://wrong.local");

        var response = await PlaceAsync(token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ATokenForTheWrongClientIs401()
    {
        var token = TestTokens.Mint(clientId: "another-client");

        var response = await PlaceAsync(token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnIdTokenIs401()
    {
        var token = TestTokens.Mint(tokenUse: "id");

        var response = await PlaceAsync(token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnUnsignedTokenIs401()
    {
        var token = TestTokens.Mint(unsigned: true);

        var response = await PlaceAsync(token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ASignedInNonAdminCanPlace()
    {
        // Any signed-in user, not an admin: Ordering has no administrator endpoint, and gating
        // placement on the admin group would lock every customer out.
        var productId = Guid.NewGuid();
        fixture.Catalog.WithProduct(productId, "Widget", 10.00m, "USD", isActive: true);

        var response = await PlaceAsync(TestTokens.Mint(), productId);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task AValidTokenWithoutSubIs401()
    {
        // Authenticated but unownable: the fallback policy passes, and the endpoint refuses because
        // there is no customer to write onto the order.
        var response = await PlaceAsync(TestTokens.Mint(subject: null));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A401StillCarriesTheCorrelationId()
    {
        var response = await PlaceAsync(token: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Should().ContainKey(CorrelationIdMiddleware.HeaderName);
        response.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Should().ContainSingle()
            .Which.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void TheAnonymousEndpointsAreExactlyThePublicTable()
    {
        using var scope = fixture.CreateScope();
        var source = scope.ServiceProvider.GetRequiredService<EndpointDataSource>();

        var anonymous = source.Endpoints
            .Where(e => e.Metadata.GetMetadata<AllowAnonymousAttribute>() is not null)
            .Select(e => ((RouteEndpoint)e).RoutePattern.RawText!)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        // The Development-only OpenAPI and Scalar surfaces are anonymous as a whole: OpenAPI's
        // route is parameterised by document name, and the Scalar UI brings its page route plus
        // three static assets. Both health endpoints are anonymous — Kubernetes and Ordering's
        // own readiness probe call them without a token.
        anonymous.Should().Equal(
            "/health",
            "/health/ready",
            "/openapi/{documentName}.json",
            "/scalar/favicon.svg",
            "/scalar/scalar.aspnetcore.js",
            "/scalar/scalar.js",
            "/scalar/{documentName?}");
    }
}
