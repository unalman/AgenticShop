using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace AgenticShop.Ordering.UnitTests;

/// <summary>
/// The shipped non-Development configuration must carry no symmetric signing key. A key outside
/// Development would switch a deployed service to validating local HS256 tokens instead of
/// Cognito's RS256 — the local/test mode leaking into a real deployment.
/// </summary>
public class AuthConfigurationTests
{
    [Fact]
    public void TheShippedAppsettingsCarriesNoSigningKey()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .Build();

        configuration["Auth:SigningKey"].Should().BeNull(
            "only appsettings.Development.json may carry the published local placeholder key");
    }
}
