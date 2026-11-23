using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Neaslator.Domain.Entities;
using Neaslator.Infrastructure.Messaging;
using Neaslator.Persistence;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace Neaslator.Tests.Hardening.Pillar3;

[CollectionDefinition(Name)]
public sealed class SharedInfraCollection : ICollectionFixture<SharedInfraFixture>
{
    public const string Name = "SharedInfra";
}

/// <summary>
/// Shared Testcontainers fixture for Pillar 3 real-infrastructure integration tests:
/// one PostgreSQL 16 instance, one Microsoft Garnet cache/backplane instance, and one
/// RabbitMQ broker with delayed-message-exchange support.
/// </summary>
public sealed class SharedInfraFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();

#pragma warning disable CS0618
    private readonly IContainer _garnet = new ContainerBuilder()
        .WithImage("ghcr.io/microsoft/garnet:latest")
        .WithPortBinding(6379, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(6379))
        .Build();
#pragma warning restore CS0618

    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("neavents-rabbitmq:latest")
        .WithUsername("guest")
        .WithPassword("guest")
        .Build();

    public string PostgresConnectionString => _postgres.GetConnectionString();
    public string GarnetConnectionString => $"{_garnet.Hostname}:{_garnet.GetMappedPublicPort(6379)},abortConnect=false";
    public string RabbitMqHost => _rabbitMq.Hostname;
    public ushort RabbitMqPort => _rabbitMq.GetMappedPublicPort(5672);

    public IConnectionMultiplexer Garnet { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(
            _postgres.StartAsync(),
            _garnet.StartAsync(),
            _rabbitMq.StartAsync());

        Garnet = await ConnectionMultiplexer.ConnectAsync(GarnetConnectionString);

        await using NeaslatorDbContext db = CreateDbContext();
        PostgresDirect direct = PostgresDirect.Create(PostgresConnectionString, null, "ConnectionStrings:NeaslatorDb");
        await db.MigrateWithAdvisoryLockAsync(direct, "neaslator-p3-tests");

        await db.SupportedLanguages.ExecuteDeleteAsync();
        db.SupportedLanguages.AddRange(
            new SupportedLanguage { Code = "tr", EnglishName = "Turkish", NativeName = "Türkçe", IsActive = true, SortOrder = 0 },
            new SupportedLanguage { Code = "en", EnglishName = "English", NativeName = "English", IsActive = true, SortOrder = 1 },
            new SupportedLanguage { Code = "de", EnglishName = "German", NativeName = "Deutsch", IsActive = true, SortOrder = 2 },
            new SupportedLanguage { Code = "fr", EnglishName = "French", NativeName = "Français", IsActive = true, SortOrder = 3 });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (Garnet is not null)
            await Garnet.DisposeAsync();

        await Task.WhenAll(
            _postgres.DisposeAsync().AsTask(),
            _garnet.DisposeAsync().AsTask(),
            _rabbitMq.DisposeAsync().AsTask());
    }

    public NeaslatorDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseNpgsql(PostgresConnectionString)
            .AddInterceptors(new InboxLockReadInterceptor())
            .Options);

    public static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        using CancellationTokenSource cts = new(timeout);
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(25));
        while (!predicate())
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                    return predicate();
            }
            catch (OperationCanceledException)
            {
                return predicate();
            }
        }
        return true;
    }

    public static async Task<bool> WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        using CancellationTokenSource cts = new(timeout);
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(25));
        while (!await predicate().ConfigureAwait(false))
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                    return await predicate().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return await predicate().ConfigureAwait(false);
            }
        }
        return true;
    }
}
