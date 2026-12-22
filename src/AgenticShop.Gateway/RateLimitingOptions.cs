using System.Net;

namespace AgenticShop.Gateway;

/// <summary>
/// The front door's rate-limit configuration: a fixed window per resolved client IP, and the list
/// of proxy networks whose <c>X-Forwarded-For</c> entries are trusted to name that client.
/// </summary>
/// <remarks>
/// <para>
/// The section is required and validated at startup, in the <c>RequireConnectionString</c> style
/// the services established (§7): a limiter that silently fell back to defaults would be
/// indistinguishable from a misconfigured one, and the failure mode of a rate limiter is either
/// rejecting legitimate traffic or admitting all of it — both want a boot failure, not a guess.
/// </para>
/// <para>
/// <see cref="KnownNetworks"/> is the security-critical half. Behind nginx or an ALB the socket
/// peer is the proxy, so the partition key must come from the <c>X-Forwarded-For</c> the proxy
/// appended — and an XFF from any other peer is attacker-controlled text. <c>Program.cs</c> clears
/// the <c>ForwardedHeaders</c> framework defaults (which trust loopback) and trusts exactly these
/// networks, so a spoofed header can neither mint a fresh bucket nor escape one. An empty list
/// means "no proxy in front": the socket peer itself is the client — the compose and
/// <c>dotnet watch</c> shapes. kind names its pod CIDR (the nginx controller's pods), EKS the VPC
/// CIDR (the ALB's ENIs); the chart feeds both via <c>RateLimiting__KnownNetworks__N</c>.
/// </para>
/// </remarks>
public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary>Requests admitted per client IP per window before the door answers 429.</summary>
    public int PermitLimit { get; init; }

    /// <summary>The fixed window's length. The boundary artifact — up to twice the permits across
    /// a seam — is the accepted cost of the two-knob algorithm (docs/tasks/07-rate-limiting.md).</summary>
    public int WindowSeconds { get; init; }

    /// <summary>CIDR blocks whose XFF entries are trusted. Empty: trust no proxy.</summary>
    public IReadOnlyList<string> KnownNetworks { get; init; } = [];

    /// <summary>
    /// Binds and validates, throwing with an actionable message on anything the host could not
    /// honour. Called twice by design: against <c>builder.Configuration</c> when the limiter is
    /// registered, and against <c>app.Configuration</c> after <c>Build()</c>, so the merged
    /// configuration a real deployment supplies is the one held to the contract.
    /// </summary>
    public static RateLimitingOptions Load(IConfiguration configuration)
    {
        var options = configuration.GetSection(SectionName).Get<RateLimitingOptions>()
            ?? throw new InvalidOperationException(
                $"Configuration section '{SectionName}' is required: PermitLimit, WindowSeconds and " +
                "KnownNetworks (empty is valid, absent is not).");

        if (options.PermitLimit <= 0)
        {
            throw new InvalidOperationException(
                $"{SectionName}:PermitLimit must be a positive number of requests per window; got {options.PermitLimit}.");
        }

        if (options.WindowSeconds <= 0)
        {
            throw new InvalidOperationException(
                $"{SectionName}:WindowSeconds must be a positive window length; got {options.WindowSeconds}.");
        }

        foreach (var network in options.KnownNetworks)
        {
            // Validated here rather than at first use: ForwardedHeadersOptions would throw the same
            // way, but a boot failure that names the section and the entry is one the operator can
            // fix from the message alone.
            if (!IPNetwork.TryParse(network, out _))
            {
                throw new InvalidOperationException(
                    $"{SectionName}:KnownNetworks entry '{network}' is not a valid CIDR block (expected e.g. 10.244.0.0/16).");
            }
        }

        return options;
    }
}
