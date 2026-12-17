using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgenticShop.Shared.Middleware;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AgenticShop.Stock.IntegrationTests;

/// <summary>
/// Authentication over real HTTP with real signed tokens — no fake handler. The access rule under
/// test: every Stock endpoint is administrator-only, reads included. Inventory is not public.
/// </summary>
[Collection("Stock API")]
public sealed class AuthenticationTests(StockApiFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<HttpResponseMessage> PostStockAsync(string? token, Guid productId)
    {
        using var client = fixture.CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/stock")
        {
            Content = JsonContent.Create(new { productId, quantityOnHand = 10 })
        };

        if (token is not null)
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(message);
    }

    [Fact]
    public async Task NoTokenIs401()
    {
        var response = await PostStockAsync(token: null, Guid.NewGuid());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnExpiredTokenIs401()
    {
        var token = TestTokens.Mint(admin: true, expires: DateTimeOffset.UtcNow.AddHours(-1));

        var response = await PostStockAsync(token, Guid.NewGuid());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ATokenSignedWithTheWrongKeyIs401()
    {
        var token = TestTokens.Mint(admin: true, signingKey: "local_only_a_different_key_0123456789abcdef");

        var response = await PostStockAsync(token, Guid.NewGuid());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ATokenFromTheWrongIssuerIs401()
    {
        var token = TestTokens.Mint(admin: true, issuer: "https://wrong.local");

        var response = await PostStockAsync(token, Guid.NewGuid());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ATokenForTheWrongClientIs401()
    {
        var token = TestTokens.Mint(admin: true, clientId: "another-client");

        var response = await PostStockAsync(token, Guid.NewGuid());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnIdTokenIs401()
    {
        var token = TestTokens.Mint(admin: true, tokenUse: "id");

        var response = await PostStockAsync(token, Guid.NewGuid());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnUnsignedTokenIs401()
    {
        var token = TestTokens.Mint(admin: true, unsigned: true);

        var response = await PostStockAsync(token, Guid.NewGuid());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ASignedInNonAdminIs403OnWrites()
    {
        var token = TestTokens.Mint();

        var response = await PostStockAsync(token, Guid.NewGuid());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ASignedInNonAdminIs403OnReadsToo()
    {
        // Stock has no public read: a customer must not learn stock levels.
        using var client = fixture.CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/stock/{Guid.NewGuid()}");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.Mint());

        var response = await client.SendAsync(message);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A401StillCarriesTheCorrelationId()
    {
        var response = await PostStockAsync(token: null, Guid.NewGuid());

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
        // three static assets. Stock itself has no public endpoint.
        anonymous.Should().Equal(
            "/health",
            "/openapi/{documentName}.json",
            "/scalar/favicon.svg",
            "/scalar/scalar.aspnetcore.js",
            "/scalar/scalar.js",
            "/scalar/{documentName?}");
    }
}
