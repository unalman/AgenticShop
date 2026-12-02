namespace AgenticShop.Ordering.Clients;

/// <summary>
/// Ordering's own view of a Catalog product: the fields it needs to snapshot an order line and
/// nothing more. Declared here rather than shared, because there is deliberately no shared contract
/// assembly — a consumer owns the contract it depends on.
/// </summary>
/// <remarks>
/// Extra fields in Catalog's response are ignored on deserialisation. That is the right default for
/// a consumer-owned contract: Catalog may add a field without breaking Ordering. The mirror-image
/// risk — Catalog renaming one — is guarded by <c>CatalogProductContractTests</c> here and
/// <c>ProductResponseContractTests</c> in Catalog: two independent assertions on one wire format, so a
/// rename fails the side that moved. See <c>docs/DECISIONS.md</c> → "Consumer-driven contract tests
/// without a pact broker".
/// </remarks>
public sealed record CatalogProduct(
    Guid Id,
    string Sku,
    string Name,
    decimal Price,
    string Currency,
    bool IsActive);
