using System.Net;
using System.Security.Claims;
using System.Text.Json;
using CsCheck;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.Admin;
using Neaslator.Features.OnDemandTranslation;
using Neaslator.Features.TranslationMemoryStats;
using Neaslator.Features.TranslationStatus;
using Neaslator.Infrastructure.Auth;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening.Pillar1;

/// <summary>
/// Deep combinatoric and property-based matrix covering GatewayCaller identity/tenant resolution,
/// venue scope parsing, InputGuard ASCII control-char rules, language policies, status/stats
/// read models, cache purge modes, and multi-tenant rate-limiter isolation.
/// </summary>
public sealed class CombinatoricEndpointAuthAndHubDeepTests : IDisposable
{
    private static readonly DateTimeOffset BaseNow = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly IServiceProvider Services = new ServiceCollection().AddLogging().BuildServiceProvider();
    private readonly NeaslatorDbContext _db;

    public CombinatoricEndpointAuthAndHubDeepTests()
    {
        _db = new NeaslatorDbContext(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase($"p1-deep-{Guid.NewGuid():N}")
            .Options);
    }

    public void Dispose() => _db.Dispose();

    private static async Task<(int Status, string Body)> ExecuteResultAsync(IResult result)
    {
        DefaultHttpContext ctx = new() { RequestServices = Services };
        await using MemoryStream ms = new();
        ctx.Response.Body = ms;
        await result.ExecuteAsync(ctx);
        ms.Position = 0;
        using StreamReader reader = new(ms);
        return (ctx.Response.StatusCode, await reader.ReadToEndAsync());
    }

    public static IEnumerable<object[]> InputGuardAsciiMatrix()
    {
        for (int code = 0; code <= 0x20; code++)
        {
            char c = (char)code;
            bool isWs = c is '\t' or '\n' or '\r';
            bool disallowNoTab = code < ' ';
            bool disallowWithTab = code < ' ' && !isWs;
            yield return [code, false, disallowNoTab];
            yield return [code, true, disallowWithTab];
        }
        yield return [0x7F, false, true];
        yield return [0x7F, true, true];
    }

    [Theory]
    [MemberData(nameof(InputGuardAsciiMatrix))]
    public void InputGuard_AllControlCodesAndDel_RespectAllowTabAndNewlineFlag(
        int codePoint, bool allowTabAndNewline, bool expectedDisallowed)
    {
        string value = $"Hello{(char)codePoint}World";
        InputGuard.ContainsDisallowedControlChars(value, allowTabAndNewline).Should().Be(expectedDisallowed);
    }

    public static IEnumerable<object[]> GatewayCallerHeaderMatrix()
    {
        Ulid tenantA = Ulid.NewUlid();
        Ulid tenantB = Ulid.NewUlid();
        yield return ["svc_no_headers", null!, null!, null!, null!, true, false, true, tenantB.ToString(), true];
        yield return ["svc_with_tenant_but_no_user", null!, tenantA.ToString(), null!, null!, true, false, true, tenantB.ToString(), true];
        yield return ["user_tenantA_matches_A", Ulid.NewUlid().ToString(), tenantA.ToString(), "owner", tenantA.ToString(), false, false, false, tenantA.ToString(), true];
        yield return ["user_tenantA_vs_B", Ulid.NewUlid().ToString(), tenantA.ToString(), "owner", tenantB.ToString(), false, false, false, tenantB.ToString(), false];
        yield return ["user_tenantA_vs_null_row", Ulid.NewUlid().ToString(), tenantA.ToString(), "owner", null!, false, false, false, null!, false];
        yield return ["admin_lower_sees_all", Ulid.NewUlid().ToString(), tenantA.ToString(), "platform_admin", null!, false, true, true, tenantB.ToString(), true];
        yield return ["admin_upper_sees_all", Ulid.NewUlid().ToString(), tenantA.ToString(), "PLATFORM_ADMIN", null!, false, true, true, null!, true];
        yield return ["admin_mixed_sees_all", Ulid.NewUlid().ToString(), null!, "Platform_Admin", null!, false, true, true, tenantA.ToString(), true];
        yield return ["org_admin_not_platform_admin", Ulid.NewUlid().ToString(), tenantA.ToString(), "admin", tenantB.ToString(), false, false, false, tenantB.ToString(), false];
        yield return ["owner_empty_tenant_sees_nothing", Ulid.NewUlid().ToString(), "", "owner", tenantA.ToString(), false, false, false, tenantA.ToString(), false];
        yield return ["owner_bad_ulid_tenant", Ulid.NewUlid().ToString(), "not-a-ulid", "owner", tenantA.ToString(), false, false, false, tenantA.ToString(), false];
    }

