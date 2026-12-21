using MassTransit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Neaslator.Features.Admin;
using Neaslator.Features.BatchTranslation;
using Neaslator.Features.OnDemandTranslation;
using Neaslator.Features.ProviderHealth;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Features.RetryFailedTranslations;
using Neaslator.Features.TranslateMenu;
using Neaslator.Features.TranslationMemoryStats;
using Neaslator.Features.TranslationStatus;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.Auth;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.MenuData;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using Polly;
using Polly.CircuitBreaker;
using StackExchange.Redis;

namespace Neaslator.ServiceDefaults;

public static class NeaslatorServiceRegistration
{
    public static IServiceCollection AddNeaslatorPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        string? primaryConnection = configuration.GetConnectionString("NeaslatorDb");
        services.AddNeaslatorDbContext(primaryConnection);

        services.AddSingleton(PostgresDirect.Create(
            primaryConnection,
            configuration.GetConnectionString(PostgresDirect.ConnectionStringKey),
            "ConnectionStrings:NeaslatorDb"));

        services.AddSingleton(ReadReplica.Create(
            primaryConnection,
            configuration.GetConnectionString("PostgresRead")));

        services.AddSingleton<IConnectionMultiplexer>(_ =>
            ConnectionMultiplexer.Connect(GarnetConnectionOptions.Parse(configuration.GetConnectionString("Garnet"))));

        services.AddScoped<TranslationCache>();
        services.AddScoped<ITranslationCache>(sp => sp.GetRequiredService<TranslationCache>());
        services.AddSingleton<DistributedTranslationLock>();

