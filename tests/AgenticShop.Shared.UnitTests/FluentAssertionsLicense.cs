using System.Runtime.CompilerServices;
using FluentAssertions;

namespace AgenticShop.Shared.UnitTests;

/// <summary>
/// Accepts the Fluent Assertions community license at module load, before any test runs.
/// </summary>
/// <remarks>
/// The library prints its license banner to <see cref="Console.Out"/> on first use.
/// <c>ServiceLoggingTests</c> redirects the process-wide console to capture the formatter's output,
/// so under parallel load the banner can be printed inside a capture window and break the
/// one-event-one-line assertions. A module initializer runs before every test, which removes the
/// race instead of serialising the assembly around it. This project is non-commercial, so the
/// community license is the accepted one.
/// </remarks>
internal static class FluentAssertionsLicense
{
    [ModuleInitializer]
    internal static void Accept() => License.Accepted = true;
}
