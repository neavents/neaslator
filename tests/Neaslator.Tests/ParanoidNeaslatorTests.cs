using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.OnDemandTranslation;
using Neaslator.Features.RetryFailedTranslations;
using Neaslator.Features.TranslateMenu;
using Neaslator.Features.TranslationMemoryStats;
using Neaslator.Features.TranslationStatus;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.Normalization;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using StackExchange.Redis;

namespace Neaslator.Tests;

public sealed class ParanoidNeaslatorTests : IDisposable
{
    private readonly NeaslatorDbContext _db;
    private static readonly IServiceProvider Services = new ServiceCollection().AddLogging().BuildServiceProvider();

    public ParanoidNeaslatorTests()
    {
        DbContextOptions<NeaslatorDbContext> options = new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new NeaslatorDbContext(options);
    }

    public void Dispose() => _db.Dispose();

    private static IConfiguration BuildKeyConfig(string? menuServiceKey, string? fallbackKey = null)
    {
        Dictionary<string, string?> values = [];
        if (menuServiceKey is not null)
            values["MenuService:InternalApiKey"] = menuServiceKey;
        if (fallbackKey is not null)
            values["InternalApiKey"] = fallbackKey;

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static (ITranslationCache Cache, ITranslationRouter Router, DistributedTranslationLock Lock) CreateOnDemandDeps()
    {
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        cache.LookupAsync(
                Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { new CacheLookupResult(call.ArgAt<IReadOnlyList<string>>(3)[0], null, CacheSource.Miss) });

        ITranslationRouter router = Substitute.For<ITranslationRouter>();

        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        IDatabase redisDb = Substitute.For<IDatabase>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);
        redisDb.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan>(), When.NotExists).Returns(true);
        DistributedTranslationLock translationLock = new(garnet);

