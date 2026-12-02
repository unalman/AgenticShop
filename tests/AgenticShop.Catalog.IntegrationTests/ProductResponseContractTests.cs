using System.Text.Json;
using AgenticShop.Catalog.Contracts;
using FluentAssertions;

namespace AgenticShop.Catalog.IntegrationTests;

/// <summary>
/// The producer half of the Ordering↔Catalog product read contract: that <see cref="ProductResponse"/>
/// serialises with the camelCase field names Ordering's <c>CatalogProduct</c> reads.
/// </summary>
/// <remarks>
/// <para>
/// Ordering declares its own <c>CatalogProduct</c> record and deserialises Catalog's response into it
/// with <c>System.Net.Http.Json</c>'s default (<c>JsonSerializerDefaults.Web</c>, camelCase). The two
/// records live in assemblies that must not reference each other, so nothing at compile time connects
/// them. A field Catalog <i>renames</i> deserialises into a default rather than an error — a product
/// with no name — and an order line is snapshotted from it silently. This is the consumer-driven
/// contract guard for the HTTP read side, mirroring the messaging pair
/// (<c>StockEventContractTests</c> ↔ <c>OrderPlacedContractTests</c>).
/// </para>
/// <para>
/// <b>Two independent assertions on one wire format, not a shared fixture.</b> This side pins what
/// Catalog emits; Ordering's <c>CatalogProductContractTests</c> pins what it reads. A captured payload
/// both sides read would pass no matter how the format drifted, exactly as a shared PostgreSQL image
/// tag would. Keeping them independent means a rename fails the side that moved, naming the field.
/// Catalog configures no custom JSON policy, so <c>JsonSerializerDefaults.Web</c> here is exactly what
/// <c>Results.Ok(ProductResponse.From(product))</c> emits.
/// </para>
/// <para>
/// A plain class with no collection, like <c>ComposeConfigurationTests</c>: it serialises a record in
/// memory and needs neither PostgreSQL nor a broker, so it must not drag a container in behind it.
/// </para>
/// </remarks>
public sealed class ProductResponseContractTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static ProductResponse Sample() => new(
        Guid.Parse("6963107d-f9a8-4d2b-9a05-bfd44a3673dc"),
        "SKU-0001",
        "Widget",
        "A widget",
        19.99m,
        "USD",
        true,
        DateTimeOffset.Parse("2026-10-23T05:12:44.8123456+00:00"),
        DateTimeOffset.Parse("2026-10-23T05:12:44.8123456+00:00"));

    /// <summary>
    /// Every field Ordering's <c>CatalogProduct</c> depends on, asserted by name and value — Name above
    /// all, because a renamed name is the silent default the residual names.
    /// </summary>
    [Fact]
    public void TheProductResponseEmitsTheCamelCaseNamesOrderingReads()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(Sample(), Web));
        var root = document.RootElement;

        root.GetProperty("id").GetGuid().Should().Be(Guid.Parse("6963107d-f9a8-4d2b-9a05-bfd44a3673dc"));
        root.GetProperty("sku").GetString().Should().Be("SKU-0001");
        root.GetProperty("name").GetString().Should().Be("Widget");
        root.GetProperty("price").GetDecimal().Should().Be(19.99m);
        root.GetProperty("currency").GetString().Should().Be("USD");
        root.GetProperty("isActive").GetBoolean().Should().BeTrue();
    }

    /// <summary>
    /// Guards the policy, not just the values: a PascalCase or snake_case name would leave Ordering's
    /// camelCase read binding nothing, and the failure would be a default rather than an exception.
    /// </summary>
    [Fact]
    public void TheProductResponseDoesNotEmitPascalCaseOrSnakeCase()
    {
        var json = JsonSerializer.Serialize(Sample(), Web);

        foreach (var pascal in new[]
                 {
                     "\"Id\"", "\"Sku\"", "\"Name\"", "\"Price\"", "\"Currency\"", "\"IsActive\"",
                     "\"Description\"", "\"CreatedAtUtc\"", "\"UpdatedAtUtc\""
                 })
        {
            json.Should().NotContain(pascal,
                "the HTTP contract is camelCase; a PascalCase name binds nothing on Ordering's read");
        }

        foreach (var snake in new[] { "is_active", "created_at_utc", "updated_at_utc" })
        {
            json.Should().NotContain(snake,
                "snake_case would silently read as a default on the consumer rather than throwing");
        }
    }
}
