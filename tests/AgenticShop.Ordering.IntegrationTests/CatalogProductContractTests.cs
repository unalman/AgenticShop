using System.Text.Json;
using AgenticShop.Ordering.Clients;
using FluentAssertions;

namespace AgenticShop.Ordering.IntegrationTests;

/// <summary>
/// The consumer half of the Ordering↔Catalog product read contract: that <see cref="CatalogProduct"/>
/// reads the camelCase field names Catalog's <c>ProductResponse</c> emits, and that a rename or casing
/// drift reads as a silent default rather than an error.
/// </summary>
/// <remarks>
/// <para>
/// The two records live in assemblies that must not reference each other, so nothing at compile time
/// connects them. What connects them is JSON, and a copy can drift in a way no type checker sees: a
/// renamed property, a different casing policy. Every one of those deserialises successfully into
/// defaults, so the failure is an order line snapshotted with no name rather than an exception. This
/// mirrors <see cref="StockEventContractTests"/> for the HTTP read side; the producer half is Catalog's
/// <c>ProductResponseContractTests</c>.
/// </para>
/// <para>
/// <b>The payload is hand-written, not captured, and that is the point.</b> A captured payload would be
/// one shared fixture both sides read, which would pass no matter how the format drifted. This side
/// pins what Ordering reads against the names Catalog's own suite asserts it emits; the two assertions
/// are independent, so a rename fails the side that moved. <c>JsonSerializerDefaults.Web</c> is what
/// <c>CatalogClient.GetProductAsync</c> uses — it calls <c>ReadFromJsonAsync</c> with no explicit
/// options — and is deliberately not the messaging <c>OrderPlaced.JsonOptions</c>, which is a different
/// contract with its own policy.
/// </para>
/// <para>
/// A plain class with no collection, like <see cref="StockEventContractTests"/>: it deserialises in
/// memory and needs neither PostgreSQL nor a broker.
/// </para>
/// </remarks>
public sealed class CatalogProductContractTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A camelCase mirror of Catalog's <c>ProductResponse</c>, independent of Catalog's serializer. The
    /// extra fields (<c>description</c>, <c>createdAtUtc</c>, <c>updatedAtUtc</c>) are present to prove
    /// the consumer ignores what it does not declare rather than failing on it.
    /// </summary>
    private const string CatalogPayload =
        """
        {"id":"6963107d-f9a8-4d2b-9a05-bfd44a3673dc","sku":"SKU-0001","name":"Widget","description":"A widget","price":19.99,"currency":"USD","isActive":true,"createdAtUtc":"2026-10-23T05:12:44.8123456+00:00","updatedAtUtc":"2026-10-23T05:12:44.8123456+00:00"}
        """;

    /// <summary>
    /// Every field Ordering depends on, asserted — Name above all. This is also the non-vacuity guard:
    /// if the read policy drifted to bind nothing, Name would be null and this would fail.
    /// </summary>
    [Fact]
    public void TheContractReadsEveryFieldOrderingDependsOn()
    {
        var product = JsonSerializer.Deserialize<CatalogProduct>(CatalogPayload, Web);

        product.Should().NotBeNull();
        product!.Id.Should().Be(Guid.Parse("6963107d-f9a8-4d2b-9a05-bfd44a3673dc"));
        product.Sku.Should().Be("SKU-0001");
        product.Name.Should().Be("Widget", "a renamed name is the silent default this guard exists for");
        product.Price.Should().Be(19.99m);
        product.Currency.Should().Be("USD");
        product.IsActive.Should().BeTrue();
    }

    /// <summary>
    /// The failure shape the residual names: Catalog renames <c>Name</c> to <c>Title</c>, the read
    /// succeeds, and Name binds nothing. The fields that did not move still bind, which is what makes
    /// the drift partial and invisible rather than a loud parse error.
    /// </summary>
    [Fact]
    public void TheContractReadsARenamedNameAsASilentDefault()
    {
        const string renamed =
            """
            {"id":"6963107d-f9a8-4d2b-9a05-bfd44a3673dc","sku":"SKU-0001","title":"Widget","price":19.99,"currency":"USD","isActive":true}
            """;

        var product = JsonSerializer.Deserialize<CatalogProduct>(renamed, Web);

        product.Should().NotBeNull("unknown fields are ignored rather than rejected, which is its own risk");
        product!.Name.Should().BeNull(
            "a renamed field deserialises to a default, not an error — an order line would snapshot no name");
        product.Sku.Should().Be("SKU-0001",
            "the fields that did not move still bind, which is what makes the drift silent rather than loud");
    }

    /// <summary>
    /// A casing-policy drift reads as a default too. <c>isActive</c> is the one multi-word field whose
    /// snake_case form differs from its camelCase form, so it is the one that exposes the policy change;
    /// the single-word names bind either way, which is exactly why the drift is silent.
    /// </summary>
    [Fact]
    public void TheContractDoesNotReadASnakeCasedIsActive()
    {
        const string snake =
            """
            {"id":"6963107d-f9a8-4d2b-9a05-bfd44a3673dc","sku":"SKU-0001","name":"Widget","price":19.99,"currency":"USD","is_active":true}
            """;

        var product = JsonSerializer.Deserialize<CatalogProduct>(snake, Web);

        product.Should().NotBeNull();
        product!.IsActive.Should().BeFalse(
            "the camelCase contract must not read snake_case; if this ever binds true the policy drifted");
        product.Name.Should().Be("Widget",
            "single-word names are spelled identically in both casings, so they still bind — the drift is partial");
    }
}
