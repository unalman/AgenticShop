using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgenticShop.Ordering.Contracts;
using AgenticShop.Ordering.Data;
using AgenticShop.Ordering.Endpoints;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgenticShop.Ordering.IntegrationTests;

/// <summary>
/// Order ownership: the owner is the token's sub, another customer's order is indistinguishable
/// from one that does not exist, and the idempotency key belongs to the customer — the same key
/// text from two customers is two orders, not one shared order.
/// </summary>
[Collection("Ordering API")]
public sealed class OrderOwnershipTests(OrderingApiFixture fixture) : IAsyncLifetime
{
    private const string OtherCustomer = "another-customer";

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private HttpClient ClientFor(string? subject)
    {
        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestTokens.Mint(subject: subject));
        return client;
    }

    private async Task<Guid> PlaceAsync(HttpClient client, Guid productId, string key)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders")
        {
            Content = JsonContent.Create(new
            {
                lines = new[] { new { productId, quantity = 1 } }
            })
        };
        message.Headers.Add(OrderEndpoints.IdempotencyKeyHeader, key);

        var response = await client.SendAsync(message);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var body = await response.Content.ReadFromJsonAsync<OrderResponse>();
        return body!.Id;
    }

    private Guid AddProduct()
    {
        var productId = Guid.NewGuid();
        fixture.Catalog.WithProduct(productId, "Widget", 10.00m, "USD", isActive: true);
        return productId;
    }

    [Fact]
    public async Task AnotherCustomersOrderIs404()
    {
        var productId = AddProduct();
        var owner = fixture.Client;
        var orderId = await PlaceAsync(owner, productId, Guid.NewGuid().ToString("N"));

        using var stranger = ClientFor(OtherCustomer);
        var response = await stranger.GetAsync($"/api/v1/orders/{orderId}");

        // 404, not 403: a 403 would confirm the order exists, which is exactly what ownership
        // hides. The query filters on id and customer together, so there is no row to find.
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var own = await owner.GetAsync($"/api/v1/orders/{orderId}");
        own.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TheSameKeyFromTwoCustomersCreatesTwoOrders()
    {
        // Before ownership the key alone was the primary key, so the second customer would have
        // been shown the first customer's order — a cross-tenant leak wearing idempotency's clothes.
        var productId = AddProduct();
        const string sharedKey = "shared-key-text";

        var first = fixture.Client;
        using var second = ClientFor(OtherCustomer);

        var firstOrder = await PlaceAsync(first, productId, sharedKey);
        var secondOrder = await PlaceAsync(second, productId, sharedKey);

        secondOrder.Should().NotBe(firstOrder, "the same key text from two customers is two claims");

        (await first.GetAsync($"/api/v1/orders/{firstOrder}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await second.GetAsync($"/api/v1/orders/{secondOrder}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await first.GetAsync($"/api/v1/orders/{secondOrder}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await second.GetAsync($"/api/v1/orders/{firstOrder}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // And the first customer repeating their own key still replays their own order.
        var replay = await PlaceAsync(first, productId, sharedKey);
        replay.Should().Be(firstOrder);
    }

    [Fact]
    public async Task AValidTokenWithoutSubIs401OnRead()
    {
        var productId = AddProduct();
        var owner = fixture.Client;
        var orderId = await PlaceAsync(owner, productId, Guid.NewGuid().ToString("N"));

        using var noSub = ClientFor(subject: null);
        var response = await noSub.GetAsync($"/api/v1/orders/{orderId}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TheMigrationKeepsAnOrderAndAKeyThatExistedBeforeIt()
    {
        // A database of its own on the fixture's container, migrated to the migration before
        // AddCustomerOwnership, seeded the way the old schema allowed, then brought forward. The
        // rows must survive with the sentinel, and no database default may remain afterwards.
        var databaseName = "ownership_migration_" + Guid.NewGuid().ToString("N")[..8];

        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = admin.CreateCommand();
            create.CommandText = $"CREATE DATABASE {databaseName}";
            await create.ExecuteNonQueryAsync();
        }

        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Database = databaseName
        }.ConnectionString;

        var orderId = Guid.NewGuid();

        try
        {
            var options = new DbContextOptionsBuilder<OrderingDbContext>()
                .UseNpgsql(connectionString)
                .UseSnakeCaseNamingConvention()
                .Options;

            await using (var db = new OrderingDbContext(options))
            {
                await db.Database.MigrateAsync("20261202140533_AddOrderReofferCount");

                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO orders (id, order_number, status, currency, total_amount, placed_at_utc, reoffer_count)
                    VALUES ({0}, 'ORD-20261217-aaaaaaaa', 'Pending', 'USD', 10.00, now(), 0)
                    """, orderId);

                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO order_lines (id, order_id, product_id, product_name, unit_price, quantity)
                    VALUES ({0}, {1}, {2}, 'Legacy Widget', 10.00, 1)
                    """, Guid.NewGuid(), orderId, Guid.NewGuid());

                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO order_idempotency_keys (key, order_id, status_code, created_at_utc)
                    VALUES ('legacy-key', {0}, 202, now())
                    """, orderId);

                await db.Database.MigrateAsync();
            }

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync();

            await using (var command = verify.CreateCommand())
            {
                command.CommandText = "SELECT customer_id FROM orders WHERE id = @id";
                command.Parameters.AddWithValue("id", orderId);
                (await command.ExecuteScalarAsync()).Should().Be("legacy-unowned");
            }

            await using (var command = verify.CreateCommand())
            {
                command.CommandText = "SELECT customer_id FROM order_idempotency_keys WHERE key = 'legacy-key'";
                (await command.ExecuteScalarAsync()).Should().Be("legacy-unowned");
            }

            // The default was a backfill device, not a schema feature: it must be gone, so an
            // INSERT that forgot the column fails rather than silently writing an unowned row.
            await using (var command = verify.CreateCommand())
            {
                command.CommandText =
                    """
                    SELECT count(*) FROM information_schema.columns
                    WHERE table_name IN ('orders', 'order_idempotency_keys')
                      AND column_name = 'customer_id'
                      AND column_default IS NOT NULL
                    """;
                Convert.ToInt64(await command.ExecuteScalarAsync()).Should().Be(0);
            }

            // The primary key is the pair, under the unchanged name the handler branches on.
            await using (var command = verify.CreateCommand())
            {
                command.CommandText =
                    """
                    SELECT kcu.column_name
                    FROM information_schema.table_constraints tc
                    JOIN information_schema.key_column_usage kcu
                      ON kcu.constraint_name = tc.constraint_name
                     AND kcu.table_schema = tc.table_schema
                    WHERE tc.table_name = 'order_idempotency_keys'
                      AND tc.constraint_type = 'PRIMARY KEY'
                    ORDER BY kcu.ordinal_position
                    """;

                var columns = new List<string>();
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    columns.Add(reader.GetString(0));
                }

                columns.Should().Equal("customer_id", "key");
            }
        }
        finally
        {
            await using var admin = new NpgsqlConnection(fixture.ConnectionString);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS {databaseName} WITH (FORCE)";
            await drop.ExecuteNonQueryAsync();
        }
    }
}
