using System.Reflection;
using AgenticShop.Stock.Messaging;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace AgenticShop.Stock.UnitTests;

/// <summary>
/// That the replay worker refuses to boot on missing or nonsensical bounds, rather than starting a loop
/// that silently never replays anything.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is unit-tested and not left to the integration suite.</b> The failure is at startup, before
/// a broker exists: <c>RequireReplaySettings</c> runs as the first statement of <c>ExecuteAsync</c>. A
/// host that boots with a bad bound looks healthy and does nothing — every delivery rotated, none
/// replayed — which is the worst possible outcome for a recovery worker because nothing observable
/// changes. So the assertion belongs on the method, not on a running loop racing a timeout.
/// </para>
/// <para>
/// <c>AGENTS.md</c> §7: validate required configuration at startup, not on first use. The three keys are
/// required rather than defaulted for the reason the class remarks give, and each message names its own
/// key — an operator who sees only "Replay:MaxAttempts" knows which line to fix.
/// </para>
/// <para>
/// <b>The access modifier this test needs.</b> <c>RequireReplaySettings</c> and its
/// <c>ReplaySettings</c> record are <c>internal</c> to <c>AgenticShop.Stock</c>, and this assembly has no
/// <c>InternalsVisibleTo</c> — verified by grep across the repository, and consistent with
/// <see cref="LeafServiceBoundaryTests"/> in the integration project, which pins the referenced set. The
/// reflection below is therefore deliberate: reaching an internal member without widening its visibility
/// for the sake of a test. It fails loudly (not silently) if the method is renamed or its signature
/// changes, because the lookup throws.
/// </para>
/// </remarks>
public class DeadLetterReplaySettingsTests
{
    private static readonly MethodInfo RequireReplaySettings =
        typeof(DeadLetterReplay).GetMethod(
            "RequireReplaySettings",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
        ?? throw new InvalidOperationException(
            "DeadLetterReplay.RequireReplaySettings is gone or no longer static; the guard below must be " +
            "updated with it rather than left passing vacuously.");

    [Fact]
    public void CompleteConfigurationIsParsedIntoTheThreeBounds()
    {
        var settings = Read(new Dictionary<string, string?>
        {
            ["Replay:IntervalSeconds"] = "30",
            ["Replay:MaxAttempts"] = "3",
            ["Replay:MinAgeSeconds"] = "60"
        });

        // Read back positionally rather than by property: the record is internal too, so its members are
        // reached through the same reflection the call uses.
        Elapsed(settings, "Interval").Should().Be(TimeSpan.FromSeconds(30),
            "the interval is the pause between passes and is what keeps a hot DLQ from spinning");

        Number(settings, "MaxAttempts").Should().Be(3,
            "the attempt bound is the worker's own counter limit, not the broker's x-death count");

        Elapsed(settings, "MinAge").Should().Be(TimeSpan.FromSeconds(60),
            "a transient condition needs one quiet minute before it costs an attempt");
    }

    /// <summary>
    /// Zero is rejected as emphatically as absence, and for the operational reason in the message: a
    /// limit of zero rotates everything and replays nothing, which is indistinguishable from a worker
    /// that was never deployed.
    /// </summary>
    [Theory]
    [InlineData(null, null, null)]
    [InlineData("1", null, null)]
    [InlineData(null, "3", null)]
    [InlineData(null, null, "60")]
    [InlineData("0", "3", "60")]
    [InlineData("-1", "3", "60")]
    [InlineData("1", "0", "60")]
    [InlineData("1", "-2", "60")]
    [InlineData("1", "3", "-1")]
    public void IncompleteOrNonPositiveBoundsThrowNamingTheirOwnKey(
        string? interval, string? maxAttempts, string? minAge)
    {
        var values = new Dictionary<string, string?>();

        if (interval is not null)
        {
            values["Replay:IntervalSeconds"] = interval;
        }

        if (maxAttempts is not null)
        {
            values["Replay:MaxAttempts"] = maxAttempts;
        }

        if (minAge is not null)
        {
            values["Replay:MinAgeSeconds"] = minAge;
        }

        var action = () => Read(values);

        var failure = action.Should().Throw<InvalidOperationException>().Which;

        // Which key, named exactly as an operator would set it. Without this the message could name any
        // of the three and the test would still pass.
        var expected = FirstMissing(interval, maxAttempts, minAge);

        failure.Message.Should().Contain(expected,
            "startup must say which bound is wrong, since the environment variable to fix is per key");
    }

    [Fact]
    public void MinAgeOfZeroIsAcceptedBecauseImmediateReplayIsALegitimatePolicy()
    {
        var settings = Read(new Dictionary<string, string?>
        {
            ["Replay:IntervalSeconds"] = "1",
            ["Replay:MaxAttempts"] = "5",
            ["Replay:MinAgeSeconds"] = "0"
        });

        Elapsed(settings, "MinAge").Should().Be(TimeSpan.Zero,
            "zero means no waiting, which is what a test host wants and what the integration suite sets; " +
            "only a negative age is nonsense");
    }

    /// <summary>
    /// The shipped file satisfies the validator, so a change to <c>appsettings.json</c> that breaks the
    /// worker fails here rather than at boot in an environment nobody tests.
    /// </summary>
    [Fact]
    public void ShippedAppSettingsSatisfyTheValidator()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .Build();

        var settings = Invoke(configuration);

        Number(settings, "MaxAttempts").Should().BeGreaterThan(0);
        Elapsed(settings, "Interval").Should().BeGreaterThan(TimeSpan.Zero);
        Elapsed(settings, "MinAge").Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    private static object Read(Dictionary<string, string?> values) => Invoke(
        new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    private static object Invoke(IConfiguration configuration)
    {
        try
        {
            return RequireReplaySettings.Invoke(null, [configuration])!;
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
                $"ReplaySettings no longer exposes '{propertyName}'; update this guard rather than letting " +
                "it pass against a different shape.");

        return property.GetValue(settings)!;
    }

    /// <summary>
    /// Which key the validator is expected to name, given the first one checked in order.
    /// </summary>
    private static string FirstMissing(string? interval, string? maxAttempts, string? minAge)
    {
        if (interval is null || int.Parse(interval) <= 0)
        {
            return "Replay:IntervalSeconds";
        }

        if (maxAttempts is null || int.Parse(maxAttempts) <= 0)
        {
            return "Replay:MaxAttempts";
        }

        if (minAge is null || int.Parse(minAge) < 0)
        {
            return "Replay:MinAgeSeconds";
        }

        throw new InvalidOperationException("the case under test supplies a valid set; expected no throw");
    }
}