    [Theory]
    [MemberData(nameof(GatewayCallerHeaderMatrix))]
    public void GatewayCaller_HeaderAndTenantVisibilityMatrix_EnforcesIsolation(
        string tag, string? userId, string? tenantHeader, string? roleHeader, string? targetTenantStr,
        bool expectedServiceCall, bool expectedAdmin, bool expectedSeesNull, string? resourceTenantStr, bool expectedMaySee)
    {
        _ = tag;
        DefaultHttpContext ctx = new();
        if (userId is not null) ctx.Request.Headers["X-User-Id"] = userId;
        if (tenantHeader is not null) ctx.Request.Headers["X-Tenant-Id"] = tenantHeader;
        if (roleHeader is not null) ctx.Request.Headers["X-Account-Role"] = roleHeader;

        GatewayCaller caller = GatewayCaller.From(ctx.Request);
        caller.IsServiceCall.Should().Be(expectedServiceCall);
        caller.IsPlatformAdmin.Should().Be(expectedAdmin);
        caller.MaySee(null).Should().Be(expectedSeesNull);

        Ulid? resourceTenant = Ulid.TryParse(resourceTenantStr ?? targetTenantStr, out Ulid parsed) ? parsed : null;
        caller.MaySee(resourceTenant).Should().Be(expectedMaySee);
    }

    public static IEnumerable<object[]> VenueScopeMatrix()
    {
        Ulid v1 = Ulid.NewUlid(), v2 = Ulid.NewUlid();
        yield return [null!, false, Array.Empty<string>()];
        yield return ["", false, Array.Empty<string>()];
        yield return ["   \t  ", false, Array.Empty<string>()];
        yield return [$"Venue:{v1}", true, new[] { $"Venue:{v1}" }];
        yield return [$"Venue:{v1},Venue:{v2}", true, new[] { $"Venue:{v1}", $"Venue:{v2}" }];
        yield return [$"Venue:{v1} ,  Venue:{v2} ", true, new[] { $"Venue:{v1}", $"Venue:{v2}" }];
        yield return [$"Venue:{v1} Venue:{v2}", true, new[] { $"Venue:{v1}", $"Venue:{v2}" }];
        yield return ["Venue:malformed", true, new[] { "Venue:malformed" }];
        yield return [$"Org:{v1},Venue:{v2}", true, new[] { $"Org:{v1}", $"Venue:{v2}" }];
    }

    [Theory]
    [MemberData(nameof(VenueScopeMatrix))]
    public void NeaslatorHubClaims_ParseVenueScope_SplitsAndFlagsDeterministically(
        string? rawScope, bool expectedNarrowed, string[] expectedEntries)
    {
        List<Claim> claims = NeaslatorHubClaims.ParseVenueScope(rawScope).ToList();
        claims.Any(c => c.Type == NeaslatorHubClaims.VenueScopeNarrowed).Should().Be(expectedNarrowed);
        claims.Where(c => c.Type == NeaslatorHubClaims.VenueScopeEntry).Select(c => c.Value)
            .Should().Equal(expectedEntries);
    }

