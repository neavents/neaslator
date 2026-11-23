using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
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
using NSubstitute;

namespace Neaslator.Tests.Hardening.Pillar3;

[Collection(SharedInfraCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SignalRRealBackplaneTests(SharedInfraFixture infra)
{
    private const string InternalKey = "p3-hub-internal-key";
    private const string SigningKey = "p3-hub-signing-key-with-at-least-32-bytes!!";

    private WebApplicationFactory<Program> CreateFactory(IIdentityVenueClient? identityStub = null) =>
        new HubWebAppFactory(infra.PostgresConnectionString, infra.GarnetConnectionString, identityStub);

    [Fact]
    public async Task SignalR_ReconnectAndRejoin_ReceivesSubsequentNotifications_WhileCrossTenantStaysIsolated()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory();
        _ = factory.Server;

        Ulid tenantA = Ulid.NewUlid();
        Ulid tenantB = Ulid.NewUlid();
        Ulid menuA = Ulid.NewUlid();
        Ulid menuB = Ulid.NewUlid();

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            db.MenuPublishSnapshots.AddRange(
                new MenuPublishSnapshot { MenuId = menuA, OwnerId = tenantA, TenantId = tenantA, SnapshotJson = "{}", PublishedAt = DateTimeOffset.UtcNow },
                new MenuPublishSnapshot { MenuId = menuB, OwnerId = tenantB, TenantId = tenantB, SnapshotJson = "{}", PublishedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        string tokenA = MintJwt(Ulid.NewUlid(), tenantA);
        string tokenB = MintJwt(Ulid.NewUlid(), tenantB);

        ConcurrentQueue<TranslationStatusNotification> receivedA = new();
        ConcurrentQueue<TranslationStatusNotification> receivedB = new();

        HubConnection connA = BuildConn(factory, tokenA);
        connA.On<TranslationStatusNotification>("TranslationStatus", n => receivedA.Enqueue(n));
        await connA.StartAsync();
        await connA.InvokeAsync("JoinMenuGroup", menuA);

        // Cross-tenant join fails with HubException
        await Assert.ThrowsAsync<HubException>(() => connA.InvokeAsync("JoinMenuGroup", menuB));

        // Simulate disconnect + reconnect + rejoin
        await connA.StopAsync();
        await connA.StartAsync();
        await connA.InvokeAsync("JoinMenuGroup", menuA);

        HubConnection connB = BuildConn(factory, tokenB);
        connB.On<TranslationStatusNotification>("TranslationStatus", n => receivedB.Enqueue(n));
        await connB.StartAsync();
        await connB.InvokeAsync("JoinMenuGroup", menuB);

        await using (AsyncServiceScope notifyScope = factory.Services.CreateAsyncScope())
        {
            TranslationNotifier notifier = notifyScope.ServiceProvider.GetRequiredService<TranslationNotifier>();
            await notifier.NotifyMenuAsync(menuA, new TranslationStatusNotification(menuA, TranslationNotificationType.Completed, 2, 2, 0));
            await notifier.NotifyMenuAsync(menuB, new TranslationStatusNotification(menuB, TranslationNotificationType.Completed, 3, 3, 0));
        }

        bool settled = await SharedInfraFixture.WaitUntilAsync(
            () => receivedA.Count == 1 && receivedB.Count == 1,
            TimeSpan.FromSeconds(10));

        settled.Should().BeTrue();
        receivedA.Single().MenuId.Should().Be(menuA);
        receivedB.Single().MenuId.Should().Be(menuB);

        await connA.DisposeAsync();
        await connB.DisposeAsync();
    }

    [Fact]
    public async Task SignalR_NarrowedVenueScopeOverRealWebSocket_AllowsOwnVenueAndBlocksSiblingVenue()
    {
        Ulid tenant = Ulid.NewUlid();
        Ulid venueAllowed = Ulid.NewUlid();
        Ulid venueDenied = Ulid.NewUlid();

        IIdentityVenueClient identity = Substitute.For<IIdentityVenueClient>();
        identity.GetVenueOwnerAsync(venueAllowed, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.Found, tenant));
        identity.GetVenueOwnerAsync(venueDenied, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.Found, tenant));

        await using WebApplicationFactory<Program> factory = CreateFactory(identity);
        _ = factory.Server;

        HubConnection conn = BuildGatewayConn(factory, Ulid.NewUlid(), tenant, $"Venue:{venueAllowed}");
        await conn.StartAsync();

        await conn.InvokeAsync("JoinVenueGroup", venueAllowed);
        await Assert.ThrowsAsync<HubException>(() => conn.InvokeAsync("JoinVenueGroup", venueDenied));

        await conn.DisposeAsync();
    }

    private static HubConnection BuildConn(WebApplicationFactory<Program> factory, string jwt) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, $"/hubs/translation?access_token={Uri.EscapeDataString(jwt)}"), o =>
            {
                o.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (ctx, ct) =>
                {
                    Microsoft.AspNetCore.TestHost.WebSocketClient ws = factory.Server.CreateWebSocketClient();
                    return await ws.ConnectAsync(ctx.Uri, ct);
                };
            })
            .Build();

    private static HubConnection BuildGatewayConn(WebApplicationFactory<Program> factory, Ulid userId, Ulid tenantId, string venueScope) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, "/hubs/translation"), o =>
            {
                o.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (ctx, ct) =>
                {
                    Microsoft.AspNetCore.TestHost.WebSocketClient ws = factory.Server.CreateWebSocketClient();
                    ws.ConfigureRequest = req =>
                    {
                        req.Headers["X-Internal-Key"] = InternalKey;
                        req.Headers["X-User-Id"] = userId.ToString();
                        req.Headers["X-Tenant-Id"] = tenantId.ToString();
                        req.Headers["X-Venue-Scope"] = venueScope;
                    };
                    return await ws.ConnectAsync(ctx.Uri, ct);
                };
            })
            .Build();

    private static string MintJwt(Ulid userId, Ulid tenantId)
    {
        string h = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        string p = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = userId.ToString(),
            org_id = tenantId.ToString(),
            org_role = "owner",
            iss = "neavents-identity",
            aud = "neavents-services",
            exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()
        }));
        byte[] sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningKey), Encoding.UTF8.GetBytes($"{h}.{p}"));
        return $"{h}.{p}.{Base64Url(sig)}";
    }

    private static string Base64Url(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class HubWebAppFactory(string pgConn, string garnetConn, IIdentityVenueClient? identityOverride) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:NeaslatorDb", pgConn);
            builder.UseSetting("ConnectionStrings:PostgresDirect", pgConn);
            builder.UseSetting("ConnectionStrings:Garnet", garnetConn);
            builder.UseSetting("MenuService:InternalApiKey", InternalKey);
            builder.UseSetting("TokenExchange:SigningKey", SigningKey);

            builder.ConfigureTestServices(services =>
            {
                List<ServiceDescriptor> hostedToRemove = services
                    .Where(d => d.ServiceType == typeof(IHostedService)
                        && (d.ImplementationType == typeof(QualityUpgradeJob)
                            || d.ImplementationType?.Namespace?.StartsWith("MassTransit", StringComparison.Ordinal) == true))
                    .ToList();
                foreach (ServiceDescriptor d in hostedToRemove)
                    services.Remove(d);

                if (identityOverride is not null)
                {
                    services.RemoveAll<IIdentityVenueClient>();
                    services.AddSingleton(identityOverride);
                }

                services.RemoveAll<DbContextOptions<NeaslatorDbContext>>();
                services.AddDbContext<NeaslatorDbContext>(o =>
                    o.UseNpgsql(pgConn).AddInterceptors(new InboxLockReadInterceptor()));
            });
        }
    }
}
