using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Neaslator.Features.TranslateMenu;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.Auth;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.MenuData;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using Neaslator.ServiceDefaults;
using Polly;
using Polly.Retry;
using Polly.Timeout;
using Serilog;
using StackExchange.Redis;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Features.Admin;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Features.OnDemandTranslation;
using Neaslator.Features.TranslationStatus;
using Neaslator.Features.RetryFailedTranslations;
using Neaslator.Features.ProviderHealth;
using Neaslator.Features.TranslationMemoryStats;
using Polly.CircuitBreaker;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls("http://0.0.0.0:5300");

builder.AddNeaslatorLogging();

builder.Services.AddNeaslatorDbContext(builder.Configuration.GetConnectionString("NeaslatorDb"));

// Two routes to the same database: "NeaslatorDb" carries request traffic and is what a connection
// pooler would sit in front of, and "PostgresDirect" is what session advisory locks are taken on —
// the startup migration and the quality-upgrade sweep. They hold the same value until a pooler is
// actually deployed; PostgresDirect proves at startup that whichever it ends up being can hold a
// session lock, and refuses to start the service if it cannot.
builder.Services.AddSingleton(PostgresDirect.Create(
    builder.Configuration.GetConnectionString("NeaslatorDb"),
    builder.Configuration.GetConnectionString(PostgresDirect.ConnectionStringKey),
    "ConnectionStrings:NeaslatorDb"));

// The read seam. Singleton because it owns the built options and a lag sample and has no
// per-request state; see ReadReplica for which reads may use it and, more importantly, which may
// not. Unset means "the same server as writes", which is correct where there are no replicas.
builder.Services.AddSingleton(ReadReplica.Create(
    builder.Configuration.GetConnectionString("NeaslatorDb"),
    builder.Configuration.GetConnectionString("PostgresRead")));

builder.Services.AddSingleton<IConnectionMultiplexer>(sp =>
    ConnectionMultiplexer.Connect(builder.Configuration.GetConnectionString("Garnet") ?? "localhost:6379"));

builder.Services.AddScoped<TranslationCache>();
builder.Services.AddScoped<ITranslationCache>(sp => sp.GetRequiredService<TranslationCache>());
builder.Services.AddSingleton<DistributedTranslationLock>();

builder.Services.Configure<DeepSeekOptions>(builder.Configuration.GetSection("Neaslator:Providers:DeepSeek"));
builder.Services.PostConfigure<DeepSeekOptions>(opts =>
{
    if (string.IsNullOrWhiteSpace(opts.ApiKey))
        opts.ApiKey = Environment.GetEnvironmentVariable("NEASLATOR_DEEPSEEK_API_KEY");
});

builder.Services.Configure<GeminiOptions>(builder.Configuration.GetSection("Neaslator:Providers:Gemini"));
builder.Services.PostConfigure<GeminiOptions>(opts =>
{
    if (string.IsNullOrWhiteSpace(opts.ApiKey))
        opts.ApiKey = Environment.GetEnvironmentVariable("NEASLATOR_GEMINI_API_KEY");
});

builder.Services.Configure<OpenAiOptions>(builder.Configuration.GetSection("Neaslator:Providers:OpenAI"));
builder.Services.PostConfigure<OpenAiOptions>(opts =>
{
    if (string.IsNullOrWhiteSpace(opts.ApiKey))
        opts.ApiKey = Environment.GetEnvironmentVariable("NEASLATOR_OPENAI_API_KEY");
});

builder.Services.Configure<OnDemandTranslationOptions>(builder.Configuration.GetSection("Neaslator:OnDemand"));
builder.Services.AddSingleton<TenantOnDemandRateLimiter>();

builder.Services.AddHttpClient<DeepSeekProvider>((sp, client) =>
{
    DeepSeekOptions opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DeepSeekOptions>>().Value;
    string baseUrl = string.IsNullOrWhiteSpace(opts.BaseUrl) ? DeepSeekOptions.DefaultBaseUrl : opts.BaseUrl;
    client.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
    if (!string.IsNullOrWhiteSpace(opts.ApiKey))
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", opts.ApiKey);
});

builder.Services.AddHttpClient<GeminiProvider>((sp, client) =>
{
    GeminiOptions opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<GeminiOptions>>().Value;
    string baseUrl = string.IsNullOrWhiteSpace(opts.BaseUrl) ? GeminiOptions.DefaultBaseUrl : opts.BaseUrl;
    client.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
});

builder.Services.AddHttpClient<OpenAiProvider>((sp, client) =>
{
    OpenAiOptions opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenAiOptions>>().Value;
    string baseUrl = string.IsNullOrWhiteSpace(opts.BaseUrl) ? OpenAiOptions.DefaultBaseUrl : opts.BaseUrl;
    client.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
});

builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(150));
builder.Services.Configure<MassTransitHostOptions>(o => o.StopTimeout = TimeSpan.FromSeconds(140));

builder.Services.AddTransient<ITranslationProvider>(sp => sp.GetRequiredService<DeepSeekProvider>());
builder.Services.AddTransient<ITranslationProvider>(sp => sp.GetRequiredService<GeminiProvider>());
builder.Services.AddTransient<ITranslationProvider>(sp => sp.GetRequiredService<OpenAiProvider>());

builder.Services.AddSingleton<IProviderRateGate>(sp =>
{
    DeepSeekOptions ds = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DeepSeekOptions>>().Value;
    GeminiOptions gm = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<GeminiOptions>>().Value;
    OpenAiOptions oa = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenAiOptions>>().Value;
    return new ProviderRateGate(new Dictionary<string, ProviderRateLimitConfig>(StringComparer.OrdinalIgnoreCase)
    {
        ["deepseek"] = new(ds.MaxConcurrentRequests, ds.RequestsPerMinute),
        ["gemini"] = new(gm.MaxConcurrentRequests, gm.RequestsPerMinute),
        ["openai"] = new(oa.MaxConcurrentRequests, oa.RequestsPerMinute)
    });
});

builder.Services.AddSingleton<ProviderHealthRegistry>(sp =>
{
    TimeProvider clock = sp.GetRequiredService<TimeProvider>();
    var registry = new ProviderHealthRegistry(clock);
    DeepSeekOptions ds = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DeepSeekOptions>>().Value;
    GeminiOptions gm = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<GeminiOptions>>().Value;
    OpenAiOptions oa = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenAiOptions>>().Value;

    registry.Register("deepseek", ds.Tier, ds.Model, !string.IsNullOrWhiteSpace(ds.ApiKey) || !string.Equals(ds.BaseUrl.TrimEnd('/'), DeepSeekOptions.DefaultBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase),
        sp.GetRequiredKeyedService<CircuitBreakerStateProvider>("deepseek-cb"));
    registry.Register("gemini", gm.Tier, gm.Model, gm.IsConfigured,
        sp.GetRequiredKeyedService<CircuitBreakerStateProvider>("gemini-cb"));
    registry.Register("openai", oa.Tier, oa.Model, oa.IsConfigured,
        sp.GetRequiredKeyedService<CircuitBreakerStateProvider>("openai-cb"));
    return registry;
});

foreach (string providerKey in new[] { "deepseek", "gemini", "openai" })
{
    string key = providerKey;
    builder.Services.AddKeyedSingleton($"{key}-cb", new CircuitBreakerStateProvider());
    builder.Services.AddKeyedSingleton<ResiliencePipeline<TranslationBatchResult>>($"{key}-pipeline", (sp, _) =>
        ProviderResilienceFactory.CreatePipeline(
            key,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredKeyedService<CircuitBreakerStateProvider>($"{key}-cb"),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger($"Neaslator.Providers.{key}")));
}

builder.Services.AddScoped<IReadOnlyList<ProviderRegistration>>(sp =>
{
    DeepSeekOptions ds = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DeepSeekOptions>>().Value;
    GeminiOptions gm = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<GeminiOptions>>().Value;
    OpenAiOptions oa = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenAiOptions>>().Value;

    return
    [
        new ProviderRegistration
        {
            Provider = sp.GetRequiredService<DeepSeekProvider>(),
            Pipeline = sp.GetRequiredKeyedService<ResiliencePipeline<TranslationBatchResult>>("deepseek-pipeline"),
            CircuitStateProvider = sp.GetRequiredKeyedService<CircuitBreakerStateProvider>("deepseek-cb"),
            IsAvailable = ds.IsConfigured
        },
        new ProviderRegistration
        {
            Provider = sp.GetRequiredService<GeminiProvider>(),
            Pipeline = sp.GetRequiredKeyedService<ResiliencePipeline<TranslationBatchResult>>("gemini-pipeline"),
            CircuitStateProvider = sp.GetRequiredKeyedService<CircuitBreakerStateProvider>("gemini-cb"),
            IsAvailable = gm.IsConfigured
        },
        new ProviderRegistration
        {
            Provider = sp.GetRequiredService<OpenAiProvider>(),
            Pipeline = sp.GetRequiredKeyedService<ResiliencePipeline<TranslationBatchResult>>("openai-pipeline"),
            CircuitStateProvider = sp.GetRequiredKeyedService<CircuitBreakerStateProvider>("openai-cb"),
            IsAvailable = oa.IsConfigured
        }
    ];
});

