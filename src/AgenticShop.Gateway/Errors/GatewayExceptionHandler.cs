using AgenticShop.Shared.Errors;

namespace AgenticShop.Gateway.Errors;

/// <summary>
/// The gateway's half of the error contract, which is nearly empty: it owns no domain, no database
/// and no DTOs, so every arm it can reach is one the shared skeleton already provides — the
/// <c>BadHttpRequestException</c> 4xx with its own status code, and the 500 fallthrough.
/// </summary>
/// <remarks>
/// <para>
/// A downstream failure never arrives here. YARP's forwarder absorbs transport failures and answers
/// <c>502</c> itself, and a downstream's own 4xx/5xx responses are proxied through byte-for-byte —
/// including their <c>X-Correlation-Id</c> and ProblemDetails bodies, which were classified by the
/// service that owns the domain. The gateway classifies nothing on anyone's behalf; that is the
/// pass-through decision (docs/tasks/06-yarp-gateway.md).
/// </para>
/// <para>
/// The two members below exist because the base declares them abstract, and the EF arms that call
/// them cannot fire without a <c>DbContext</c>. They are implemented rather than the base being
/// changed: the skeleton is shared with three services for which those arms are very reachable.
/// </para>
/// </remarks>
public sealed class GatewayExceptionHandler(ILogger<GatewayExceptionHandler> logger)
    : ProblemDetailsExceptionHandler(logger)
{
    protected override string ConcurrencyDetail =>
        "The resource was changed by another request. Reload it and try again.";

    protected override string UniqueViolationDetail(string? constraintName) => FallbackConflictDetail;
}
