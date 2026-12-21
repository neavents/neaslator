using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Neavents.Messaging.Contracts.Translation;
using Neaslator.Domain.Entities;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using WireMock.Server;
using WireMockRequest = WireMock.RequestBuilders.Request;
using WireMockResponse = WireMock.ResponseBuilders.Response;

namespace Neaslator.Tests.EndToEnd;

[CollectionDefinition(Name)]
public sealed class EndToEndInfraCollection : ICollectionFixture<EndToEndFixture>
{
    public const string Name = "EndToEndInfra";
}

/// <summary>
/// Full-stack End-to-End test fixture running the real Neaslator <see cref="Program"/>
/// against real PostgreSQL, Microsoft Garnet, RabbitMQ (with delayed-message-exchange),
/// and 5 local WireMock HTTP stand-ins (DeepSeek, Gemini, OpenAI, MenuService, IdentityService).
/// Zero external network calls or paid LLM tokens are ever used.
/// </summary>
public sealed class EndToEndFixture : IAsyncLifetime
{
    public const string InternalKey = "e2e-internal-gateway-secret";
    public const string SigningKey = "e2e-hub-signing-key-with-at-least-32-bytes!";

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

    public WireMockServer DeepSeekMock { get; private set; } = null!;
    public WireMockServer GeminiMock { get; private set; } = null!;
    public WireMockServer OpenAiMock { get; private set; } = null!;
    public WireMockServer MenuServiceMock { get; private set; } = null!;
    public WireMockServer IdentityServiceMock { get; private set; } = null!;

    public WebApplicationFactory<Program> App { get; private set; } = null!;
    public IConnectionMultiplexer Garnet { get; private set; } = null!;
    public IBusControl TestBus { get; private set; } = null!;

    public ConcurrentQueue<MenuTranslationCompletedEvent> CompletedEvents { get; } = new();