builder.Services.AddScoped<TranslationRouter>(sp => new TranslationRouter(
    sp.GetRequiredService<IReadOnlyList<ProviderRegistration>>(),
    sp.GetRequiredService<ILogger<TranslationRouter>>(),
    sp.GetRequiredService<ProviderHealthRegistry>(),
    sp.GetRequiredService<IProviderRateGate>()));
builder.Services.AddScoped<ITranslationRouter>(sp => sp.GetRequiredService<TranslationRouter>());

builder.Services.AddScoped<TranslationPipeline>();

builder.Services.AddNeaslatorTelemetry(builder.Configuration);

builder.Services.AddMassTransit(cfg =>
{
    cfg.AddConsumer<MenuPublishedConsumer>();
    cfg.AddConsumer<MenuTranslationRequestedConsumer>();
    cfg.AddConsumer<StartTranslationConsumer>(c => c.UseConcurrentMessageLimit(4));
    cfg.AddConsumer<Neaslator.Infrastructure.LanguagePolicy.TranslationLanguageSettingsChangedConsumer>();
    cfg.AddConsumer<Neaslator.Infrastructure.LanguagePolicy.TranslationEntitlementsRebuiltConsumer>();

    // Transactional outbox and inbox. This service had NEITHER.
    //
    // Outbound: an integration event is now written to the outbox in the same transaction as the row
    // it describes. Before this, neaslator saved and then called the broker as a separate, unretried
    // step — anything interrupting that gap lost the event permanently with no record it existed.
    //
    // Inbound: the inbox deduplicates redelivery. RabbitMQ redelivers on connection loss, on a
    // consumer that faults after its work has landed, and on each configured retry. Without it,
    // StartTranslationConsumer re-ran a whole translation — real money at a translation provider —
    // every time a message came back.
    cfg.AddEntityFrameworkOutbox<NeaslatorDbContext>(o =>
    {
        o.UsePostgres();
        o.UseBusOutbox();
    });

    // The INBOX half, which AddEntityFrameworkOutbox does NOT provide on its own — it registers the
    // outbox services and enables UseBusOutbox for the send side only. Putting an inbox on a receive
    // endpoint takes UseEntityFrameworkOutbox on the endpoint. That exact misunderstanding left
    // identity, subscription and messaging with zero inbox filters on every endpoint for a long time
    // (task #10), which is why this is a separate, explicit call and why the test asserts it against
    // the running bus rather than against this source.
    bool useQuorumQueues = builder.Configuration.GetValue("Messaging:UseQuorumQueues", true);

    cfg.AddConfigureEndpointsCallback((registrationContext, _, endpointConfigurator) =>
    {
        endpointConfigurator.UseEntityFrameworkOutbox<NeaslatorDbContext>(registrationContext);

        // QUORUM, NOT CLASSIC.
        //
        // A classic queue lives on exactly one node: lose the node and the queue is
        // unavailable, lose its disk and the messages are gone. Mirrored queues were the old
        // answer and were removed in RabbitMQ 4.0, so on 4.x a quorum queue is the only
        // replication available at all. A publish is confirmed once a majority of replicas
        // have written it to disk, which is slower per message and is the right trade for
        // menu publishes, billing sagas and email sends every time.
        //
        // The broker also defaults to quorum, and both belong. The broker setting covers
        // anything that forgets to ask; asking here means a queue's durability is visible
        // where the queue is declared rather than only in infrastructure configuration
        // sitting in another repository.
        //
        // Messaging:UseQuorumQueues exists because queue type is FIXED AT DECLARATION.
        // Against a broker that already holds a classic queue of the same name, declaring it
        // quorum fails with PRECONDITION_FAILED and the endpoint does not start. That is the
        // correct failure — it says the cut-over has not happened — but it would take the
        // development estate down on the next rebuild, so docker-compose.yml sets it false
        // until those queues are drained. Kubernetes gets a new broker with no queues on it,
        // so there the cut-over is free.
        if (useQuorumQueues && endpointConfigurator is IRabbitMqReceiveEndpointConfigurator rabbitEndpoint)
        {
            rabbitEndpoint.SetQuorumQueue();
        }
    });

    cfg.UsingRabbitMq((context, rabbit) =>
    {
        string host = builder.Configuration["RabbitMq:Host"] ?? "localhost";
        ushort port = builder.Configuration.GetValue<ushort>("RabbitMq:Port", 5672);
        string username = builder.Configuration["RabbitMq:Username"] ?? "guest";
        string password = builder.Configuration["RabbitMq:Password"] ?? "guest";

        rabbit.Host(host, port, "/", h =>
        {
            h.Username(username);
            h.Password(password);
            // Stated, not inherited. MassTransit enables publisher confirmations for
            // RabbitMQ by default, and every service in this estate was relying on that
            // default without a line of code saying so — two of them called a
            // ConfigurePublisherConfirmations helper that took a timeout and returned the
            // configurator UNTOUCHED, which read as configuration and configured nothing.
            //
            // It matters for the outbox. An unconfirmed publish is one the broker may
            // never have accepted, and for an outboxed message that means the row
            // committed and the event did not — the exact failure the outbox exists to
            // rule out. A library default is not somewhere to keep that guarantee.
            h.PublisherConfirmation = true;
        });

        rabbit.UseDelayedMessageScheduler();

        // No retry policy was configured, so the first transient failure dead-lettered the
        // message permanently. StartTranslationConsumer reads the menu from menu-service over
        // HTTP; restarting menu-api during a publish produced a single "Connection refused" and
        // the translation was lost — it never came back when menu-api returned seconds later.
        //
        // Immediate retries cover a blip. Delayed redelivery releases the message back to the
        // broker between attempts, so a dependency that is genuinely restarting has minutes to
        // come back without this consumer holding a thread. Only after both are exhausted does
        // the message reach _error, which is what the publish-spine smoke asserts on.
        rabbit.UseMessageRetry(r => r.Interval(3, TimeSpan.FromSeconds(5)));
        rabbit.UseDelayedRedelivery(r => r.Intervals(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(10)));

        rabbit.ConfigureEndpoints(context);
    });
});

