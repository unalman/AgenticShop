using FluentAssertions;
using System.Net;
using System.Text.Json;

namespace AgenticShop.Gateway.IntegrationTests;

/// <summary>
/// The gateway's contract, asserted through the real host: it routes the three /api/v1 prefixes to
/// the right service, forwards identity and trace headers rather than consuming them, answers
/// nothing itself except a 404 for an unmatched path, a 502 for an unreachable cluster and its own
/// dependency-free /health — and, above all, never becomes an authentication point.
/// </summary>
/// <remarks>
/// The two propagation facts the task spec said to prove rather than assume live here: the
/// forwarded request carries <c>traceparent</c> whose trace id is the gateway's correlation id
/// (<see cref="TheCorrelationIdIsTheTraceIdAndTravelsOnTraceparent"/>), and the X-Forwarded-*
/// headers arrive appended (<see cref="ForwardedHeadersAreAppended"/>). Both are behaviours of the
/// YARP + HttpClient-instrumentation combination, not of our code, which is exactly why a library
/// upgrade could silently break them and why they are tests and not comments.
/// </remarks>
[Collection("Gateway")]
public sealed class GatewayProxyTests(GatewayFixture fixture)
{
    private const string TraceIdPattern = "^[0-9a-f]{32}$";

    [Theory]
    [InlineData("GET", "/api/v1/products?page=2", "catalog")]
    [InlineData("GET", "/api/v1/stock/2e1d7b9a-0000-4000-8000-000000000000", "stock")]
    [InlineData("POST", "/api/v1/orders", "ordering")]
    public async Task EachPrefixReachesItsOwnServiceWithMethodAndPathIntact(
        string method, string url, string expectedDestination)
    {
        // The catch-all routes preserve the full original path — the services' own route tables
        // start at /api/v1, so any rewrite here would 404 downstream.
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        var response = await fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var echo = await ReadEchoAsync(response);
        echo.Destination.Should().Be(expectedDestination);
        echo.Method.Should().Be(method);
        echo.Path.Should().Be(url.Split('?')[0]);
    }

    [Theory]
    [InlineData("/api/v1/unknown")]
    [InlineData("/")]
    [InlineData("/health/../../api/v1/nope")]
    public async Task AnUnmatchedPathIsTheGatewaysOwn404(string url)
    {
        // Parity with the services: an endpoint that does not exist is the framework's bare 404,
        // not a ProblemDetails document — AddProblemDetails maps exceptions, not missing routes.
        var response = await fixture.Client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TheAuthorizationHeaderArrivesVerbatim()
    {
        // Pass-through means the gateway neither reads nor rewrites the credential. The services
        // reject token_use "id" and check client_id themselves; anything the gateway did to this
        // header would be a second, divergent authentication implementation.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/stock/anything");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer header.payload.signature");

        var echo = await ReadEchoAsync(await fixture.Client.SendAsync(request));

        echo.Headers["authorization"].Should().Be("Bearer header.payload.signature");
    }

    [Fact]
    public async Task TheGatewayNeverAnswers401Itself()
    {
        // The behavioural guard for the pass-through decision: a tokenless request must reach the
        // downstream and be answered there. Were this to return the gateway's own 401, the side
        // doors (NodePort, port-forward, east-west) and the front door would enforce different
        // policies — the exact split the decision exists to prevent.
        var response = await fixture.Client.GetAsync("/api/v1/products");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the stub has no auth; only a downstream can refuse");
        response.Headers.WwwAuthenticate.Should().BeEmpty("a challenge from this process would mean it validates tokens");
    }

    [Fact]
    public async Task TheCorrelationIdIsTheTraceIdAndTravelsOnTraceparent()
    {
        var traceId = Guid.NewGuid().ToString("N");
        var parentId = Guid.NewGuid().ToString("N")[..16];

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/products");
        request.Headers.TryAddWithoutValidation("traceparent", $"00-{traceId}-{parentId}-01");

        var response = await fixture.Client.SendAsync(request);

        // A caller who joins a trace gets the same id back on the response header (§4.8: the
        // correlation id IS the W3C trace id, inbound traceparent included).
        response.Headers.GetValues("X-Correlation-Id").Should().ContainSingle().Which
            .Should().Be(traceId);

        var echo = await ReadEchoAsync(response);

        // The outbound hop continues the same trace — a new span (parent id may differ) under an
        // unchanged trace id. Without the HttpClient instrumentation this header is simply absent.
        echo.Headers["traceparent"].Should().StartWith($"00-{traceId}-");
    }

    [Fact]
    public async Task WithoutAnInboundTraceTheGatewayMintsOneAndPropagatesIt()
    {
        var response = await fixture.Client.GetAsync("/api/v1/products");

        var correlationId = response.Headers.GetValues("X-Correlation-Id").Should()
            .ContainSingle().Subject;
        correlationId.Should().MatchRegex(TraceIdPattern, "the id is a W3C trace id: 32 lowercase hex");

        var echo = await ReadEchoAsync(response);
        echo.Headers["traceparent"].Should().StartWith($"00-{correlationId}-");
    }

    [Fact]
    public async Task ForwardedHeadersAreAppended()
    {
        // YARP's default X-Forwarded transforms. Nothing in the repository reads these headers
        // today; what the test pins is that the hop does not silently drop the client's address
        // and scheme, which a future rate limiter or audit log would need.
        var echo = await ReadEchoAsync(await fixture.Client.GetAsync("/api/v1/products"));

        echo.Headers["x-forwarded-for"].Should().NotBeNullOrWhiteSpace();
        echo.Headers["x-forwarded-proto"].Should().Be("http");
    }

    [Fact]
    public async Task ADownstreamFailurePassesThroughUnchanged()
    {
        // The stub answers 500 with a plain-text body. The gateway must not reclassify it (its
        // handler never sees a downstream status), must not replace the body, and must still put
        // its own correlation id on the response so the failure is joinable from the front door.
        var response = await fixture.Client.GetAsync("/api/v1/products/42/boom");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync()).Should().Be("catalog said boom");
        response.Headers.GetValues("X-Correlation-Id").Should().ContainSingle()
            .Which.Should().MatchRegex(TraceIdPattern);
    }

    [Fact]
    public async Task AnUnreachableClusterAnswers502()
    {
        // A connection failure is the gateway's own to classify — there is no downstream response
        // to pass through. 502 is both YARP's default and the bucket §4.7 gives a failed
        // dependency. Port 9 (discard) has nothing listening on the loopback interface.
        await using var factory = new GatewayApiFactory(
            new Dictionary<string, string> { ["catalog"] = "http://127.0.0.1:9/" });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/products");

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    [Fact]
    public async Task HealthIsAnonymousProcessOnlyAndJson()
    {
        // Empty entries is the assertion with teeth: the gateway must not grow a downstream probe,
        // or its readiness would couple the front door to every service it routes to (§8).
        var response = await fixture.Client.GetAsync("/health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("status").GetString().Should().Be("Healthy");
        document.RootElement.GetProperty("entries").EnumerateObject().Should().BeEmpty();
    }

    // --- Helpers ------------------------------------------------------------------------

    private static async Task<StubEcho> ReadEchoAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the stub should have been reached");

        var json = await response.Content.ReadAsStringAsync();

        return JsonSerializer.Deserialize<StubEcho>(json, StubEcho.Options)
            ?? throw new InvalidOperationException($"the stub echo was not deserialisable: {json}");
    }

    private sealed class StubEcho
    {
        public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

        public string Destination { get; init; } = string.Empty;
        public string Method { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public string? Query { get; init; }
        public Dictionary<string, string?> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