    public string PostgresConnectionString => _postgres.GetConnectionString();
    public string GarnetConnectionString => $"{_garnet.Hostname}:{_garnet.GetMappedPublicPort(6379)},abortConnect=false";

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _garnet.StartAsync(), _rabbitMq.StartAsync());

        DeepSeekMock = WireMockServer.Start();
        GeminiMock = WireMockServer.Start();
        OpenAiMock = WireMockServer.Start();
        MenuServiceMock = WireMockServer.Start();
        IdentityServiceMock = WireMockServer.Start();

        Garnet = await ConnectionMultiplexer.ConnectAsync(GarnetConnectionString);

        // Start an independent MassTransit RabbitMQ bus to publish real events and observe
        // MenuTranslationCompletedEvent emitted by Program.cs's EF outbox.
        TestBus = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            cfg.Host(_rabbitMq.Hostname, _rabbitMq.GetMappedPublicPort(5672), "/", h =>
            {
                h.Username("guest");
                h.Password("guest");
            });
            cfg.ReceiveEndpoint("e2e-completed-observer", ep =>
            {
                ep.Handler<MenuTranslationCompletedEvent>(ctx =>
                {
                    CompletedEvents.Enqueue(ctx.Message);
                    return Task.CompletedTask;
                });
            });
        });
        await TestBus.StartAsync();

        App = new NeaslatorE2EFactory(
            PostgresConnectionString,
            GarnetConnectionString,
            _rabbitMq.Hostname,
            _rabbitMq.GetMappedPublicPort(5672),
            DeepSeekMock.Url!,
            GeminiMock.Url!,
            OpenAiMock.Url!,
            MenuServiceMock.Url!,
            IdentityServiceMock.Url!);

        _ = App.Server;

        // Seed deterministic active languages {tr, en, de, fr}
        await using AsyncServiceScope scope = App.Services.CreateAsyncScope();
        NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
        await db.SupportedLanguages.ExecuteDeleteAsync();
        db.SupportedLanguages.AddRange(
            new SupportedLanguage { Code = "tr", EnglishName = "Turkish", NativeName = "Türkçe", IsActive = true, SortOrder = 0 },
            new SupportedLanguage { Code = "en", EnglishName = "English", NativeName = "English", IsActive = true, SortOrder = 1 },
            new SupportedLanguage { Code = "de", EnglishName = "German", NativeName = "Deutsch", IsActive = true, SortOrder = 2 },
            new SupportedLanguage { Code = "fr", EnglishName = "French", NativeName = "Français", IsActive = true, SortOrder = 3 });
        await db.SaveChangesAsync();

        ResetAllMocksToHealthyDefaults();
    }

    public async Task DisposeAsync()
    {
        if (App is not null) await App.DisposeAsync();
        if (TestBus is not null) await TestBus.StopAsync();
        if (Garnet is not null) await Garnet.DisposeAsync();
        DeepSeekMock?.Stop();
        GeminiMock?.Stop();
        OpenAiMock?.Stop();
        MenuServiceMock?.Stop();
        IdentityServiceMock?.Stop();
        await Task.WhenAll(
            _postgres.DisposeAsync().AsTask(),
            _garnet.DisposeAsync().AsTask(),
            _rabbitMq.DisposeAsync().AsTask());
    }

    public void ResetAllMocksToHealthyDefaults()
    {
        DeepSeekMock.Reset();
        GeminiMock.Reset();
        OpenAiMock.Reset();
        MenuServiceMock.Reset();
        IdentityServiceMock.Reset();

        StubProviderSuccess(DeepSeekMock, "deepseek", "DS");
        StubProviderSuccess(GeminiMock, "gemini", "GM");
        StubProviderSuccess(OpenAiMock, "openai", "OA");
        StubHealthyModels(DeepSeekMock);
        StubHealthyModels(GeminiMock, "/models/gemini-3.1-flash-lite");
        StubHealthyModels(OpenAiMock);
        StubDefaultUnrestrictedIdentityPolicy();
    }

    public void StubDefaultUnrestrictedIdentityPolicy()
    {
        IdentityServiceMock
            .Given(WireMockRequest.Create()
                .WithPath("/internal/v1/owners/*/menu-defaults")
                .WithHeader("X-Api-Key", InternalKey)
                .UsingGet())
            .AtPriority(100)
            .RespondWith(WireMockResponse.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    orgId = (string?)null,
                    currency = "TRY",
                    language = "tr",
                    timezone = "Europe/Istanbul",
                    translationLanguages = (string[]?)null
                })));
    }

    public static void StubHealthyModels(WireMockServer server, string path = "/models")
    {
        server.Given(WireMockRequest.Create().WithPath(path).UsingGet())
            .RespondWith(WireMockResponse.Create().WithStatusCode(200).WithBody("{}"));
    }

    public static void StubProviderSuccess(WireMockServer server, string kind, string prefix)
    {
        if (kind == "gemini")
        {
            server.Given(WireMockRequest.Create().WithPath("/models/gemini-3.1-flash-lite:generateContent").UsingPost())
                .RespondWith(WireMockResponse.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(req => BuildGeminiBody(req.Body ?? string.Empty, prefix)));
            return;
        }

        server.Given(WireMockRequest.Create().WithPath("/chat/completions").UsingPost())
            .RespondWith(WireMockResponse.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(req => BuildOpenAiOrDeepSeekBody(req.Body ?? string.Empty, prefix)));
    }

    public static void StubProviderStatus(WireMockServer server, string kind, int statusCode, string body = "{\"error\":\"simulated\"}")
    {
        server.Reset();
        string path = kind == "gemini" ? "/models/gemini-3.1-flash-lite:generateContent" : "/chat/completions";
        server.Given(WireMockRequest.Create().WithPath(path).UsingPost())
            .RespondWith(WireMockResponse.Create()
                .WithStatusCode(statusCode)
                .WithHeader("Content-Type", "application/json")
                .WithBody(body));
        server.Given(WireMockRequest.Create().WithPath(kind == "gemini" ? "/models/gemini-3.1-flash-lite" : "/models").UsingGet())
            .RespondWith(WireMockResponse.Create().WithStatusCode(statusCode));
    }

    private static string BuildOpenAiOrDeepSeekBody(string requestBody, string prefix)
    {
        string inner = BuildEchoTranslationsJson(requestBody, prefix);
        return JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content = inner } } },
            usage = new { prompt_tokens = 120, completion_tokens = 40, prompt_cache_hit_tokens = 20, prompt_tokens_details = new { cached_tokens = 20 } }
        });
    }

    private static string BuildGeminiBody(string requestBody, string prefix)
    {
        string inner = BuildEchoTranslationsJson(requestBody, prefix);
        return JsonSerializer.Serialize(new
        {
            candidates = new[] { new { content = new { parts = new[] { new { text = inner } } } } },
            usageMetadata = new { promptTokenCount = 120, candidatesTokenCount = 40, cachedContentTokenCount = 10 }
        });
    }

    private static string BuildEchoTranslationsJson(string requestBody, string prefix)
    {
        using JsonDocument doc = JsonDocument.Parse(requestBody);
        string userContent = doc.RootElement.TryGetProperty("messages", out JsonElement msgs)
            ? msgs[1].GetProperty("content").GetString()!
            : doc.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString()!;

        string sysContent = doc.RootElement.TryGetProperty("messages", out JsonElement msgs2)
            ? msgs2[0].GetProperty("content").GetString()!
            : doc.RootElement.GetProperty("system_instruction").GetProperty("parts")[0].GetProperty("text").GetString()!;

        string targetLang = "xx";
        foreach (string line in sysContent.Split('\n'))
        {
            if (line.TrimStart().StartsWith("- Target language:", StringComparison.Ordinal))
                targetLang = line.Split(':')[^1].Trim();
        }

        using JsonDocument payloadDoc = JsonDocument.Parse(userContent);
        var items = payloadDoc.RootElement.GetProperty("items").EnumerateArray().Select(item =>
        {
            int id = item.GetProperty("id").GetInt32();
            string name = item.GetProperty("name").GetString() ?? "";
            return new
            {
                id,
                translated_name = $"[{prefix}:{targetLang}] {name}",
                translated_description = (string?)null
            };
        }).ToArray();

        return JsonSerializer.Serialize(new { translations = items });
    }

    public void StubEditorMenu(Ulid menuId, Ulid ownerId, Ulid tenantId, object smartMenuDto, int priority = 10)
    {
        string json = JsonSerializer.Serialize(new { smartMenuDto, detailsDto = new { } });
        MenuServiceMock
            .Given(WireMockRequest.Create()
                .WithPath($"/api/v1/editor/smartmenu/{menuId}")
                .WithHeader("X-Venue-Id", ownerId.ToString())
                .WithHeader("X-Tenant-Id", tenantId.ToString())
                .UsingGet())
            .AtPriority(priority)
            .RespondWith(WireMockResponse.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(json));
    }

    public void StubIdentityLanguages(Ulid ownerId, Ulid orgId, string[]? languages, int priority = 10)
    {
        IdentityServiceMock
            .Given(WireMockRequest.Create()
                .WithPath($"/internal/v1/owners/{ownerId}/menu-defaults")
                .WithHeader("X-Api-Key", InternalKey)
                .UsingGet())
            .AtPriority(priority)
            .RespondWith(WireMockResponse.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    orgId = orgId.ToString(),
                    currency = "TRY",
                    language = "tr",
                    timezone = "Europe/Istanbul",
                    translationLanguages = languages
                })));
    }

    public void StubIdentityVenue(Ulid venueId, Ulid orgId)
    {
        IdentityServiceMock
            .Given(WireMockRequest.Create()
                .WithPath($"/internal/v1/venues/{venueId}")
                .WithHeader("X-Api-Key", InternalKey)
                .UsingGet())
            .RespondWith(WireMockResponse.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new { orgId = orgId.ToString() })));
    }

    public HttpClient CreateClientWithHeaders(Ulid? userId = null, Ulid? tenantId = null, string? accountRole = null, bool includeInternalKey = true)
    {
        HttpClient client = App.CreateClient();
        if (includeInternalKey)
            client.DefaultRequestHeaders.Add("X-Internal-Key", InternalKey);
        if (userId is { } u)
            client.DefaultRequestHeaders.Add("X-User-Id", u.ToString());
        if (tenantId is { } t)
        {
            client.DefaultRequestHeaders.Add("X-Tenant-Id", t.ToString());
            if (accountRole is null)
            {
                client.DefaultRequestHeaders.Add("X-Org-Role", GatewayCaller.OwnerRole);
                client.DefaultRequestHeaders.Add("X-Entitlements", GatewayCaller.QrSmartMenuFeature);
            }
        }
        if (accountRole is not null)
            client.DefaultRequestHeaders.Add("X-Account-Role", accountRole);
        return client;
    }

    public HubConnection CreateHubConnection(Ulid userId, Ulid tenantId, bool useJwt = true, string? accountRole = null, DateTimeOffset? expiresAt = null)
    {
        string url = useJwt
            ? $"/hubs/translation?access_token={Uri.EscapeDataString(MintJwt(userId, tenantId, accountRole, expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(10)))}"
            : "/hubs/translation";

        return new HubConnectionBuilder()
            .WithUrl(new Uri(App.Server.BaseAddress, url), o =>
            {
                o.HttpMessageHandlerFactory = _ => App.Server.CreateHandler();
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (ctx, ct) =>
                {
                    Microsoft.AspNetCore.TestHost.WebSocketClient ws = App.Server.CreateWebSocketClient();
                    if (!useJwt)
                    {
                        ws.ConfigureRequest = req =>
                        {
                            req.Headers["X-Internal-Key"] = InternalKey;
                            req.Headers["X-User-Id"] = userId.ToString();
                            req.Headers["X-Tenant-Id"] = tenantId.ToString();
                            if (accountRole is not null)
                                req.Headers["X-Account-Role"] = accountRole;
                        };
                    }
                    return await ws.ConnectAsync(ctx.Uri, ct);
                };
            })
            .Build();
    }

    public static string MintJwt(Ulid userId, Ulid tenantId, string? accountRole = null, DateTimeOffset? expiresAt = null)
    {
        string h = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        Dictionary<string, object?> claims = new()
        {
            ["sub"] = userId.ToString(),
            ["org_id"] = tenantId.ToString(),
            ["org_role"] = "owner",
            ["iss"] = "neavents-identity",
            ["aud"] = "neavents-services",
            ["exp"] = (expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(10)).ToUnixTimeSeconds()
        };
        if (accountRole is not null)
            claims["account_role"] = accountRole;
        string p = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        byte[] sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningKey), Encoding.UTF8.GetBytes($"{h}.{p}"));
        return $"{h}.{p}.{Base64Url(sig)}";
    }

    private static string Base64Url(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async Task<MenuTranslationCompletedEvent?> WaitForCompletedEventAsync(Ulid menuId, Func<MenuTranslationCompletedEvent, bool>? predicate = null, TimeSpan? timeout = null)
    {
        using CancellationTokenSource cts = new(timeout ?? TimeSpan.FromSeconds(25));
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(30));
        while (true)
        {
            MenuTranslationCompletedEvent? match = CompletedEvents
                .LastOrDefault(e => e.MenuId == menuId && (predicate is null || predicate(e)));
            if (match is not null)
                return match;

            try
            {
                if (!await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                    return null;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    public static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan? timeout = null)
    {
        using CancellationTokenSource cts = new(timeout ?? TimeSpan.FromSeconds(15));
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

    public async Task<WebApplicationFactory<Program>> CreateIsolatedAppAsync(
        WireMockServer? ds = null,
        WireMockServer? gm = null,
        WireMockServer? oa = null,
        WireMockServer? menu = null,
        WireMockServer? identity = null,
        int rateLimitPermits = 5,
        int maxTextLength = 500,
        int maxPayloadBytes = 4096)
    {
        var factory = new NeaslatorE2EFactory(
            PostgresConnectionString,
            GarnetConnectionString,
            _rabbitMq.Hostname,
            _rabbitMq.GetMappedPublicPort(5672),
            (ds ?? DeepSeekMock).Url!,
            (gm ?? GeminiMock).Url!,
            (oa ?? OpenAiMock).Url!,
            (menu ?? MenuServiceMock).Url!,
            (identity ?? IdentityServiceMock).Url!,
            rateLimitPermits,
            maxTextLength,
            maxPayloadBytes,
            disableMassTransitConsumers: true);
        _ = factory.Server;
        await Task.CompletedTask;
        return factory;
    }

    private sealed class NeaslatorE2EFactory(
        string pgConn,
        string garnetConn,
        string rabbitHost,
        ushort rabbitPort,
        string deepSeekUrl,
        string geminiUrl,
        string openAiUrl,
        string menuUrl,
        string identityUrl,
        int rateLimitPermits = 5,
        int maxTextLength = 500,
        int maxPayloadBytes = 4096,
        bool disableMassTransitConsumers = false) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            _ = deepSeekUrl;
            if (disableMassTransitConsumers)
            {
                Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(builder, services =>
                {
                    List<ServiceDescriptor> mtHosted = services
                        .Where(d => d.ServiceType == typeof(IHostedService)
                            && (d.ImplementationType?.Name.Contains("MassTransitHostedService", StringComparison.Ordinal) == true
                                || d.ImplementationType?.Name.Contains("OutboxDeliveryService", StringComparison.Ordinal) == true))
                        .ToList();
                    foreach (ServiceDescriptor desc in mtHosted)
                        services.Remove(desc);
                });
            }
            builder.UseSetting("ConnectionStrings:NeaslatorDb", pgConn);
            builder.UseSetting("ConnectionStrings:PostgresDirect", pgConn);
            builder.UseSetting("ConnectionStrings:Garnet", garnetConn);
            builder.UseSetting("RabbitMq:Host", rabbitHost);
            builder.UseSetting("RabbitMq:Port", rabbitPort.ToString());
            builder.UseSetting("RabbitMq:Username", "guest");
            builder.UseSetting("RabbitMq:Password", "guest");
            builder.UseSetting("Messaging:UseQuorumQueues", "false");
            builder.UseSetting("MenuService:BaseUrl", menuUrl);
            builder.UseSetting("MenuService:InternalApiKey", InternalKey);
            builder.UseSetting("IdentityService:BaseUrl", identityUrl);
            builder.UseSetting("IdentityService:InternalApiKey", InternalKey);
            builder.UseSetting("TokenExchange:SigningKey", SigningKey);
            builder.UseSetting("Neaslator:Providers:Gemini:BaseUrl", geminiUrl);
            builder.UseSetting("Neaslator:Providers:Gemini:ApiKey", "gm-e2e-key");
            builder.UseSetting("Neaslator:Providers:Gemini:Tier", "Primary");
            builder.UseSetting("Neaslator:Providers:OpenAI:BaseUrl", openAiUrl);
            builder.UseSetting("Neaslator:Providers:OpenAI:ApiKey", "oa-e2e-key");
            builder.UseSetting("Neaslator:Providers:OpenAI:Tier", "Degraded");
            builder.UseSetting("Neaslator:OnDemand:MaxTextLength", maxTextLength.ToString());
            builder.UseSetting("Neaslator:OnDemand:MaxPayloadBytes", maxPayloadBytes.ToString());
            builder.UseSetting("Neaslator:OnDemand:RateLimitPermitLimit", rateLimitPermits.ToString());
            builder.UseSetting("Neaslator:OnDemand:RateLimitWindowSeconds", "60");
        }
    }
}