builder.Services.AddNeaslatorHealthChecks(builder.Configuration);

builder.Services.AddHttpClient<IMenuDataProvider, HttpMenuDataProvider>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["MenuService:BaseUrl"] ?? "http://menu-api:8080");

    // Service credentials for menu-service's TrustedHeader scheme. neaslator reads the EDITOR
    // endpoint (it needs the do-not-translate flags the public projection drops), which is
    // authenticated — so the shared secret is required, not optional. It reaches menu-api
    // directly rather than through the gateway, so nothing else would vouch for it.
    string serviceUserId = builder.Configuration["MenuService:ServiceUserId"] ?? "neaslator-service";
    client.DefaultRequestHeaders.Add("X-User-Id", serviceUserId);

    string? internalKey = builder.Configuration["MenuService:InternalApiKey"];
    if (!string.IsNullOrWhiteSpace(internalKey))
        client.DefaultRequestHeaders.Add("X-Internal-Key", internalKey);
});

builder.Services.AddHttpClient<Neaslator.Infrastructure.LanguagePolicy.ITranslationLanguagePolicySource,
    Neaslator.Infrastructure.LanguagePolicy.IdentityTranslationLanguagePolicySource>(client =>
{
    if (builder.Configuration["IdentityService:BaseUrl"] is { Length: > 0 } identity)
        client.BaseAddress = new Uri(identity);
    client.Timeout = TimeSpan.FromSeconds(5);

    // identity's /internal reads X-Api-Key, not X-Internal-Key. The estate shares one internal key, so the menu-service
    // key stands in until neaslator-secrets carries its own.
    if ((builder.Configuration["IdentityService:InternalApiKey"] ?? builder.Configuration["MenuService:InternalApiKey"]) is { Length: > 0 } key)
        client.DefaultRequestHeaders.Add("X-Api-Key", key);
});

