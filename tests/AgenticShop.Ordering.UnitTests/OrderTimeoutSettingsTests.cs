using System.Reflection;
using AgenticShop.Ordering.Messaging;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace AgenticShop.Ordering.UnitTests;

/// <summary>
/// That the timeout worker refuses to boot on missing or nonsensical bounds, rather than starting a
/// backstop that silently never re-offers anything.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is unit-tested and not left to the integration suite.</b> The failure is at startup,
/// before a database matters: <c>RequireOrderTimeoutSettings</c> runs as the first statement of
/// <c>ExecuteAsync</c>, and <c>Program.cs</c> calls it after <c>Build()</c>. A host that boots with a
/// zero bound looks healthy and does nothing — every order permanently ineligible — which for a
/// backstop is indistinguishable from never having built one, so the assertion belongs on the method,
/// not on a running loop racing a timeout.
/// </para>
/// <para>
/// <c>AGENTS.md</c> §7: validate required configuration at startup, not on first use. The three keys
/// are required rather than defaulted, and each message names its own key — an operator who sees only
/// "OrderTimeout:MaxReoffers" knows which line to fix. Unlike Replay's <c>MinAgeSeconds</c>, where
/// zero is a legitimate policy ("no waiting"), every bound here must be strictly positive: a zero
/// interval spins, a zero timeout re-offers on placement, a zero max disables the worker.
/// </para>
/// <para>
/// <b>The access modifier this test needs.</b> <c>RequireOrderTimeoutSettings</c> and its
/// <c>OrderTimeoutSettings</c> record are <c>internal</c> to <c>AgenticShop.Ordering</c>, and this
/// assembly has no <c>InternalsVisibleTo</c>. The reflection below is therefore deliberate: reaching
/// an internal member without widening its visibility for the sake of a test. It fails loudly — not
/// silently — if the method is renamed or its signature changes, because the lookup throws. Same
/// pattern as <see cref="DeadLetterReplaySettingsTests"/>.
/// </para>
/// </remarks>
public class OrderTimeoutSettingsTests
{
    private static readonly MethodInfo RequireOrderTimeoutSettings =
        typeof(OrderTimeoutWorker).GetMethod(
            "RequireOrderTimeoutSettings",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException(
            "OrderTimeoutWorker.RequireOrderTimeoutSettings is gone or no longer static; the guard below " +
            "must be updated with it rather than left passing vacuously.");

    [Fact]
    public void CompleteConfigurationIsParsedIntoTheThreeBounds()
    {
        var settings = Read(new Dictionary<string, string?>
        {
            ["OrderTimeout:IntervalSeconds"] = "30",
            ["OrderTimeout:TimeoutSeconds"] = "300",
            ["OrderTimeout:MaxReoffers"] = "3"
        });

        // Read back positionally rather than by property: the record is internal too, so its members are
        // reached through the same reflection the call uses.
        Elapsed(settings, "Interval").Should().Be(TimeSpan.FromSeconds(30),
            "the interval is the pause between passes and is what keeps an idle scan from spinning");

        Elapsed(settings, "Timeout").Should().Be(TimeSpan.FromSeconds(300),
            "the timeout is T, the unit of the age-multiple schedule T, 2T, 3T");

        Number(settings, "MaxReoffers").Should().Be(3,
            "the bound is the worker's own count on the order, not anything borrowed from the broker");
    }

    /// <summary>
    /// Zero is rejected as emphatically as absence for all three keys, and for the operational reason in
    /// each message: any zero produces a host that boots, reports healthy and never re-offers (or
    /// re-offers instantly), which is the worst outcome for a backstop because nothing observable changes.
    /// </summary>
    [Theory]
    [InlineData(null, null, null)]
    [InlineData("1", null, null)]
    [InlineData(null, "300", null)]
    [InlineData(null, null, "3")]
    [InlineData("0", "300", "3")]
    [InlineData("-1", "300", "3")]
    [InlineData("1", "0", "3")]
    [InlineData("1", "-2", "3")]
    [InlineData("1", "300", "0")]
    [InlineData("1", "300", "-1")]
    public void IncompleteOrNonPositiveBoundsThrowNamingTheirOwnKey(
        string? interval, string? timeout, string? maxReoffers)
    {
        var values = new Dictionary<string, string?>();

        if (interval is not null)
        {
            values["OrderTimeout:IntervalSeconds"] = interval;
        }

        if (timeout is not null)
        {
            values["OrderTimeout:TimeoutSeconds"] = timeout;
        }

        if (maxReoffers is not null)
        {
            values["OrderTimeout:MaxReoffers"] = maxReoffers;
        }

        var action = () => Read(values);

        var failure = action.Should().Throw<InvalidOperationException>().Which;

        // Which key, named exactly as an operator would set it. Without this the message could name any
        // of the three and the test would still pass.
        var expected = FirstInvalid(interval, timeout, maxReoffers);

        failure.Message.Should().Contain(expected,
            "startup must say which bound is wrong, since the environment variable to fix is per key");
    }

    /// <summary>
    /// The shipped file satisfies the validator, so a change to <c>appsettings.json</c> that breaks the
    /// worker fails here rather than at boot in an environment nobody tests. Also pins the documented
    /// defaults, which the age-multiple reasoning in appsettings depends on.
    /// </summary>
    [Fact]
    public void ShippedAppSettingsSatisfyTheValidator()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .Build();

        var settings = Invoke(configuration);

        Elapsed(settings, "Interval").Should().Be(TimeSpan.FromSeconds(30));
        Elapsed(settings, "Timeout").Should().Be(TimeSpan.FromSeconds(300),
            "five minutes sits above every retry window in the pipeline; shortening it makes the " +
            "backstop race the normal path");
        Number(settings, "MaxReoffers").Should().Be(3);
    }

    private static object Read(Dictionary<string, string?> values) => Invoke(
        new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    private static object Invoke(IConfiguration configuration)
    {
        try
        {
            return RequireOrderTimeoutSettings.Invoke(null, [configuration])!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            // Reflection wraps whatever the method threw; the caller asserts on the real exception type.
            throw exception.InnerException;
        }
    }

    private static TimeSpan Elapsed(object settings, string propertyName)
    {
        var value = Property(settings, propertyName);

        return value.Should().BeOfType<TimeSpan>().Subject;
    }

    private static int Number(object settings, string propertyName)
    {
        var value = Property(settings, propertyName);

        return value.Should().BeOfType<int>().Subject;
    }

    private static object Property(object settings, string propertyName)
    {
        var property = settings.GetType().GetProperty(propertyName)
            ?? throw new InvalidOperationException(
                $"OrderTimeoutSettings no longer exposes '{propertyName}'; update this guard rather than " +
                "letting it pass against a different shape.");

        return property.GetValue(settings)!;
    }

    /// <summary>
    /// Which key the validator is expected to name, given the first one checked in order.
    /// </summary>
    private static string FirstInvalid(string? interval, string? timeout, string? maxReoffers)
    {
        if (interval is null || int.Parse(interval) <= 0)
        {
            return "OrderTimeout:IntervalSeconds";
        }

        if (timeout is null || int.Parse(timeout) <= 0)
        {
            return "OrderTimeout:TimeoutSeconds";
        }

        if (maxReoffers is null || int.Parse(maxReoffers) <= 0)
        {
            return "OrderTimeout:MaxReoffers";
        }

        throw new InvalidOperationException("the case under test supplies a valid set; expected no throw");
    }
}
