using AgenticShop.Shared.Authentication;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgenticShop.Shared.UnitTests;

/// <summary>
/// The startup contract of the shared authentication configuration: a missing or malformed value
/// stops the host naming the key, rather than producing a service that boots and then rejects
/// every request — or worse, accepts tokens it should not.
/// </summary>
public class ServiceAuthenticationTests
{
    private const string ValidIssuer = "https://cognito-idp.eu-central-1.amazonaws.com/eu-central-1_abc123";
    private const string ValidClientId = "client-123";
    private const string ValidSigningKey = "local_only_dev_signing_key_0123456789abcdef";

    [Fact]
    public void AMissingIssuerStopsStartupNamingTheKey()
    {
        var config = Config((ServiceAuthentication.ClientIdKey, ValidClientId));

        var act = () => ServiceAuthentication.RequireAuthSettings(
            config, new TestHostEnvironment(), NullLoggerFactory.Instance);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{ServiceAuthentication.IssuerKey}*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("ftp://issuer.example")]
    public void AMalformedIssuerStopsStartupNamingTheKey(string issuer)
    {
        var config = Config(
            (ServiceAuthentication.IssuerKey, issuer),
            (ServiceAuthentication.ClientIdKey, ValidClientId));

        var act = () => ServiceAuthentication.RequireAuthSettings(
            config, new TestHostEnvironment(), NullLoggerFactory.Instance);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{ServiceAuthentication.IssuerKey}*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AMissingClientIdStopsStartupNamingTheKey(string? clientId)
    {
        var config = Config(
            (ServiceAuthentication.IssuerKey, ValidIssuer),
            (ServiceAuthentication.ClientIdKey, clientId));

        var act = () => ServiceAuthentication.RequireAuthSettings(
            config, new TestHostEnvironment(), NullLoggerFactory.Instance);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{ServiceAuthentication.ClientIdKey}*");
    }

    [Fact]
    public void ATooShortSigningKeyStopsStartupNamingTheKey()
    {
        var config = Config(
            (ServiceAuthentication.IssuerKey, ValidIssuer),
            (ServiceAuthentication.ClientIdKey, ValidClientId),
            (ServiceAuthentication.SigningKeyKey, "too-short"));

        var act = () => ServiceAuthentication.RequireAuthSettings(
            config, new TestHostEnvironment(), NullLoggerFactory.Instance);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{ServiceAuthentication.SigningKeyKey}*");
    }

    [Fact]
    public void AValidConfigurationWithoutASigningKeyPasses()
    {
        // The Cognito shape: issuer and client, no symmetric key — RS256 against the issuer's
        // metadata.
        var config = Config(
            (ServiceAuthentication.IssuerKey, ValidIssuer),
            (ServiceAuthentication.ClientIdKey, ValidClientId));

        var act = () => ServiceAuthentication.RequireAuthSettings(
            config, new TestHostEnvironment(), NullLoggerFactory.Instance);

        act.Should().NotThrow();
    }

    [Fact]
    public void AValidConfigurationWithASigningKeyOfAtLeast32BytesPasses()
    {
        var config = Config(
            (ServiceAuthentication.IssuerKey, ValidIssuer),
            (ServiceAuthentication.ClientIdKey, ValidClientId),
            (ServiceAuthentication.SigningKeyKey, ValidSigningKey));

        var act = () => ServiceAuthentication.RequireAuthSettings(
            config, new TestHostEnvironment(), NullLoggerFactory.Instance);

        act.Should().NotThrow();
    }

    [Fact]
    public void ASigningKeyOutsideDevelopmentLogsOneWarning()
    {
        // A symmetric key in a deployed service is the local/test mode, not a real deployment.
        // The warning is the only signal an operator gets that tokens are not Cognito's.
        var config = Config(
            (ServiceAuthentication.IssuerKey, ValidIssuer),
            (ServiceAuthentication.ClientIdKey, ValidClientId),
            (ServiceAuthentication.SigningKeyKey, ValidSigningKey));
        var loggerFactory = new CollectingLoggerFactory();

        ServiceAuthentication.RequireAuthSettings(
            config, new TestHostEnvironment { EnvironmentName = "Production" }, loggerFactory);

        loggerFactory.Entries.Should().ContainSingle()
            .Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public void ASigningKeyInDevelopmentLogsNoWarning()
    {
        var config = Config(
            (ServiceAuthentication.IssuerKey, ValidIssuer),
            (ServiceAuthentication.ClientIdKey, ValidClientId),
            (ServiceAuthentication.SigningKeyKey, ValidSigningKey));
        var loggerFactory = new CollectingLoggerFactory();

        ServiceAuthentication.RequireAuthSettings(
            config, new TestHostEnvironment { EnvironmentName = "Development" }, loggerFactory);

        loggerFactory.Entries.Should().BeEmpty();
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value))
            .Build();

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "AgenticShop.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CollectingLoggerFactory : ILoggerFactory
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CollectingLogger(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class CollectingLogger(CollectingLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => owner.Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