// SignalR groups are per-SERVER unless a backplane says otherwise, and TranslationNotifier
// sends exclusively to groups — venue:{ownerId} and menu:{menuId}.
//
// So with one replica this works and with two it silently stops: the dashboard connects to
// whichever pod the load balancer picked and joins its group there, the translation runs on
// whichever pod took the request, and Clients.Group(...) on that pod finds no members. No
// error is raised on either side. The progress bar simply never moves, and the run it is
// reporting on completes normally — which makes it look like a frontend bug.
//
// Garnet speaks the Redis protocol and is already a dependency, so the backplane costs
// nothing new to run. The channel prefix keeps it off media-service's traffic on the same
// instance; without one, two services' SignalR messages share a namespace.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<HubTokenValidator>();
builder.Services
    .AddAuthentication(NeaslatorAuthenticationDefaults.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, NeaslatorAuthenticationHandler>(
        NeaslatorAuthenticationDefaults.SchemeName, _ => { });
builder.Services.AddAuthorization();

builder.Services.AddHttpClient(IdentityVenueClient.HttpClientName, client =>
{
    if (builder.Configuration["IdentityService:BaseUrl"] is { Length: > 0 } identity)
        client.BaseAddress = new Uri(identity);
    client.Timeout = TimeSpan.FromSeconds(5);

    if ((builder.Configuration["IdentityService:InternalApiKey"] ?? builder.Configuration["MenuService:InternalApiKey"]) is { Length: > 0 } key)
        client.DefaultRequestHeaders.Add("X-Api-Key", key);
});
builder.Services.AddScoped<IIdentityVenueClient>(sp =>
{
    HttpClient client = sp.GetRequiredService<IHttpClientFactory>().CreateClient(IdentityVenueClient.HttpClientName);
    return new IdentityVenueClient(client, sp.GetRequiredService<ILogger<IdentityVenueClient>>());
});
builder.Services.AddSingleton(sp =>
{
    IHttpClientFactory factory = sp.GetRequiredService<IHttpClientFactory>();
    return new AccessSnapshotClient(
        sp.GetService<IConnectionMultiplexer>(),
        IdentityVenueClient.SnapshotFallback(factory));
});
builder.Services.AddScoped<ITranslationGroupAuthorizer, TranslationGroupAuthorizer>();

builder.Services.AddSignalR()
    .AddStackExchangeRedis(
        builder.Configuration.GetConnectionString("Garnet") ?? "localhost:6379",
        options =>
        {
            options.Configuration.ChannelPrefix = RedisChannel.Literal("neavents:neaslator");

            // Do not make startup depend on the cache being up. Without this, a Garnet that is
            // slow to come up takes the whole service down with it, and translation is useful
            // long before progress reporting is.
            options.Configuration.AbortOnConnectFail = false;
        });
builder.Services.AddScoped<TranslationNotifier>();

builder.Services.AddSingleton<QualityUpgradeTracker>();
builder.Services.AddHostedService<QualityUpgradeJob>();
builder.Services.AddOpenApi();

WebApplication app = builder.Build();

// Apply pending migrations on boot.
//
// This service had NO migration step. Three migrations existed in source and exactly ONE —
// InitialCreate, from 14 June — had ever reached the database. The schema froze there, so
// AddMassTransitInboxOutbox never ran, so OutboxState did not exist, so every publish staged
// through UseBusOutbox() failed at SaveChangesAsync. Neaslator could not emit a single integration
// event: that is why translations never reached KV, and why menu.smart_menu_translations held one
// row while qrmenu-edge sat waiting on MenuTranslationCompleted.
//
// Advisory-locked because every service here migrates against the same Postgres on boot with no
// coordination, and replicas start together. See MigrationLockExtensions for the four incidents
// that pattern exists to prevent.
using (IServiceScope scope = app.Services.CreateScope())
{
    NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
    await db.MigrateWithAdvisoryLockAsync(
        scope.ServiceProvider.GetRequiredService<PostgresDirect>(), "neaslator", logger: app.Logger);
}


app.UseMiddleware<Neaslator.Observability.TelemetryEnrichmentMiddleware>();
app.UseSerilogRequestLogging();

// Everything below except /, /health and the hub requires the shared gateway secret. This service
// enforced nothing before, and its container publishes a port. See InternalKeyMiddleware.
app.UseMiddleware<Neaslator.InternalKeyMiddleware>();

app.UseAuthentication();
app.UseAuthorization();

app.MapOpenApi();
app.MapHub<TranslationHub>("/hubs/translation");

RouteGroupBuilder api = app.MapGroup("/");
ListLanguagesEndpoint.Map(api);
TranslationStatusEndpoint.Map(api);
OnDemandTranslationEndpoint.Map(api);
Neaslator.Features.BatchTranslation.BatchTranslationEndpoint.Map(api);
RetryEndpoint.Map(api);
ProviderHealthEndpoint.Map(api);
MemoryStatsEndpoint.Map(api);
NeaslatorAdminEndpoints.Map(api);
app.MapHealthChecks("/health");
// Split probes, because an orchestrator asks two different questions and one endpoint can only
// answer one of them.
//
//   /health/live  — is this process alive? No dependency checks at all.
//   /health/ready — can it serve? Postgres, Garnet and RabbitMQ, tagged "ready".
//
// Pointing BOTH at the aggregate endpoint is what makes a dependency outage worse than it has
// to be: liveness failing RESTARTS the pod, so a database blip kills every replica, and they
// crash-loop for as long as the dependency is down instead of waiting quietly for it to come
// back. Readiness failing merely takes the pod out of rotation, which is the correct response
// to a dependency it cannot reach.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = static hc => hc.Tags.Contains("ready") });
app.MapGet("/", () => Results.Ok(new { service = "neaslator", status = "running" }));

app.Run();

public partial class Program;
