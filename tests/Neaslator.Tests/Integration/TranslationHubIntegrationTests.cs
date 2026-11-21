using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.Messaging;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Persistence;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using WireMock.Server;
using WireMockRequest = WireMock.RequestBuilders.Request;
using WireMockResponse = WireMock.ResponseBuilders.Response;

namespace Neaslator.Tests.Integration;

/// <summary>
/// Full SignalR + PostgreSQL + Redis/Garnet + Identity WireMock integration tests for W0-S1:
/// 1. Anonymous connection rejected 401.
/// 2. Forged/expired hub token rejected 401.
/// 3. Cross-tenant JoinVenueGroup / JoinMenuGroup throws HubException and receives 0 events across 20 concurrent broadcasts.
/// 4. Warm-cache NeaventsAccess avoids redundant SQL and remote Identity lookups.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TranslationHubIntegrationTests : IAsyncLifetime
{
    private const string InternalKey = "integration-internal-key";
    private const string SigningKey = "integration-signing-key-with-at-least-32-bytes!";
    private static readonly TimeSpan EventWaitTimeout = TimeSpan.FromSeconds(15);

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();

#pragma warning disable CS0618
    private readonly IContainer _redis = new ContainerBuilder()
        .WithImage("redis:7-alpine")
        .WithPortBinding(6379, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
        .Build();
#pragma warning restore CS0618

    private WireMockServer _identity = null!;
    private HubFactory _factory = null!;
    private readonly SqlCommandCounter _sqlCounter = new();
    private readonly List<HubConnection> _connections = [];

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());
        _identity = WireMockServer.Start();

        string redisConn = $"{_redis.Hostname}:{_redis.GetMappedPublicPort(6379)},abortConnect=false";
        _factory = new HubFactory(_postgres.GetConnectionString(), redisConn, _identity.Url!, _sqlCounter);
        _ = _factory.Server;
    }

    public async Task DisposeAsync()
    {
        foreach (HubConnection conn in _connections)
            await conn.DisposeAsync();

        await _factory.DisposeAsync();
        _identity.Stop();
        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _redis.DisposeAsync().AsTask());
    }

    private static string MintToken(
        Ulid userId,
        Ulid tenantId,
        DateTimeOffset expiresAt,
        string signingKey = SigningKey,
        string? snapshotHeader = null)
    {
        string header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        Dictionary<string, object?> claims = new()
        {
            ["sub"] = userId.ToString(),
            ["org_id"] = tenantId.ToString(),
            ["org_role"] = "owner",
            ["iss"] = "neavents-identity",
            ["aud"] = "neavents-services",
            ["exp"] = expiresAt.ToUnixTimeSeconds(),
        };
        if (snapshotHeader is not null)
            claims["access_snapshot"] = snapshotHeader;

        string payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        byte[] sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes($"{header}.{payload}"));
        return $"{header}.{payload}.{Base64Url(sig)}";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private HubConnection BuildHubConnection(
        Action<HttpConnectionOptions>? configureOptions = null,
        string query = "")
    {
        Uri hubUri = new(_factory.Server.BaseAddress, $"/hubs/translation{query}");
        HubConnection connection = new HubConnectionBuilder()
            .WithUrl(hubUri, options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, ct) =>
                {
                    Microsoft.AspNetCore.TestHost.WebSocketClient ws = _factory.Server.CreateWebSocketClient();
                    if (configureOptions is not null)
                    {
                        ws.ConfigureRequest = req =>
                        {
                            foreach (KeyValuePair<string, string> kv in options.Headers)
                                req.Headers[kv.Key] = kv.Value;
                        };
                    }

                    return await ws.ConnectAsync(context.Uri, ct);
                };
                configureOptions?.Invoke(options);
            })
            .Build();

        _connections.Add(connection);
        return connection;
    }

    private HubConnection ConnectWithGateway(Ulid userId, Ulid tenantId, string? snapshotHeader = null) =>
        BuildHubConnection(options =>
        {
            options.Headers["X-Internal-Key"] = InternalKey;
            options.Headers["X-User-Id"] = userId.ToString();
            options.Headers["X-Tenant-Id"] = tenantId.ToString();
            options.Headers["X-Org-Role"] = "owner";
            if (snapshotHeader is not null)
                options.Headers["X-Access-Snapshot"] = snapshotHeader;
        });

    private HubConnection ConnectWithToken(string token) =>
        BuildHubConnection(
            options => options.Headers["Authorization"] = $"Bearer {token}",
            query: $"?access_token={Uri.EscapeDataString(token)}");

    [Fact]
    public async Task Anonymous_NegotiateAndWebSocketConnect_AreRejected401()
    {
        using HttpClient client = _factory.CreateClient();
        using HttpResponseMessage negotiate = await client.PostAsync("/hubs/translation/negotiate?negotiateVersion=1", null);
        negotiate.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        HubConnection anonymous = BuildHubConnection();
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => anonymous.StartAsync());
        ex.Message.Should().Contain("401");
    }

    [Fact]
    public async Task SpoofedGatewayHeadersWithoutInternalKey_AreRejected401()
    {
        using HttpClient client = _factory.CreateClient();
        using HttpRequestMessage negotiateReq = new(HttpMethod.Post, "/hubs/translation/negotiate?negotiateVersion=1");
        negotiateReq.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        negotiateReq.Headers.Add("X-Tenant-Id", Ulid.NewUlid().ToString());
        using HttpResponseMessage negotiateResp = await client.SendAsync(negotiateReq);
        negotiateResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        HubConnection spoofed = BuildHubConnection(options =>
        {
            options.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
            options.Headers["X-Tenant-Id"] = Ulid.NewUlid().ToString();
        });

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => spoofed.StartAsync());
        ex.Message.Should().Contain("401");
    }

    [Fact]
    public async Task ForgedOrExpiredHubToken_IsRejected401()
    {
        Ulid user = Ulid.NewUlid();
        Ulid tenant = Ulid.NewUlid();

        string forged = MintToken(user, tenant, DateTimeOffset.UtcNow.AddMinutes(5), signingKey: "forged-key-that-does-not-match-32b!");
        using HttpClient client = _factory.CreateClient();
        using HttpRequestMessage forgedNegotiate = new(HttpMethod.Post, "/hubs/translation/negotiate?negotiateVersion=1");
        forgedNegotiate.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", forged);
        using HttpResponseMessage forgedResp = await client.SendAsync(forgedNegotiate);
        forgedResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        HubConnection forgedConn = ConnectWithToken(forged);
        InvalidOperationException forgedEx = await Assert.ThrowsAsync<InvalidOperationException>(() => forgedConn.StartAsync());
        forgedEx.Message.Should().Contain("401");

        string expired = MintToken(user, tenant, DateTimeOffset.UtcNow.AddSeconds(-30));
        using HttpRequestMessage expiredNegotiate = new(HttpMethod.Post, "/hubs/translation/negotiate?negotiateVersion=1");
        expiredNegotiate.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", expired);
        using HttpResponseMessage expiredResp = await client.SendAsync(expiredNegotiate);
        expiredResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        HubConnection expiredConn = ConnectWithToken(expired);
        InvalidOperationException expiredEx = await Assert.ThrowsAsync<InvalidOperationException>(() => expiredConn.StartAsync());
        expiredEx.Message.Should().Contain("401");
    }

    [Fact]
    public async Task CrossTenantJoin_ThrowsHubException_AndReceivesZeroEventsAcross20ConcurrentBroadcasts()
    {
        Ulid tenantA = Ulid.NewUlid();
        Ulid tenantB = Ulid.NewUlid();
        Ulid menuA = Ulid.NewUlid();
        Ulid menuB = Ulid.NewUlid();

        await SeedSnapshotAsync(menuA, tenantA, tenantA);
        await SeedSnapshotAsync(menuB, tenantB, tenantB);

        string tokenA = MintToken(Ulid.NewUlid(), tenantA, DateTimeOffset.UtcNow.AddMinutes(5));
        HubConnection connA = ConnectWithToken(tokenA);
        HubConnection connB = ConnectWithGateway(Ulid.NewUlid(), tenantB);

        ConcurrentQueue<TranslationStatusNotification> receivedA = new();
        ConcurrentQueue<TranslationStatusNotification> receivedB = new();
        connA.On<TranslationStatusNotification>("TranslationStatus", n => receivedA.Enqueue(n));
        connB.On<TranslationStatusNotification>("TranslationStatus", n => receivedB.Enqueue(n));

        await Task.WhenAll(connA.StartAsync(), connB.StartAsync());

        // Tenant A attempting to subscribe to Tenant B's venue or menu must throw HubException.
        await Assert.ThrowsAsync<HubException>(() => connA.InvokeAsync("JoinVenueGroup", tenantB));
        await Assert.ThrowsAsync<HubException>(() => connA.InvokeAsync("JoinMenuGroup", menuB));
        await Assert.ThrowsAsync<HubException>(() => connA.InvokeAsync("JoinMenuGroup", tenantB));

        // Authorized joins succeed for each tenant's own groups.
        await connA.InvokeAsync("JoinVenueGroup", tenantA);
        await connA.InvokeAsync("JoinMenuGroup", menuA);
        await connB.InvokeAsync("JoinVenueGroup", tenantB);
        await connB.InvokeAsync("JoinMenuGroup", menuB);

        // Fire 20 concurrent broadcasts to Tenant B and 20 concurrent broadcasts to Tenant A.
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        TranslationNotifier notifier = scope.ServiceProvider.GetRequiredService<TranslationNotifier>();

        const int count = 20;
        Task[] broadcastsB = Enumerable.Range(0, count).Select(i =>
            notifier.NotifyOwnerAsync(tenantB, new TranslationStatusNotification(
                menuB, TranslationNotificationType.Completed, 2, 2, 0, $"b-{i}")))
            .ToArray();

        Task[] broadcastsA = Enumerable.Range(0, count).Select(i =>
            notifier.NotifyMenuAsync(menuA, new TranslationStatusNotification(
                menuA, TranslationNotificationType.Completed, 2, 2, 0, $"a-{i}")))
            .ToArray();

        await Task.WhenAll(broadcastsB.Concat(broadcastsA));

        bool settled = await EventuallyAsync(() => receivedA.Count >= count && receivedB.Count >= count);
        settled.Should().BeTrue("authorized subscribers must receive all 20 of their own broadcasts");

        receivedA.Should().HaveCount(count);
        receivedA.Should().OnlyContain(n => n.MenuId == menuA);
        receivedB.Should().HaveCount(count);
        receivedB.Should().OnlyContain(n => n.MenuId == menuB);
    }

    [Fact]
    public async Task WarmCache_NeaventsAccessAndGroupAuthorizer_AvoidRedundantSqlAndRemoteLookups()
    {
        Ulid userA = Ulid.NewUlid();
        Ulid tenantA = Ulid.NewUlid();
        Ulid venueA = Ulid.NewUlid();
        Ulid menuA = Ulid.NewUlid();

        await SeedSnapshotAsync(menuA, venueA, tenantA);

        string[] perms = ["menu.read"];
        string snapshotJson = JsonSerializer.Serialize(new AccessSnapshotDocument(
            tenantA.ToString(),
            userA.ToString(),
            "2.0",
            "assignments",
            "member",
            perms,
            [new AccessEntryDocument(AccessSnapshot.Encode(perms, perms), null)],
            Org: 0,
            Venues: new Dictionary<string, int> { [venueA.ToString()] = 0 },
            Events: new Dictionary<string, int>(),
            Devices: new Dictionary<string, int>(),
            StepUp: [],
            Features: []));

        _identity.Reset();
        _identity
            .Given(WireMockRequest.Create()
                .WithPath($"/internal/v1/access/snapshots/{tenantA}/{userA}")
                .UsingGet())
            .RespondWith(WireMockResponse.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(snapshotJson));

        _identity
            .Given(WireMockRequest.Create()
                .WithPath($"/internal/v1/venues/{venueA}")
                .UsingGet())
            .RespondWith(WireMockResponse.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new { orgId = tenantA.ToString() })));

        string snapshotHeader = AccessSnapshotHeader.Format(tenantA.ToString(), userA.ToString(), "2.0");
        HubConnection conn1 = ConnectWithGateway(userA, tenantA, snapshotHeader);
        await conn1.StartAsync();

        // Cold call populates L1 + Garnet caches.
        await conn1.InvokeAsync("JoinVenueGroup", venueA);
        await conn1.InvokeAsync("JoinMenuGroup", menuA);

        int sqlAfterCold = _sqlCounter.Count;
        int identityCallsAfterCold = _identity.LogEntries.Count();
        identityCallsAfterCold.Should().Be(1, "AccessSnapshot was fetched once and already knew venueA");

        // Warm calls on a second connection must execute 0 extra SQL queries and 0 Identity HTTP calls.
        HubConnection conn2 = ConnectWithGateway(userA, tenantA, snapshotHeader);
        await conn2.StartAsync();
        await conn2.InvokeAsync("JoinVenueGroup", venueA);
        await conn2.InvokeAsync("JoinMenuGroup", menuA);

        _sqlCounter.Count.Should().Be(sqlAfterCold, "warm Garnet cache must avoid SQL queries");
        _identity.LogEntries.Count().Should().Be(identityCallsAfterCold, "warm NeaventsAccess must avoid remote lookups");

        // Verify Garnet key exists and respects <= 2 colons.
        IConnectionMultiplexer garnet = _factory.Services.GetRequiredService<IConnectionMultiplexer>();
        string menuKey = TranslationGroupAuthorizer.MenuOwnerKey(menuA);
        menuKey.Count(c => c == ':').Should().BeLessThanOrEqualTo(2);
        (await garnet.GetDatabase().KeyExistsAsync(menuKey)).Should().BeTrue();
    }

    private async Task SeedSnapshotAsync(Ulid menuId, Ulid ownerId, Ulid tenantId)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
        db.MenuPublishSnapshots.Add(new MenuPublishSnapshot
        {
            MenuId = menuId,
            OwnerId = ownerId,
            TenantId = tenantId,
            SnapshotJson = "{}",
            PublishedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + EventWaitTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(50);
        }

        return condition();
    }

    private sealed class SqlCommandCounter : DbCommandInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class HubFactory(
        string postgresConn,
        string garnetConn,
        string identityUrl,
        SqlCommandCounter sqlCounter) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:NeaslatorDb", postgresConn);
            builder.UseSetting("ConnectionStrings:PostgresDirect", postgresConn);
            builder.UseSetting("ConnectionStrings:Garnet", garnetConn);
            builder.UseSetting("MenuService:InternalApiKey", InternalKey);
            builder.UseSetting("TokenExchange:SigningKey", SigningKey);
            builder.UseSetting("IdentityService:BaseUrl", identityUrl);
            builder.UseSetting("IdentityService:InternalApiKey", "identity-api-key");

            builder.ConfigureTestServices(services =>
            {
                // Avoid connecting to an external RabbitMQ broker or running background sweeps during Hub integration tests.
                List<ServiceDescriptor> hostedToRemove = services
                    .Where(d => d.ServiceType == typeof(IHostedService)
                        && (d.ImplementationType == typeof(QualityUpgradeJob)
                            || d.ImplementationType?.Namespace?.StartsWith("MassTransit", StringComparison.Ordinal) == true))
                    .ToList();

                foreach (ServiceDescriptor d in hostedToRemove)
                    services.Remove(d);

                services.RemoveAll<DbContextOptions<NeaslatorDbContext>>();
                services.AddDbContext<NeaslatorDbContext>(o =>
                    o.UseNpgsql(postgresConn).AddInterceptors(new InboxLockReadInterceptor(), sqlCounter));
            });
        }
    }
}