    public static IEnumerable<object[]> LanguagePolicyMatrix()
    {
        string[]?[] allowedSets = [null, Array.Empty<string>(), ["en"], ["en", "de"], ["TR", "Fr", "ja"]];
        string[] candidateCodes = ["tr", "en", "de", "fr", "es", "ja", "EN", "Tr"];

        foreach (string[]? allowed in allowedSets)
        {
            foreach (string code in candidateCodes)
            {
                bool expected = allowed is null || allowed.Contains(code, StringComparer.OrdinalIgnoreCase);
                yield return [allowed!, code, expected];
            }
        }
    }

    [Theory]
    [MemberData(nameof(LanguagePolicyMatrix))]
    public void TranslationLanguagePolicy_Permits_CaseInsensitiveExactSemantics(
        string[]? allowed, string code, bool expectedPermitted)
    {
        TranslationLanguagePolicy policy = new(allowed);
        policy.Permits(code).Should().Be(expectedPermitted);
    }

    public static IEnumerable<object[]> CachePurgeRequestMatrix()
    {
        string[] modes = ["l1_entry", "L1_ENTRY", "l1_all", "l1_unknown", "invalid_mode", ""];
        bool[] adminFlags = [false, true];
        long?[] hashes = [null, 0L, 12345L];
        string?[] langs = [null, "", "tr"];

        foreach (string mode in modes)
        {
            foreach (bool isAdmin in adminFlags)
            {
                foreach (long? h in hashes)
                {
                    foreach (string? l in langs)
                    {
                        if (!isAdmin && (h is not null || l is not null))
                            continue;
                        if (mode is "l1_all" or "invalid_mode" or "" && (h is 0L || l == ""))
                            continue;
                        if (mode == "l1_unknown")
                            continue;

                        int expected = !isAdmin ? 403
                            : mode.Equals("l1_entry", StringComparison.OrdinalIgnoreCase) && (h is null || string.IsNullOrWhiteSpace(l)) ? 400
                            : mode.Equals("l1_entry", StringComparison.OrdinalIgnoreCase) ? 200
                            : mode == "l1_all" ? 200
                            : 400;
                        yield return [mode, isAdmin, h!, l!, expected];
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(CachePurgeRequestMatrix))]
    public async Task AdminCachePurge_ModeRoleAndParameterMatrix_ReturnsExpectedStatus(
        string mode, bool isAdmin, long? sourceHash, string? targetLang, int expectedStatus)
    {
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        IServer server = Substitute.For<IServer>();
        IDatabase redisDb = Substitute.For<IDatabase>();
        garnet.GetServers().Returns([server]);
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);

        IResult res = await NeaslatorAdminEndpoints.PurgeCacheAsync(
            new PurgeCacheRequest(mode, sourceHash, targetLang),
            new GatewayCaller(Ulid.NewUlid(), isAdmin, false),
            _db,
            cache,
            garnet,
            CancellationToken.None);

        (int status, _) = await ExecuteResultAsync(res);
        status.Should().Be(expectedStatus);
    }

    public static IEnumerable<object[]> MemoryStatsAndLanguageReadMatrix()
    {
        yield return [0, 0, 0, 0];
        yield return [1, 0, 0, 1];
        yield return [0, 2, 1, 2];
        yield return [3, 4, 2, 3];
        yield return [5, 5, 5, 4];
    }

    [Theory]
    [MemberData(nameof(MemoryStatsAndLanguageReadMatrix))]
    public async Task MemoryStatsAndListLanguages_AggregatesExactCountsAndActiveSortOrder(
        int primaryCount, int secondaryCount, int degradedCount, int activeLanguages)
    {
        for (int i = 0; i < primaryCount; i++)
            _db.TranslationMemory.Add(MakeMem(1000 + i, TranslationProviderTier.Primary, "deepseek", "en"));
        for (int i = 0; i < secondaryCount; i++)
            _db.TranslationMemory.Add(MakeMem(2000 + i, TranslationProviderTier.Secondary, "gemini", "de"));
        for (int i = 0; i < degradedCount; i++)
            _db.TranslationMemory.Add(MakeMem(3000 + i, TranslationProviderTier.Degraded, "openai", "fr"));

        string[] codes = ["en", "de", "fr", "es"];
        for (int i = 0; i < codes.Length; i++)
        {
            _db.SupportedLanguages.Add(new SupportedLanguage
            {
                Code = codes[i],
                EnglishName = codes[i],
                NativeName = codes[i],
                IsActive = i < activeLanguages,
                SortOrder = (short)(10 - i) // reverse insertion order to verify SortOrder ordering
            });
        }
        await _db.SaveChangesAsync();

        IResult statsRes = await MemoryStatsEndpoint.HandleAsync(new GatewayCaller(null, true, false), _db, CancellationToken.None);
        (int sCode, string sBody) = await ExecuteResultAsync(statsRes);
        sCode.Should().Be(200);
        using JsonDocument doc = JsonDocument.Parse(sBody);
        doc.RootElement.GetProperty("totalEntries").GetInt32().Should().Be(primaryCount + secondaryCount + degradedCount);

        IResult langRes = await ListLanguagesEndpoint.HandleAsync(_db, CancellationToken.None);
        (int lCode, string lBody) = await ExecuteResultAsync(langRes);
        lCode.Should().Be(200);
        using JsonDocument langDoc = JsonDocument.Parse(lBody);
        langDoc.RootElement.GetArrayLength().Should().Be(activeLanguages);
        if (activeLanguages > 1)
        {
            int[] orders = langDoc.RootElement.EnumerateArray().Select(e => e.GetProperty("sortOrder").GetInt32()).ToArray();
            orders.Should().BeInAscendingOrder();
        }
    }

    [Fact]
    public void CsCheck_TenantRateLimiter_ConcurrentAndMultiTenantSequences_IsolateTenants()
    {
        Gen.Int[1, 6].Select(Gen.Int[5, 30]).Sample((limit, windowSec) =>
        {
            FakeTimeProvider clock = new(BaseNow);
            TenantOnDemandRateLimiter limiter = new(clock, Options.Create(new OnDemandTranslationOptions
            {
                RateLimitPermitLimit = limit,
                RateLimitWindowSeconds = windowSec
            }));

            GatewayCaller tenant1 = new(Ulid.NewUlid(), false, false);
            GatewayCaller tenant2 = new(Ulid.NewUlid(), false, false);

            for (int i = 0; i < limit; i++)
                limiter.TryAcquire(tenant1).Allowed.Should().BeTrue();
            limiter.TryAcquire(tenant1).Allowed.Should().BeFalse();

            // Independent tenant always starts with full quota
            limiter.TryAcquire(tenant2).Allowed.Should().BeTrue();

            clock.Advance(TimeSpan.FromSeconds(windowSec));
            limiter.TryAcquire(tenant1).Allowed.Should().BeTrue();
        }, iter: 150);
    }

    [Fact]
    public void CsCheck_GatewayCaller_TenantIsolationProperty()
    {
        Gen.Guid.Select(Gen.Guid).Sample((g1, g2) =>
        {
            Ulid t1 = new(g1);
            Ulid t2 = new(g2);

            GatewayCaller owner = new(t1, false, false);
            GatewayCaller admin = new(t1, true, false);
            GatewayCaller svc = new(null, false, true);

            owner.MaySee(t1).Should().BeTrue();
            owner.MaySee(t2).Should().Be(t1 == t2);
            owner.MaySee(null).Should().BeFalse();
            admin.MaySee(t2).Should().BeTrue();
            admin.MaySee(null).Should().BeTrue();
            svc.MaySee(t2).Should().BeTrue();
        }, iter: 200);
    }

    private static TranslationMemoryEntry MakeMem(long hash, TranslationProviderTier tier, string provider, string target) => new()
    {
        SourceHash = hash,
        NormalizedSourceText = $"Dish-{hash}",
        SourceLanguageCode = "tr",
        TargetLanguageCode = target,
        TranslatedText = $"[{target}] Dish-{hash}",
        ProviderTier = tier,
        ProviderName = provider,
        ConfidenceScore = 0.9f,
        CreatedAt = BaseNow,
        UpdatedAt = BaseNow
    };
}
