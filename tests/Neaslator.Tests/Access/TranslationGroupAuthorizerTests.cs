using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Neaslator.Domain.Entities;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.Auth;
using Neaslator.Persistence;
using NSubstitute;
using StackExchange.Redis;

namespace Neaslator.Tests.Access;

public sealed class TranslationGroupAuthorizerTests : IDisposable
{
    private readonly NeaslatorDbContext _db;
    private readonly IConnectionMultiplexer _garnet = Substitute.For<IConnectionMultiplexer>();
    private readonly IDatabase _redisDb = Substitute.For<IDatabase>();
    private readonly IIdentityVenueClient _identityVenues = Substitute.For<IIdentityVenueClient>();

    public TranslationGroupAuthorizerTests()
    {
        DbContextOptions<NeaslatorDbContext> options = new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new NeaslatorDbContext(options);

        _garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_redisDb);
        _redisDb.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        _identityVenues.GetVenueOwnerAsync(Arg.Any<Ulid>(), Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.NotFound, null));
    }

    public void Dispose() => _db.Dispose();

    private TranslationGroupAuthorizer CreateSut(AccessSnapshotClient? snapshotClient = null) =>
        new(
            snapshotClient ?? new AccessSnapshotClient(garnet: null),
            _garnet,
            _db,
            _identityVenues,
            NullLogger<TranslationGroupAuthorizer>.Instance);

    private static ClaimsPrincipal BuildCaller(
        Ulid userId,
        Ulid? tenantId,
        string? snapshotHeader = null,
        string? venueScope = null,
        bool isPlatformAdmin = false)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(NeaslatorHubClaims.UserId, userId.ToString()),
        ];

        if (tenantId is { } tid)
            claims.Add(new Claim(NeaslatorHubClaims.TenantId, tid.ToString()));
        if (snapshotHeader is not null)
            claims.Add(new Claim(NeaslatorHubClaims.AccessSnapshot, snapshotHeader));
        if (isPlatformAdmin)
            claims.Add(new Claim(NeaslatorHubClaims.AccountRole, NeaslatorHubClaims.PlatformAdminRole));
        claims.AddRange(NeaslatorHubClaims.ParseVenueScope(venueScope));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, NeaslatorAuthenticationDefaults.SchemeName));
    }

    [Fact]
    public void GarnetKeys_HaveAtMostTwoColons()
    {
        Ulid id = Ulid.NewUlid();
        TranslationGroupAuthorizer.VenueOwnerKey(id).Count(c => c == ':').Should().BeLessThanOrEqualTo(2);
        TranslationGroupAuthorizer.MenuOwnerKey(id).Count(c => c == ':').Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task AuthorizeVenueGroup_OwnTenant_Succeeds_AndDifferentTenant_ThrowsHubException()
    {
        Ulid tenantA = Ulid.NewUlid();
        Ulid tenantB = Ulid.NewUlid();
        ClaimsPrincipal callerA = BuildCaller(Ulid.NewUlid(), tenantA);
        TranslationGroupAuthorizer sut = CreateSut();

        await sut.AuthorizeVenueGroupAsync(callerA, tenantA, CancellationToken.None);

        await Assert.ThrowsAsync<HubException>(() =>
            sut.AuthorizeVenueGroupAsync(callerA, tenantB, CancellationToken.None));
    }

    [Fact]
    public async Task AuthorizeVenueGroup_ViaWarmAccessSnapshot_AvoidsIdentityAndDbLookups()
    {
        Ulid userA = Ulid.NewUlid();
        Ulid tenantA = Ulid.NewUlid();
        Ulid venueA = Ulid.NewUlid();
        int fallbackCalls = 0;

        string[] perms = ["menu.read"];
        AccessSnapshotDocument doc = new(
            tenantA.ToString(),
            userA.ToString(),
            "1.0",
            "assignments",
            "member",
            perms,
            [new AccessEntryDocument(AccessSnapshot.Encode(perms, perms), null)],
            Org: 0,
            Venues: new Dictionary<string, int> { [venueA.ToString()] = 0 },
            Events: new Dictionary<string, int>(),
            Devices: new Dictionary<string, int>(),
            StepUp: [],
            Features: []);

        AccessSnapshotClient client = new(
            _garnet,
            fallback: (_, _, _, _) =>
            {
                Interlocked.Increment(ref fallbackCalls);
                return Task.FromResult<string?>(JsonSerializer.Serialize(doc));
            });

        string header = AccessSnapshotHeader.Format(tenantA.ToString(), userA.ToString(), "1.0");
        ClaimsPrincipal callerA = BuildCaller(userA, tenantA, snapshotHeader: header);
        TranslationGroupAuthorizer sut = CreateSut(client);

        await sut.AuthorizeVenueGroupAsync(callerA, venueA, CancellationToken.None);
        await sut.AuthorizeVenueGroupAsync(callerA, venueA, CancellationToken.None);

        fallbackCalls.Should().Be(1, "warm L1/Garnet AccessSnapshot avoids redundant remote lookups");
        await _identityVenues.DidNotReceive().GetVenueOwnerAsync(Arg.Any<Ulid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AuthorizeVenueGroup_NarrowedMember_CannotJoinOutOfScopeVenue()
    {
        Ulid userA = Ulid.NewUlid();
        Ulid tenantA = Ulid.NewUlid();
        Ulid allowedVenue = Ulid.NewUlid();
        Ulid otherVenue = Ulid.NewUlid();

        _identityVenues.GetVenueOwnerAsync(allowedVenue, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.Found, tenantA));
        _identityVenues.GetVenueOwnerAsync(otherVenue, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.Found, tenantA));

        ClaimsPrincipal narrowed = BuildCaller(userA, tenantA, venueScope: $"Venue:{allowedVenue}");
        TranslationGroupAuthorizer sut = CreateSut();

        await sut.AuthorizeVenueGroupAsync(narrowed, allowedVenue, CancellationToken.None);

        await Assert.ThrowsAsync<HubException>(() =>
            sut.AuthorizeVenueGroupAsync(narrowed, otherVenue, CancellationToken.None));
    }

    [Fact]
    public async Task AuthorizeMenuGroup_OwnTenantsMenu_CachesInGarnet_AndRejectsOtherTenantsMenu()
    {
        Ulid tenantA = Ulid.NewUlid();
        Ulid tenantB = Ulid.NewUlid();
        Ulid venueA = Ulid.NewUlid();
        Ulid menuA = Ulid.NewUlid();
        Ulid menuB = Ulid.NewUlid();

        _db.MenuPublishSnapshots.AddRange(
            new MenuPublishSnapshot { MenuId = menuA, OwnerId = venueA, TenantId = tenantA, SnapshotJson = "{}", PublishedAt = DateTimeOffset.UtcNow },
            new MenuPublishSnapshot { MenuId = menuB, OwnerId = tenantB, TenantId = tenantB, SnapshotJson = "{}", PublishedAt = DateTimeOffset.UtcNow });
        await _db.SaveChangesAsync();

        ClaimsPrincipal callerA = BuildCaller(Ulid.NewUlid(), tenantA);
        TranslationGroupAuthorizer sut = CreateSut();

        await sut.AuthorizeMenuGroupAsync(callerA, menuA, CancellationToken.None);

        bool cached = _redisDb.ReceivedCalls().Any(c =>
            c.GetMethodInfo().Name == nameof(IDatabase.StringSetAsync)
            && c.GetArguments()[0]?.ToString() == TranslationGroupAuthorizer.MenuOwnerKey(menuA)
            && c.GetArguments()[1]?.ToString() == $"{tenantA}:{venueA}");
        cached.Should().BeTrue("resolved menu ownership must be cached in Garnet under <= 2 colons");

        await Assert.ThrowsAsync<HubException>(() =>
            sut.AuthorizeMenuGroupAsync(callerA, menuB, CancellationToken.None));
    }

    [Fact]
    public async Task AuthorizeVenueGroup_IdentityUnavailable_FailsClosed()
    {
        Ulid tenantA = Ulid.NewUlid();
        Ulid unknownVenue = Ulid.NewUlid();
        _identityVenues.GetVenueOwnerAsync(unknownVenue, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.Unavailable, null));

        ClaimsPrincipal callerA = BuildCaller(Ulid.NewUlid(), tenantA);
        TranslationGroupAuthorizer sut = CreateSut();

        await Assert.ThrowsAsync<HubException>(() =>
            sut.AuthorizeVenueGroupAsync(callerA, unknownVenue, CancellationToken.None));
    }

    [Fact]
    public async Task AuthorizeGroups_AnonymousOrMissingTenant_ThrowsHubException()
    {
        TranslationGroupAuthorizer sut = CreateSut();
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        ClaimsPrincipal noTenant = BuildCaller(Ulid.NewUlid(), tenantId: null);

        await Assert.ThrowsAsync<HubException>(() => sut.AuthorizeVenueGroupAsync(anonymous, Ulid.NewUlid(), CancellationToken.None));
        await Assert.ThrowsAsync<HubException>(() => sut.AuthorizeVenueGroupAsync(noTenant, Ulid.NewUlid(), CancellationToken.None));
        await Assert.ThrowsAsync<HubException>(() => sut.AuthorizeMenuGroupAsync(noTenant, Ulid.NewUlid(), CancellationToken.None));
    }

    [Fact]
    public async Task AuthorizeGroups_EmptyIdsAndPlatformAdminAndSnapshotMismatches_BehaveCorrectly()
    {
        Ulid tenantA = Ulid.NewUlid();
        Ulid userA = Ulid.NewUlid();
        TranslationGroupAuthorizer sut = CreateSut();
        ClaimsPrincipal callerA = BuildCaller(userA, tenantA);
        ClaimsPrincipal admin = BuildCaller(userA, tenantId: null, isPlatformAdmin: true);

        await Assert.ThrowsAsync<HubException>(() => sut.AuthorizeVenueGroupAsync(callerA, Ulid.Empty, CancellationToken.None));
        await Assert.ThrowsAsync<HubException>(() => sut.AuthorizeMenuGroupAsync(callerA, Ulid.Empty, CancellationToken.None));

        // Platform admin can join any valid venue or menu group
        await sut.AuthorizeVenueGroupAsync(admin, Ulid.NewUlid(), CancellationToken.None);
        await sut.AuthorizeMenuGroupAsync(admin, Ulid.NewUlid(), CancellationToken.None);

        // Unavailable snapshot fails closed
        ClaimsPrincipal withUnavailableSnap = BuildCaller(userA, tenantA, snapshotHeader: $"{tenantA}:{userA}:1.0");
        await Assert.ThrowsAsync<HubException>(() => sut.AuthorizeVenueGroupAsync(withUnavailableSnap, tenantA, CancellationToken.None));

        // Snapshot org/user mismatch fails closed (valid snapshot for otherOrg/otherUser presented by callerA)
        Ulid otherOrg = Ulid.NewUlid();
        Ulid otherUser = Ulid.NewUlid();
        string[] perms = ["menu.read"];
        AccessSnapshotDocument otherOrgDoc = new(
            otherOrg.ToString(), userA.ToString(), "1.0", "assignments", "owner",
            perms, [new AccessEntryDocument(AccessSnapshot.Encode(perms, perms), null)],
            Org: 0, Venues: new Dictionary<string, int>(), Events: new Dictionary<string, int>(),
            Devices: new Dictionary<string, int>(), StepUp: [], Features: []);
        AccessSnapshotClient mismatchClient = new(garnet: null, fallback: (_, _, _, _) => Task.FromResult<string?>(JsonSerializer.Serialize(otherOrgDoc)));
        TranslationGroupAuthorizer mismatchSut = CreateSut(mismatchClient);
        await Assert.ThrowsAsync<HubException>(() => mismatchSut.AuthorizeVenueGroupAsync(
            BuildCaller(userA, tenantA, snapshotHeader: $"{otherOrg}:{userA}:1.0"), tenantA, CancellationToken.None));

        AccessSnapshotDocument otherUserDoc = otherOrgDoc with { OrgId = tenantA.ToString(), UserId = otherUser.ToString() };
        AccessSnapshotClient userMismatchClient = new(garnet: null, fallback: (_, _, _, _) => Task.FromResult<string?>(JsonSerializer.Serialize(otherUserDoc)));
        TranslationGroupAuthorizer userMismatchSut = CreateSut(userMismatchClient);
        await Assert.ThrowsAsync<HubException>(() => userMismatchSut.AuthorizeVenueGroupAsync(
            BuildCaller(userA, tenantA, snapshotHeader: $"{tenantA}:{otherUser}:1.0"), tenantA, CancellationToken.None));

        // Authenticated principal without valid Ulid userId fails closed
        ClaimsPrincipal missingUserId = new(new ClaimsIdentity([new Claim(NeaslatorHubClaims.TenantId, tenantA.ToString())], "Test"));
        await Assert.ThrowsAsync<HubException>(() => sut.AuthorizeVenueGroupAsync(missingUserId, tenantA, CancellationToken.None));
    }

    [Fact]
    public async Task AuthorizeGroups_WarmGarnetCacheAndDbFallbackAndSnapshotPermissions_WorkAndResilientToGarnetFailure()
    {
        Ulid userA = Ulid.NewUlid();
        Ulid tenantA = Ulid.NewUlid();
        Ulid venueA = Ulid.NewUlid();
        Ulid menuA = Ulid.NewUlid();
        Ulid deniedVenue = Ulid.NewUlid();

        // Warm Garnet hit for venue-owner and menu-owner skips Identity and DB
        _redisDb.StringGetAsync(TranslationGroupAuthorizer.VenueOwnerKey(venueA), Arg.Any<CommandFlags>())
            .Returns((RedisValue)tenantA.ToString());
        _redisDb.StringGetAsync(TranslationGroupAuthorizer.MenuOwnerKey(menuA), Arg.Any<CommandFlags>())
            .Returns((RedisValue)$"{tenantA}:{venueA}");

        ClaimsPrincipal callerA = BuildCaller(userA, tenantA);
        TranslationGroupAuthorizer sut = CreateSut();

        await sut.AuthorizeVenueGroupAsync(callerA, venueA, CancellationToken.None);
        await sut.AuthorizeMenuGroupAsync(callerA, menuA, CancellationToken.None);
        await _identityVenues.DidNotReceive().GetVenueOwnerAsync(venueA, Arg.Any<CancellationToken>());

        // DB fallback for venue when Identity returns NotFound and Garnet misses
        Ulid venueFromDb = Ulid.NewUlid();
        _db.MenuPublishSnapshots.Add(new MenuPublishSnapshot
        {
            MenuId = Ulid.NewUlid(),
            OwnerId = venueFromDb,
            TenantId = tenantA,
            SnapshotJson = "{}",
            PublishedAt = DateTimeOffset.UtcNow,
        });
        await _db.SaveChangesAsync();
        await sut.AuthorizeVenueGroupAsync(callerA, venueFromDb, CancellationToken.None);

        // Snapshot with owner role succeeds, while member with zero bits at deniedVenue is rejected
        string[] perms = ["menu.read"];
        AccessSnapshotDocument ownerDoc = new(
            tenantA.ToString(), userA.ToString(), "1.0", "assignments", "owner",
            perms, [new AccessEntryDocument(AccessSnapshot.Encode(perms, []), null)],
            Org: 0, Venues: new Dictionary<string, int>(), Events: new Dictionary<string, int>(),
            Devices: new Dictionary<string, int>(), StepUp: [], Features: []);
        AccessSnapshotClient ownerSnapClient = new(garnet: null, fallback: (_, _, _, _) => Task.FromResult<string?>(JsonSerializer.Serialize(ownerDoc)));
        await CreateSut(ownerSnapClient).AuthorizeVenueGroupAsync(
            BuildCaller(userA, tenantA, snapshotHeader: $"{tenantA}:{userA}:1.0"), tenantA, CancellationToken.None);

        AccessSnapshotDocument deniedMemberDoc = new(
            tenantA.ToString(), userA.ToString(), "1.0", "assignments", "member",
            perms,
            [
                new AccessEntryDocument(AccessSnapshot.Encode(perms, perms), null),
                new AccessEntryDocument(AccessSnapshot.Encode(perms, []), null),
            ],
            Org: 0,
            Venues: new Dictionary<string, int> { [deniedVenue.ToString()] = 1 },
            Events: new Dictionary<string, int>(),
            Devices: new Dictionary<string, int>(),
            StepUp: [],
            Features: []);
        AccessSnapshotClient deniedSnapClient = new(garnet: null, fallback: (_, _, _, _) => Task.FromResult<string?>(JsonSerializer.Serialize(deniedMemberDoc)));
        await Assert.ThrowsAsync<HubException>(() => CreateSut(deniedSnapClient).AuthorizeVenueGroupAsync(
            BuildCaller(userA, tenantA, snapshotHeader: $"{tenantA}:{userA}:1.0"), deniedVenue, CancellationToken.None));

        // Snapshot entry index out of range (-1) fails closed
        AccessSnapshotDocument outOfRangeDoc = deniedMemberDoc with { Org = -1, Venues = new Dictionary<string, int>() };
        AccessSnapshotClient outOfRangeClient = new(garnet: null, fallback: (_, _, _, _) => Task.FromResult<string?>(JsonSerializer.Serialize(outOfRangeDoc)));
        await Assert.ThrowsAsync<HubException>(() => CreateSut(outOfRangeClient).AuthorizeVenueGroupAsync(
            BuildCaller(userA, tenantA, snapshotHeader: $"{tenantA}:{userA}:1.0"), tenantA, CancellationToken.None));

        // Bare Ulid venue scope without prefix works
        await sut.AuthorizeVenueGroupAsync(BuildCaller(userA, tenantA, venueScope: tenantA.ToString()), tenantA, CancellationToken.None);

        // Malformed cached menu-owner falls back to DB cleanly
        Ulid malformedMenu = Ulid.NewUlid();
        _redisDb.StringGetAsync(TranslationGroupAuthorizer.MenuOwnerKey(malformedMenu), Arg.Any<CommandFlags>())
            .Returns((RedisValue)"malformed-no-colon");
        await Assert.ThrowsAsync<HubException>(() => sut.AuthorizeMenuGroupAsync(callerA, malformedMenu, CancellationToken.None));

        // Garnet read/write exception falls through to DB cleanly
        _redisDb.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns<RedisValue>(_ => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "down"));
        _redisDb.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<Expiration>(), Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>())
            .Returns<bool>(_ => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "down"));
        await sut.AuthorizeVenueGroupAsync(callerA, venueFromDb, CancellationToken.None);
    }
}
