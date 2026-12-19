using FluentAssertions;
using Neaslator.Infrastructure.Cache;
using StackExchange.Redis;

namespace Neaslator.Tests.Infrastructure;

public sealed class GarnetConnectionOptionsTests
{
    [Theory]
    [InlineData("garnet.internal:6379")]
    [InlineData(null)]
    [InlineData("")]
    public void Parse_ConfiguresNonBlockingResilientGarnetOptions(string? raw)
    {
        ConfigurationOptions options = GarnetConnectionOptions.Parse(raw);

        options.AbortOnConnectFail.Should().BeFalse();
        options.SyncTimeout.Should().Be(500);
        options.AsyncTimeout.Should().Be(500);
        options.ConnectTimeout.Should().Be(2000);
        options.ConnectRetry.Should().Be(2);
        options.ReconnectRetryPolicy.Should().BeOfType<ExponentialRetry>();
        options.EndPoints.Should().NotBeEmpty();
    }
}
