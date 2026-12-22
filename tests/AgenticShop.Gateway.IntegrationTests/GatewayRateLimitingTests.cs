using FluentAssertions;
using System.Globalization;
using System.Net;

namespace AgenticShop.Gateway.IntegrationTests;

/// <summary>
/// The front door's rate limit, asserted through the real host: the 429 and what rides on it, the
/// health exemption, and — the reason the task exists — that the partition is the <b>resolved</b>
/// client: distinct trusted-forwarded clients get distinct buckets, and a spoofed header from an
/// untrusted peer moves nothing.
/// </summary>
/// <remarks>
/// Every test builds its own factory with a small permit limit; the shared <see cref="GatewayFixture"/>
/// deliberately lifts its limit instead, so the proxying assertions never ride on this behaviour.
/// The window is the shipped 60 seconds — the tests complete in milliseconds, so a rejected request
/// is always inside the window its predecessors opened, with no sleeps and no flakiness.
/// </remarks>
public sealed class GatewayRateLimitingTests : IAsyncLifetime
{
    private readonly StubDownstream _stub = new("catalog");

    public async Task InitializeAsync() => await _stub.StartAsync();

    public async Task DisposeAsync() => await _stub.StopAsync();

    [Fact]
    public async Task OverTheLimitTheDoorAnswers429WithRetryAfterAndACorrelationId()
    {
        await using var factory = CreateFactory(permitLimit: 3);
        using var client = factory.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            (await client.GetAsync("/api/v1/products")).StatusCode
                .Should().Be(HttpStatusCode.OK, $"request {i + 1} is inside the permit of 3");
        }

        var rejected = await client.GetAsync("/api/v1/products");

        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        rejected.Headers.RetryAfter.Should().NotBeNull(
            "the fixed window knows when it resets, and the client should not have to guess");
        rejected.Headers.GetValues("X-Correlation-Id").Should().ContainSingle(
            "a rejection is a normal short-circuited response: the correlation middleware sits in front of the limiter");
    }

    [Fact]
    public async Task HealthIsExemptWhileTheLimiterAroundItIsLive()
    {
        await using var factory = CreateFactory(permitLimit: 2);
        using var client = factory.CreateClient();

        // Far past the permit of 2 — a 429 here would pull the pod from Service endpoints under
        // load, turning one client's burst into an outage (the §8 rule the exemption exists for).
        for (var i = 0; i < 5; i++)
        {
            (await client.GetAsync("/health")).StatusCode
                .Should().Be(HttpStatusCode.OK, "probes must never see the limiter");
        }

        // And the exemption is path-shaped, not "the limiter is off": the API partition still
        // closes after its two permits.
        (await client.GetAsync("/api/v1/products")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/products")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/products")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task DistinctClientsBehindATrustedProxyGetDistinctBuckets()
    {
        // The peer is a TEST-NET address inside the configured trust list — the production shape:
        // a known proxy (nginx pod / ALB ENI) appended the real client to XFF. Loopback would not
        // prove the trust list is consulted: the framework trusts it implicitly.
        await using var factory = CreateFactory(permitLimit: 2, knownNetwork: "192.0.2.0/24", peer: ProxyPeer);
        using var client = factory.CreateClient();

        (await WithForwardedFor(client, "203.0.113.7")).Should().Be(HttpStatusCode.OK);
        (await WithForwardedFor(client, "203.0.113.7")).Should().Be(HttpStatusCode.OK);
        (await WithForwardedFor(client, "203.0.113.7")).Should().Be(HttpStatusCode.TooManyRequests);

        // A different client is untouched by the first one's burst — the whole point of
        // partitioning on the resolved IP rather than the proxy's.
        (await WithForwardedFor(client, "203.0.113.9")).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ASpoofedForwardedForFromAnUntrustedPeerDoesNotMoveThePartition()
    {
        // The trust list is non-empty but does NOT contain the peer: the middleware must consult
        // it and ignore the header. (An EMPTY list cannot carry this assertion — Program.cs
        // switches XFF processing off entirely in that shape, because an empty list was measured
        // to still honour the header. And the peer must not be loopback, which the framework
        // trusts implicitly — both facts measured by this task's first red run.) Were the header
        // honoured here, three claims would be three fresh buckets and none of these would 429.
        await using var factory = CreateFactory(permitLimit: 2, knownNetwork: "10.99.0.0/16", peer: ProxyPeer);
        using var client = factory.CreateClient();

        (await WithForwardedFor(client, "198.51.100.1")).Should().Be(HttpStatusCode.OK);
        (await WithForwardedFor(client, "198.51.100.2")).Should().Be(HttpStatusCode.OK);
        (await WithForwardedFor(client, "198.51.100.3")).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("RateLimiting:PermitLimit", "0", "PermitLimit")]
    [InlineData("RateLimiting:WindowSeconds", "-5", "WindowSeconds")]
    [InlineData("RateLimiting:KnownNetworks:0", "10.0.0.0/99", "KnownNetworks")]
    public async Task InvalidConfigurationFailsTheHostAtStartup(string key, string value, string expectedInMessage)
    {
        await using var factory = CreateFactory(permitLimit: 5, extraSettings: new() { [key] = value });

        var construction = () => factory.CreateClient();

        // §7: validate at startup, not on first use — a limiter running on values nobody meant is
        // either an outage or an open door.
        construction.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{expectedInMessage}*");
    }

    // --- Helpers ------------------------------------------------------------------------

    /// <summary>A non-loopback simulated proxy/client peer (TEST-NET-1) — loopback is trusted by
    /// ForwardedHeadersMiddleware implicitly, so trust-list behaviour needs a peer outside it.</summary>
    private static readonly IPAddress ProxyPeer = IPAddress.Parse("192.0.2.99");

    private GatewayApiFactory CreateFactory(
        int permitLimit,
        string? knownNetwork = null,
        Dictionary<string, string>? extraSettings = null,
        IPAddress? peer = null)
    {
        var settings = new Dictionary<string, string>
        {
            ["RateLimiting:PermitLimit"] = permitLimit.ToString(CultureInfo.InvariantCulture),
        };

        if (knownNetwork is not null)
        {
            settings["RateLimiting:KnownNetworks:0"] = knownNetwork;
        }

        foreach (var (key, value) in extraSettings ?? [])
        {
            settings[key] = value;
        }

        return new GatewayApiFactory(
            new Dictionary<string, string>
            {
                ["catalog"] = _stub.BaseUrl,
                ["stock"] = _stub.BaseUrl,
                ["ordering"] = _stub.BaseUrl,
            },
            settings,
            peer);
    }

    private static async Task<HttpStatusCode> WithForwardedFor(HttpClient client, string address)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/products");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", address);

        var response = await client.SendAsync(request);
        response.Dispose();

        return response.StatusCode;
    }
}