        return (cache, router, translationLock);
    }

    private static async Task<(int Status, string Body)> Execute(IResult result)
    {
        var ctx = new DefaultHttpContext { RequestServices = Services };
        using var stream = new MemoryStream();
        ctx.Response.Body = stream;
        await result.ExecuteAsync(ctx);
        stream.Position = 0;
        string text = await new StreamReader(stream).ReadToEndAsync();
        return (ctx.Response.StatusCode, text);
    }

    // ───── InternalKeyMiddleware: Header smuggling & key boundaries ─────

    [Theory]
    [InlineData("valid-secret", "smuggled")]
    [InlineData("smuggled", "valid-secret")]
    [InlineData("valid-secret", "valid-secret")]
    public async Task InternalKeyMiddleware_DuplicateInternalKeyHeaders_Returns401(string first, string second)
    {
        bool nextCalled = false;
        var middleware = new InternalKeyMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            BuildKeyConfig("valid-secret"),
            NullLogger<InternalKeyMiddleware>.Instance);

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/translate/v1/on-demand";
        ctx.Request.Headers.Append("X-Internal-Key", first);
        ctx.Request.Headers.Append("X-Internal-Key", second);
        using var body = new MemoryStream();
        ctx.Response.Body = body;

        await middleware.InvokeAsync(ctx);

        nextCalled.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        ctx.Response.ContentType.Should().Contain("application/problem+json");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("valid-secret-with-extra-suffix")]
    public async Task InternalKeyMiddleware_MissingOrWrongLengthKey_Returns401(string? presented)
    {
        bool nextCalled = false;
        var middleware = new InternalKeyMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            BuildKeyConfig("valid-secret"),
            NullLogger<InternalKeyMiddleware>.Instance);

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/translate/v1/languages";
        if (presented is not null)
            ctx.Request.Headers["X-Internal-Key"] = presented;
        using var body = new MemoryStream();
        ctx.Response.Body = body;

        await middleware.InvokeAsync(ctx);

        nextCalled.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/metrics")]
    [InlineData("/hubs/translation")]
    public async Task InternalKeyMiddleware_ExemptedPaths_AllowWithoutKey(string path)
    {
        bool nextCalled = false;
        var middleware = new InternalKeyMiddleware(
            ctx => { nextCalled = true; ctx.Response.StatusCode = StatusCodes.Status200OK; return Task.CompletedTask; },
            BuildKeyConfig("valid-secret"),
            NullLogger<InternalKeyMiddleware>.Instance);

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;

        await middleware.InvokeAsync(ctx);

        nextCalled.Should().BeTrue();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task InternalKeyMiddleware_NoConfiguredKey_FailsClosed401()
    {
        bool nextCalled = false;
        var middleware = new InternalKeyMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            BuildKeyConfig("   ", ""),
            NullLogger<InternalKeyMiddleware>.Instance);

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/translate/v1/on-demand";
        ctx.Request.Headers["X-Internal-Key"] = "   ";
        using var body = new MemoryStream();
        ctx.Response.Body = body;

        await middleware.InvokeAsync(ctx);

        nextCalled.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    // ───── GatewayCaller: Duplicate gateway headers ─────

    [Fact]
    public void GatewayCaller_DuplicateTenantOrRoleHeaders_FailClosed()
    {
        Ulid tenantA = Ulid.NewUlid();
        Ulid tenantB = Ulid.NewUlid();
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        ctx.Request.Headers.Append("X-Tenant-Id", tenantA.ToString());
        ctx.Request.Headers.Append("X-Tenant-Id", tenantB.ToString());
        ctx.Request.Headers.Append("X-Account-Role", "platform_admin");
        ctx.Request.Headers.Append("X-Account-Role", "owner");

        GatewayCaller caller = GatewayCaller.From(ctx.Request);

        caller.TenantId.Should().BeNull();
        caller.IsPlatformAdmin.Should().BeFalse();
        caller.SeesEveryTenant.Should().BeFalse();
        caller.MaySee(tenantA).Should().BeFalse();
        caller.MaySee(tenantB).Should().BeFalse();
    }

    // ───── OnDemandTranslationEndpoint: Invisible text, NUL/control bytes, provider edge shapes ─────

    [Theory]
    [InlineData("\u200B\uFEFF\u2060")]
    [InlineData("\u2028\u2029\u00AD")]
    [InlineData("  \u200B \u034F \t ")]
    public async Task OnDemand_InvisibleOnlyText_Returns400AndNeverCallsCacheOrProvider(string invisibleText)
    {
        (ITranslationCache cache, ITranslationRouter router, DistributedTranslationLock translationLock) = CreateOnDemandDeps();

        IResult result = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest(invisibleText, "en", "tr"),
            cache, router, translationLock, CancellationToken.None);

        (int status, string body) = await Execute(result);

        status.Should().Be(StatusCodes.Status400BadRequest);
        body.Should().Contain("Text is required");
        await cache.DidNotReceive().LookupAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
        await router.DidNotReceive().TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Soup\0Injection", "en", "tr")]
    [InlineData("Soup\u0001Ctrl", "en", "tr")]
    [InlineData("Soup\u001FCtrl", "en", "tr")]
    [InlineData("Soup\u007FDel", "en", "tr")]
    [InlineData("Soup", "en\0", "tr")]
    [InlineData("Soup", "en", "tr\r\n")]
    [InlineData("Soup", "en\u007F", "tr")]
    public async Task OnDemand_NulOrControlChars_Returns400BeforeCacheOrProvider(string text, string src, string tgt)
    {
        (ITranslationCache cache, ITranslationRouter router, DistributedTranslationLock translationLock) = CreateOnDemandDeps();

        IResult result = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest(text, src, tgt),
            cache, router, translationLock, CancellationToken.None);

        (int status, _) = await Execute(result);

        status.Should().Be(StatusCodes.Status400BadRequest);
        await cache.DidNotReceive().LookupAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
        await router.DidNotReceive().TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnDemand_TabAndNewlineWhitespaceInText_RemainsAllowed()
    {
        (ITranslationCache cache, ITranslationRouter router, DistributedTranslationLock translationLock) = CreateOnDemandDeps();
        string normalized = TextNormalizer.Normalize("Grilled\t\nChicken".AsSpan());
        long hash = TranslationHasher.ComputeHash(normalized);

        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [new TranslatedUnit { SourceHash = hash, TranslatedName = "Izgara Tavuk" }],
                TokenUsage = new TokenUsage(10, 5, 0),
                ProviderName = "deepseek",
                ProviderTier = TranslationProviderTier.Primary
            });

        IResult result = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Grilled\t\nChicken", "en", "tr"),
            cache, router, translationLock, CancellationToken.None);

        (int status, string body) = await Execute(result);

        status.Should().Be(StatusCodes.Status200OK);
        body.Should().Contain("Izgara Tavuk");
    }

    [Fact]
    public async Task OnDemand_ProviderReportsSuccessWithEmptyTranslations_Returns503NoCrash()
    {
        (ITranslationCache cache, ITranslationRouter router, DistributedTranslationLock translationLock) = CreateOnDemandDeps();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [],
                TokenUsage = new TokenUsage(5, 0, 0),
                ProviderName = "deepseek",
                ProviderTier = TranslationProviderTier.Primary
            });

        IResult result = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Grilled Chicken", "en", "tr"),
            cache, router, translationLock, CancellationToken.None);

        (int status, _) = await Execute(result);

        status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        await cache.DidNotReceive().StoreAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<TranslationProviderTier>(), Arg.Any<string>(),
            Arg.Any<float>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnDemand_ProviderReturnsNulByteInTranslation_StripsNulBeforeStore()
    {
        (ITranslationCache cache, ITranslationRouter router, DistributedTranslationLock translationLock) = CreateOnDemandDeps();
        long hash = TranslationHasher.ComputeHash("Grilled Chicken");
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [new TranslatedUnit { SourceHash = hash, TranslatedName = "Izgara\0 Tavuk" }],
                TokenUsage = new TokenUsage(10, 5, 0),
                ProviderName = "deepseek",
                ProviderTier = TranslationProviderTier.Primary
            });

        IResult result = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Grilled Chicken", "en", "tr"),
            cache, router, translationLock, CancellationToken.None);

        (int status, string body) = await Execute(result);

        status.Should().Be(StatusCodes.Status200OK);
        body.Should().Contain("Izgara Tavuk");
        await cache.Received(1).StoreAsync(
            hash, "Grilled Chicken", "en", "tr",
            Arg.Is<string>(s => !s.Contains('\0') && s == "Izgara Tavuk"),
            TranslationProviderTier.Primary, "deepseek", Arg.Any<float>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnDemand_ProviderReturnsOnlyNulAndSpaces_Returns502AndNeverStores()
    {
        (ITranslationCache cache, ITranslationRouter router, DistributedTranslationLock translationLock) = CreateOnDemandDeps();
        long hash = TranslationHasher.ComputeHash("Grilled Chicken");
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [new TranslatedUnit { SourceHash = hash, TranslatedName = "\0   \0" }],
                TokenUsage = new TokenUsage(10, 5, 0),
                ProviderName = "deepseek",
                ProviderTier = TranslationProviderTier.Primary
            });

        IResult result = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Grilled Chicken", "en", "tr"),
            cache, router, translationLock, CancellationToken.None);

        (int status, _) = await Execute(result);

        status.Should().Be(StatusCodes.Status502BadGateway);
        await cache.DidNotReceive().StoreAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<TranslationProviderTier>(), Arg.Any<string>(),
            Arg.Any<float>(), Arg.Any<CancellationToken>());
    }

    // ───── RetryEndpoint: Control/NUL char validation & cross-tenant isolation ─────

    [Theory]
    [InlineData("en\0", "Restaurant", "Italian")]
    [InlineData("en", "Rest\0aurant", "Italian")]
    [InlineData("en", "Restaurant", "Ital\u001Fian")]
    public async Task Retry_ControlOrNulCharactersInFields_Returns400AndNeverPublishes(string src, string venue, string cuisine)
    {
        IPublishEndpoint pub = Substitute.For<IPublishEndpoint>();
        IResult result = await RetryEndpoint.HandleAsync(
            Ulid.NewUlid().ToString(),
            new RetryTranslationRequest(src, venue, cuisine),
            new GatewayCaller(Ulid.NewUlid(), false, false),
            _db, pub, CancellationToken.None);

        (int status, _) = await Execute(result);

        status.Should().Be(StatusCodes.Status400BadRequest);
        await pub.DidNotReceive().Publish(Arg.Any<StartTranslationCommand>(), Arg.Any<CancellationToken>());
    }

    // ───── DeepSeekProvider: Malformed HTTP 200 JSON, [null] items, Response disposal ─────

    [Theory]
    [InlineData("<html>502 Bad Gateway</html>")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\"[{\\\"hash\\\":100")]
    public async Task DeepSeekProvider_Http200MalformedOuterJson_ReturnsRetryableFailureAndDisposesResponse(string rawHttpBody)
    {
        var content = new TrackingContent(rawHttpBody, Encoding.UTF8, "application/json");
        var provider = CreateDeepSeekProvider(content);

        TranslationBatchResult result = await provider.TranslateBatchAsync(SingleItemRequest(100), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.IsRetryable.Should().BeTrue();
        result.ErrorMessage.Should().Contain("JSON parse failed");
        content.IsDisposed.Should().BeTrue();
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("{\"translations\":[null]}")]
    public async Task DeepSeekProvider_NullElementInTranslationsArray_ReturnsRetryableFailureInsteadOfNre(string assistantContent)
    {
        string outer = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content = assistantContent } } },
            usage = new { prompt_tokens = 10, completion_tokens = 2, prompt_cache_hit_tokens = 0 }
        });
        var content = new TrackingContent(outer, Encoding.UTF8, "application/json");
        var provider = CreateDeepSeekProvider(content);

        TranslationBatchResult result = await provider.TranslateBatchAsync(SingleItemRequest(100), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.IsRetryable.Should().BeTrue();
        content.IsDisposed.Should().BeTrue();
    }

    private static DeepSeekProvider CreateDeepSeekProvider(HttpContent responseContent)
    {
        var handler = new FixedContentHandler(HttpStatusCode.OK, responseContent);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.deepseek.test") };
        return new DeepSeekProvider(http, Options.Create(new DeepSeekOptions { Model = "deepseek-chat" }));
    }

    private static TranslationBatchRequest SingleItemRequest(long hash) => new()
    {
        SourceLanguageCode = "en",
        TargetLanguageCode = "tr",
        VenueType = "Restaurant",
        CuisineType = "Turkish",
        SectionName = "Meze",
        Items = [new TranslationBatchItem { SourceHash = hash, Name = "Humus" }]
    };

    private sealed class TrackingContent(string content, Encoding encoding, string mediaType)
        : StringContent(content, encoding, mediaType)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FixedContentHandler(HttpStatusCode status, HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = content });
    }

    // ───── DiffEngine: Duplicate IDs in historical snapshots & empty/invisible names ─────

    [Fact]
    public void DiffEngine_DuplicateIdsInPreviousSnapshot_DoesNotThrowArgumentException()
    {
        Ulid secId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        Ulid subId = Ulid.NewUlid();
        Ulid modGroupId = Ulid.NewUlid();
        Ulid modOptId = Ulid.NewUlid();

        MenuSnapshot previous = new()
        {
            Name = "Menu",
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId,
                    Name = "Old Section",
                    Items =
                    [
                        new ItemSnapshot
                        {
                            Id = itemId,
                            Name = "Old Item",
                            SubItems =
                            [
                                new SubItemSnapshot { Id = subId, Name = "Old Sub 1" },
                                new SubItemSnapshot { Id = subId, Name = "Old Sub 2" }
                            ]
                        },
                        new ItemSnapshot { Id = itemId, Name = "Old Item Duplicate" }
                    ]
                },
                new SectionSnapshot { Id = secId, Name = "Old Section Duplicate", Items = [] }
            ],
            ModifierGroups =
            [
                new ModifierGroupSnapshot
                {
                    Id = modGroupId,
                    Name = "Group 1",
                    Options =
                    [
                        new ModifierOptionSnapshot { Id = modOptId, Name = "Opt 1" },
                        new ModifierOptionSnapshot { Id = modOptId, Name = "Opt 2" }
                    ]
                },
                new ModifierGroupSnapshot { Id = modGroupId, Name = "Group 2" }
            ]
        };

        MenuSnapshot current = new()
        {
            Name = "Menu",
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId,
                    Name = "New Section",
                    Items =
                    [
                        new ItemSnapshot
                        {
                            Id = itemId,
                            Name = "New Item",
                            SubItems = [new SubItemSnapshot { Id = subId, Name = "New Sub" }]
                        }
                    ]
                }
            ],
            ModifierGroups =
            [
                new ModifierGroupSnapshot
                {
                    Id = modGroupId,
                    Name = "Group Updated",
                    Options = [new ModifierOptionSnapshot { Id = modOptId, Name = "Opt Updated" }]
                }
            ]
        };

        Action act = () => DiffEngine.ComputeDiff(current, previous);
        act.Should().NotThrow();

        IReadOnlyList<TranslationUnit> diff = DiffEngine.ComputeDiff(current, previous);
        diff.Should().Contain(u => u.UnitType == TranslationUnitType.SectionName && u.NormalizedSourceText == "New Section");
        diff.Should().Contain(u => u.UnitType == TranslationUnitType.ItemName && u.ItemId == itemId && u.NormalizedSourceText == "New Item");
        diff.Should().Contain(u => u.UnitType == TranslationUnitType.ItemName && u.ItemId == subId && u.NormalizedSourceText == "New Sub");
        diff.Should().Contain(u => u.UnitType == TranslationUnitType.ModifierGroupName && u.ItemId == modGroupId);
        diff.Should().Contain(u => u.UnitType == TranslationUnitType.ModifierOptionName && u.ItemId == modOptId);
    }

    [Fact]
    public void DiffEngine_EmptyOrInvisibleOnlySectionItemAndSubItemNames_EmitsNoEmptyUnits()
    {
        Ulid secId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        Ulid subId = Ulid.NewUlid();

        MenuSnapshot current = new()
        {
            Name = "\u200B  ",
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId,
                    Name = "\u200B\uFEFF",
                    Items =
                    [
                        new ItemSnapshot
                        {
                            Id = itemId,
                            Name = "   ",
                            Description = "\u200B",
                            SubItems = [new SubItemSnapshot { Id = subId, Name = "", Description = "\t" }]
                        }
                    ]
                }
            ]
        };

        IReadOnlyList<TranslationUnit> units = DiffEngine.ComputeDiff(current, null);

        units.Should().BeEmpty();
        units.Should().NotContain(u => u.NormalizedSourceText.Length == 0);
    }
}
