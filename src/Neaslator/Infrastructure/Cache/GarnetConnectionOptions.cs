using StackExchange.Redis;

namespace Neaslator.Infrastructure.Cache;

internal static class GarnetConnectionOptions
{
    public const string DefaultConnectionString = "localhost:6379";

    public static ConfigurationOptions Parse(string? connectionString)
    {
        ConfigurationOptions options = ConfigurationOptions.Parse(
            string.IsNullOrWhiteSpace(connectionString) ? DefaultConnectionString : connectionString);

        options.AbortOnConnectFail = false;
        options.SyncTimeout = 500;
        options.AsyncTimeout = 500;
        options.ConnectTimeout = 2000;
        options.ConnectRetry = 2;
        options.ReconnectRetryPolicy = new ExponentialRetry(500);

        return options;
    }
}
