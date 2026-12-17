using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgenticShop.Catalog.Contracts;
using AgenticShop.Shared.Middleware;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AgenticShop.Catalog.IntegrationTests;

/// <summary>
/// Authentication over real HTTP with real signed tokens — no fake handler, because a fake would
/// skip the signature, issuer, lifetime and client_id/token_use checks these tests exist to prove.
/// </summary>
/// <remarks>
/// The access rule under test: reading the catalog is public, writing it is administrator-only.
/// The 401 matrix runs against POST, the endpoint a non-admin must not reach.
/// </remarks>
[Collection("Catalog API")]
public sealed class AuthenticationTests(CatalogApiFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private static object Product(string sku) => new
    {
        sku,
        name = "Widget",
        description = "auth tests",
        price = 10.00m,
        currency = "USD"
    };

    private async Task<HttpResponseMessage> PostProductAsync(string? token, string sku)
    {
        using var client = fixture.CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/products")
        {
            Content = JsonContent.Create(Product(sku))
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
        var response = await PostProductAsync(token: null, "AUTH-NO-TOKEN");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnExpiredTokenIs401()
    {
        var token = TestTokens.Mint(admin: true, expires: DateTimeOffset.UtcNow.AddHours(-1));

        var response = await PostProductAsync(token, "AUTH-EXPIRED");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ATokenSignedWithTheWrongKeyIs401()
    {
        var token = TestTokens.Mint(admin: true, signingKey: "local_only_a_different_key_0123456789abcdef");

        var response = await PostProductAsync(token, "AUTH-WRONG-KEY");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ATokenFromTheWrongIssuerIs401()
    {
        var token = TestTokens.Mint(admin: true, issuer: "https://wrong.local");

        var response = await PostProductAsync(token, "AUTH-WRONG-ISSUER");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ATokenForTheWrongClientIs401()
    {
        // Signature, issuer and lifetime all pass; the client_id check is what refuses it. Without
        // that check any token from any client of the same pool would be accepted.
        var token = TestTokens.Mint(admin: true, clientId: "another-client");

        var response = await PostProductAsync(token, "AUTH-WRONG-CLIENT");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnIdTokenIs401()
    {
        // An ID token has token_use "id". Cognito access tokens carry no aud, so audience validation
        // cannot tell the two apart — the token_use check is what does.
        var token = TestTokens.Mint(admin: true, tokenUse: "id");

        var response = await PostProductAsync(token, "AUTH-ID-TOKEN");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnUnsignedTokenIs401()
    {
        var token = TestTokens.Mint(admin: true, unsigned: true);

        var response = await PostProductAsync(token, "AUTH-UNSIGNED");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ASignedInNonAdminIs403OnWrites()
    {
        var token = TestTokens.Mint();

        var response = await PostProductAsync(token, "AUTH-NON-ADMIN");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A401StillCarriesTheCorrelationId()
    {
        // UseAuthentication runs after UseCorrelationId, so a rejected request is still traceable.
        // Leave the middleware out and the framework inserts authentication first, and this header
        // would be missing from exactly the responses an operator needs to correlate.
        var response = await PostProductAsync(token: null, "AUTH-CORRELATION");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Should().ContainKey(CorrelationIdMiddleware.HeaderName);
        response.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Should().ContainSingle()
            .Which.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task AnonymousReadsWork()
    {
        // The default client is an admin; create the product with it, then read with a bare one.
        var created = await fixture.Client.PostAsJsonAsync("/api/v1/products", Product("AUTH-PUBLIC-READ"));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await created.Content.ReadFromJsonAsync<ProductResponse>();

        using var bare = fixture.CreateClient();

        var list = await bare.GetAsync("/api/v1/products");
        list.StatusCode.Should().Be(HttpStatusCode.OK);

        var single = await bare.GetAsync($"/api/v1/products/{body!.Id}");
        single.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void TheAnonymousEndpointsAreExactlyThePublicTable()
    {
        // Read from the host's own endpoint list, so a new public endpoint — or a write endpoint
        // accidentally marked anonymous — breaks this test rather than slipping past it.
        using var scope = fixture.CreateScope();
        var source = scope.ServiceProvider.GetRequiredService<EndpointDataSource>();

        var anonymous = source.Endpoints
            .Where(e => e.Metadata.GetMetadata<AllowAnonymousAttribute>() is not null)
            .Select(e => ((RouteEndpoint)e).RoutePattern.RawText!)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        // The Development-only OpenAPI and Scalar surfaces are anonymous as a whole: OpenAPI's
        // route is parameterised by document name, and the Scalar UI brings its page route plus
        // three static assets. Pinning the exact set means a new anonymous endpoint anywhere —
        // or a write endpoint accidentally marked anonymous — breaks this test.
        anonymous.Should().Equal(
            "/api/v1/products/",
            "/api/v1/products/{id:guid}",
            "/health",
            "/openapi/{documentName}.json",
            "/scalar/favicon.svg",
            "/scalar/scalar.aspnetcore.js",
            "/scalar/scalar.js",
            "/scalar/{documentName?}");
    }
}
