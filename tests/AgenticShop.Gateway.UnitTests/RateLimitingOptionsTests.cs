using AgenticShop.Gateway;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace AgenticShop.Gateway.UnitTests;

/// <summary>
/// The startup contract of <see cref="RateLimitingOptions.Load"/>: the section is required, the
/// limits are positive, and every trust-list entry parses as a CIDR — or the host refuses to boot.
/// A limiter running on values nobody meant is either an outage (permit 0) or an open door, so the
/// failure belongs at startup (§7), with the offending key and value named in the message.
/// </summary>
public class RateLimitingOptionsTests
{
    [Fact]
    public void AValidSectionBinds()
    {
        var options = RateLimitingOptions.Load(Build(
            ("RateLimiting:PermitLimit", "100"),
            ("RateLimiting:WindowSeconds", "60"),
            ("RateLimiting:KnownNetworks:0", "10.244.0.0/16"),
            ("RateLimiting:KnownNetworks:1", "10.0.0.0/16")));

        options.PermitLimit.Should().Be(100);
        options.WindowSeconds.Should().Be(60);
        options.KnownNetworks.Should().Equal("10.244.0.0/16", "10.0.0.0/16");
    }

    [Fact]
    public void AnEmptyTrustListIsValid()
    {
        // The compose and `dotnet watch` shape: no proxy in front, the socket peer is the client.
        // Empty means "trust nobody to name the client", which is a decision, not a
        // misconfiguration. The shipped JSON spells it as an empty array, which binds exactly
        // like no entries at all.
        var options = RateLimitingOptions.Load(Build(
            ("RateLimiting:PermitLimit", "10"),
            ("RateLimiting:WindowSeconds", "30")));

        options.KnownNetworks.Should().BeEmpty();
    }

    [Fact]
    public void AMissingSectionFailsTheBoot()
    {
        var load = () => RateLimitingOptions.Load(Build());

        load.Should().Throw<InvalidOperationException>()
            .WithMessage("*RateLimiting*");
    }

    [Theory]
    [InlineData("0", "60", "PermitLimit")]
    [InlineData("-1", "60", "PermitLimit")]
    [InlineData("10", "0", "WindowSeconds")]
    [InlineData("10", "-5", "WindowSeconds")]
    public void NonPositiveLimitsFailTheBoot(string permit, string window, string expectedInMessage)
    {
        var load = () => RateLimitingOptions.Load(Build(
            ("RateLimiting:PermitLimit", permit),
            ("RateLimiting:WindowSeconds", window)));

        load.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{expectedInMessage}*");
    }

    [Fact]
    public void AMalformedTrustEntryFailsTheBootAndNamesItself()
    {
        var load = () => RateLimitingOptions.Load(Build(
            ("RateLimiting:PermitLimit", "10"),
            ("RateLimiting:WindowSeconds", "30"),
            ("RateLimiting:KnownNetworks:0", "10.0.0.0/16"),
            ("RateLimiting:KnownNetworks:1", "not-a-cidr")));

        load.Should().Throw<InvalidOperationException>()
            .WithMessage("*not-a-cidr*", "the operator must be able to find the offending entry from the message alone");
    }

    private static IConfiguration Build(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value))
            .Build();
}
