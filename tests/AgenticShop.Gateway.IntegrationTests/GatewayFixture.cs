namespace AgenticShop.Gateway.IntegrationTests;

/// <summary>
/// Three stubs, one gateway, one client: the shape the assertions in <see cref="GatewayProxyTests"/>
/// run against. Per-collection so the fixture is built once and the tests inside it stay sequential.
/// </summary>
public sealed class GatewayFixture : IAsyncLifetime
{
    private readonly StubDownstream _catalog = new("catalog");
    private readonly StubDownstream _stock = new("stock");
    private readonly StubDownstream _ordering = new("ordering");
    private GatewayApiFactory? _factory;

    public HttpClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_catalog.StartAsync(), _stock.StartAsync(), _ordering.StartAsync());

        _factory = new GatewayApiFactory(
            new Dictionary<string, string>
            {
                ["catalog"] = _catalog.BaseUrl,
                ["stock"] = _stock.BaseUrl,
                ["ordering"] = _ordering.BaseUrl,
            },
            // These tests assert proxying, not limiting: the shared fixture lifts the permit far
            // above anything this collection sends, so a new proxy test can never drift into a
            // 429 because the suite grew. The limiter's own behaviour is asserted in
            // GatewayRateLimitingTests, against its own small-limit factories.
            new Dictionary<string, string>
            {
                ["RateLimiting:PermitLimit"] = "100000",
            });

        Client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();

        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await Task.WhenAll(_catalog.StopAsync(), _stock.StopAsync(), _ordering.StopAsync());
    }
}

[CollectionDefinition("Gateway")]
public sealed class GatewayCollection : ICollectionFixture<GatewayFixture>;