        return services;
    }

    public static IServiceCollection AddNeaslatorTranslationProviders(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GeminiOptions>(configuration.GetSection("Neaslator:Providers:Gemini"));
        services.PostConfigure<GeminiOptions>(opts =>
        {
            if (string.IsNullOrWhiteSpace(opts.ApiKey))
                opts.ApiKey = Environment.GetEnvironmentVariable("NEASLATOR_GEMINI_API_KEY")
                    ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        });

        services.Configure<OpenAiOptions>(configuration.GetSection("Neaslator:Providers:OpenAI"));
        services.PostConfigure<OpenAiOptions>(opts =>
        {
            if (string.IsNullOrWhiteSpace(opts.ApiKey))
                opts.ApiKey = Environment.GetEnvironmentVariable("NEASLATOR_OPENAI_API_KEY")
                    ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        });

        services.Configure<OnDemandTranslationOptions>(configuration.GetSection("Neaslator:OnDemand"));
        services.AddSingleton<TenantOnDemandRateLimiter>();

        services.AddHttpClient<GeminiProvider>((sp, client) =>
        {
            GeminiOptions opts = sp.GetRequiredService<IOptions<GeminiOptions>>().Value;
            string baseUrl = string.IsNullOrWhiteSpace(opts.BaseUrl) ? GeminiOptions.DefaultBaseUrl : opts.BaseUrl;
            client.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
        });

        services.AddHttpClient<OpenAiProvider>((sp, client) =>
        {
            OpenAiOptions opts = sp.GetRequiredService<IOptions<OpenAiOptions>>().Value;
            string baseUrl = string.IsNullOrWhiteSpace(opts.BaseUrl) ? OpenAiOptions.DefaultBaseUrl : opts.BaseUrl;
            client.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
        });

        services.AddTransient<ITranslationProvider>(sp => sp.GetRequiredService<GeminiProvider>());
        services.AddTransient<ITranslationProvider>(sp => sp.GetRequiredService<OpenAiProvider>());

        services.AddSingleton<IProviderRateGate>(sp =>
        {
            GeminiOptions gm = sp.GetRequiredService<IOptions<GeminiOptions>>().Value;
            OpenAiOptions oa = sp.GetRequiredService<IOptions<OpenAiOptions>>().Value;
            return new ProviderRateGate(new Dictionary<string, ProviderRateLimitConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["gemini"] = new(gm.MaxConcurrentRequests, gm.RequestsPerMinute),
                ["openai"] = new(oa.MaxConcurrentRequests, oa.RequestsPerMinute)
            });
        });

        services.AddSingleton<ProviderHealthRegistry>(sp =>
        {
            TimeProvider clock = sp.GetRequiredService<TimeProvider>();
            ProviderHealthRegistry registry = new(clock);
            GeminiOptions gm = sp.GetRequiredService<IOptions<GeminiOptions>>().Value;
            OpenAiOptions oa = sp.GetRequiredService<IOptions<OpenAiOptions>>().Value;

            registry.Register("gemini", gm.Tier, gm.Model, gm.IsConfigured,
                sp.GetRequiredKeyedService<CircuitBreakerStateProvider>("gemini-cb"));
            registry.Register("openai", oa.Tier, oa.Model, oa.IsConfigured,
                sp.GetRequiredKeyedService<CircuitBreakerStateProvider>("openai-cb"));
            return registry;
        });

        foreach (string providerKey in new[] { "gemini", "openai" })
        {
            string key = providerKey;
            services.AddKeyedSingleton($"{key}-cb", new CircuitBreakerStateProvider());
            services.AddKeyedSingleton<ResiliencePipeline<TranslationBatchResult>>($"{key}-pipeline", (sp, _) =>
                ProviderResilienceFactory.CreatePipeline(
                    key,
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredKeyedService<CircuitBreakerStateProvider>($"{key}-cb"),
                    sp.GetRequiredService<ILoggerFactory>().CreateLogger($"Neaslator.Providers.{key}")));
        }

        services.AddScoped<IReadOnlyList<ProviderRegistration>>(sp =>
        {
            GeminiOptions gm = sp.GetRequiredService<IOptions<GeminiOptions>>().Value;
            OpenAiOptions oa = sp.GetRequiredService<IOptions<OpenAiOptions>>().Value;

            return
            [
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

        services.AddScoped<TranslationRouter>(sp => new TranslationRouter(
            sp.GetRequiredService<IReadOnlyList<ProviderRegistration>>(),
            sp.GetRequiredService<ILogger<TranslationRouter>>(),
            sp.GetRequiredService<ProviderHealthRegistry>(),
            sp.GetRequiredService<IProviderRateGate>()));
        services.AddScoped<ITranslationRouter>(sp => sp.GetRequiredService<TranslationRouter>());
        services.AddScoped<TranslationPipeline>();

        return services;
    }

    public static IServiceCollection AddNeaslatorMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(150));
        services.Configure<MassTransitHostOptions>(o => o.StopTimeout = TimeSpan.FromSeconds(140));

        services.AddMassTransit(cfg =>
        {
            cfg.AddConsumer<MenuPublishedConsumer>();
            cfg.AddConsumer<MenuTranslationRequestedConsumer>();
            cfg.AddConsumer<StartTranslationConsumer>(c => c.UseConcurrentMessageLimit(4));
            cfg.AddConsumer<VenueDeletedConsumer>()
                .Endpoint(e => e.Name = "neaslator-venue-deleted");
            cfg.AddConsumer<OrgDeactivatedConsumer>()
                .Endpoint(e => e.Name = "neaslator-org-deactivated");
            cfg.AddConsumer<TranslationLanguageSettingsChangedConsumer>();
            cfg.AddConsumer<TranslationEntitlementsRebuiltConsumer>();

            cfg.AddEntityFrameworkOutbox<NeaslatorDbContext>(o =>
            {
                o.UsePostgres();
                o.IsolationLevel = System.Data.IsolationLevel.ReadCommitted;
                o.UseBusOutbox();
            });

            bool useQuorumQueues = configuration.GetValue("Messaging:UseQuorumQueues", true);

            cfg.AddConfigureEndpointsCallback((registrationContext, name, endpointConfigurator) =>
            {
                bool isStartTranslation = string.Equals(name, "StartTranslation", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "start-translation", StringComparison.OrdinalIgnoreCase);
                if (!isStartTranslation)
                {
                    endpointConfigurator.UseEntityFrameworkOutbox<NeaslatorDbContext>(registrationContext);
                }

                if (useQuorumQueues && endpointConfigurator is IRabbitMqReceiveEndpointConfigurator rabbitEndpoint)
                {
                    rabbitEndpoint.SetQuorumQueue();
                }
            });

            cfg.UsingRabbitMq((context, rabbit) =>
            {
                string host = configuration["RabbitMq:Host"] ?? "localhost";
                ushort port = configuration.GetValue<ushort>("RabbitMq:Port", 5672);
                string username = configuration["RabbitMq:Username"] ?? "guest";
                string password = configuration["RabbitMq:Password"] ?? "guest";

                rabbit.Host(host, port, "/", h =>
                {
                    h.Username(username);
                    h.Password(password);
                    h.PublisherConfirmation = true;
                });

                rabbit.UseDelayedMessageScheduler();
                rabbit.UseDelayedRedelivery(r => r.Intervals(
                    TimeSpan.FromSeconds(30),
                    TimeSpan.FromMinutes(2),
                    TimeSpan.FromMinutes(10)));
                rabbit.UseMessageRetry(r => r.Interval(3, TimeSpan.FromSeconds(5)));

                rabbit.ConfigureEndpoints(context);
            });
        });

        return services;
    }

    public static IServiceCollection AddNeaslatorExternalClients(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient<IMenuDataProvider, HttpMenuDataProvider>(client =>
        {
            client.BaseAddress = new Uri(configuration["MenuService:BaseUrl"] ?? "http://menu-api:8080");

            string serviceUserId = configuration["MenuService:ServiceUserId"] ?? "neaslator-service";
            client.DefaultRequestHeaders.Add("X-User-Id", serviceUserId);

            string? internalKey = configuration["MenuService:InternalApiKey"];
            if (!string.IsNullOrWhiteSpace(internalKey))
                client.DefaultRequestHeaders.Add("X-Internal-Key", internalKey);
        });

        services.AddHttpClient<ITranslationLanguagePolicySource, IdentityTranslationLanguagePolicySource>(client =>
        {
            if (configuration["IdentityService:BaseUrl"] is { Length: > 0 } identity)
                client.BaseAddress = new Uri(identity);
            client.Timeout = TimeSpan.FromSeconds(5);

            if ((configuration["IdentityService:InternalApiKey"] ?? configuration["MenuService:InternalApiKey"]) is { Length: > 0 } key)
                client.DefaultRequestHeaders.Add("X-Api-Key", key);
        });

        services.AddHttpClient(IdentityVenueClient.HttpClientName, client =>
        {
            if (configuration["IdentityService:BaseUrl"] is { Length: > 0 } identity)
                client.BaseAddress = new Uri(identity);
            client.Timeout = TimeSpan.FromSeconds(5);

            if ((configuration["IdentityService:InternalApiKey"] ?? configuration["MenuService:InternalApiKey"]) is { Length: > 0 } key)
                client.DefaultRequestHeaders.Add("X-Api-Key", key);
        });

        services.AddScoped<IIdentityVenueClient>(sp =>
        {
            HttpClient client = sp.GetRequiredService<IHttpClientFactory>().CreateClient(IdentityVenueClient.HttpClientName);
            return new IdentityVenueClient(client, sp.GetRequiredService<ILogger<IdentityVenueClient>>());
        });

        return services;
    }

    public static IServiceCollection AddNeaslatorAuthAndRealtime(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<HubTokenValidator>();
        services
            .AddAuthentication(NeaslatorAuthenticationDefaults.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, NeaslatorAuthenticationHandler>(
                NeaslatorAuthenticationDefaults.SchemeName, _ => { });
        services.AddAuthorization();

        services.AddSingleton(sp =>
        {
            IHttpClientFactory factory = sp.GetRequiredService<IHttpClientFactory>();
            return new AccessSnapshotClient(
                sp.GetService<IConnectionMultiplexer>(),
                IdentityVenueClient.SnapshotFallback(factory));
        });
        services.AddScoped<ITranslationGroupAuthorizer, TranslationGroupAuthorizer>();

        services.AddSignalR()
            .AddStackExchangeRedis(
                configuration.GetConnectionString("Garnet") ?? "localhost:6379",
                options =>
                {
                    options.Configuration.ChannelPrefix = RedisChannel.Literal("neavents:neaslator");
                    options.Configuration.AbortOnConnectFail = false;
                });
        services.AddScoped<TranslationNotifier>();

        services.AddSingleton<QualityUpgradeTracker>();
        services.AddHostedService<QualityUpgradeJob>();

        return services;
    }

    public static IServiceCollection AddNeaslatorFeatureHandlers(this IServiceCollection services)
    {
        services.AddScoped<ListLanguagesHandler>();
        services.AddScoped<TranslationStatusHandler>();
        services.AddScoped<RetryTranslationHandler>();
        services.AddScoped<MemoryStatsHandler>();
        services.AddScoped<NeaslatorAdminHandler>();
        return services;
    }

    public static WebApplication MapNeaslatorEndpoints(this WebApplication app)
    {
        app.MapOpenApi();
        app.MapHub<TranslationHub>("/hubs/translation");

        RouteGroupBuilder api = app.MapGroup("/");
        ListLanguagesEndpoint.Map(api);
        TranslationStatusEndpoint.Map(api);
        OnDemandTranslationEndpoint.Map(api);
        BatchTranslationEndpoint.Map(api);
        RetryEndpoint.Map(api);
        ProviderHealthEndpoint.Map(api);
        MemoryStatsEndpoint.Map(api);
        NeaslatorAdminEndpoints.Map(api);

        app.MapHealthChecks("/health");
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = static hc => hc.Tags.Contains("ready") });
        app.MapGet("/", () => Results.Ok(new { service = "neaslator", status = "running" }));

        return app;
    }
}
