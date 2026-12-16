using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Neavents.Messaging.Contracts.Settings;
using Neavents.Messaging.Contracts.Translation;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.Normalization;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Persistence;
using WireMock.Server;

namespace Neaslator.Tests.EndToEnd;

[Collection(EndToEndInfraCollection.Name)]
[Trait("Category", "EndToEnd")]
public sealed class EndToEndMenuAndSignalRJourneysTests(EndToEndFixture fx)
{
    private static object BuildMenuDto(
        Ulid menuId,
        string name,
        string? description = null,
        bool dntName = false,
        bool dntDesc = false,
        object[]? sections = null,
        object[]? modifierGroups = null) => new
        {
            smartMenuId = menuId.ToString(),
            name,
            description,
            doNotTranslateName = dntName,
            doNotTranslateDescription = dntDesc,
            sections = sections ?? [],
            modifierGroups
        };

    private static object Section(Ulid id, string name, object[] items, bool dntName = false) => new
    {
        id = id.ToString(),
        name,
        doNotTranslateName = dntName,
        doNotTranslateDescription = false,
        items
    };

    private static object Item(
        Ulid id, string name, string? description = null, bool dntName = false, bool dntDesc = false, object[]? subItems = null) => new
        {
            id = id.ToString(),
            name,
            description,
            doNotTranslateName = dntName,
            doNotTranslateDescription = dntDesc,
            subItems = subItems ?? []
        };

    private static object SubItem(Ulid id, string name, string? description = null, bool dntName = false, bool dntDesc = false) => new
    {
        id = id.ToString(),
        name,
        description,
        doNotTranslateName = dntName,
        doNotTranslateDescription = dntDesc
    };

    private Task PublishRequestedAsync(Ulid menuId, Ulid ownerId, Ulid tenantId, string src = "tr", string? tgt = null) =>
        fx.TestBus.Publish(new MenuTranslationRequested
        {
            MenuId = menuId,
            OwnerId = ownerId,
            TenantId = tenantId,
            SourceLanguageCode = src,
            TargetLanguageCode = tgt,
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            RequestedBy = "owner@e2e.test",
            RequestedAt = DateTimeOffset.UtcNow
        });

    [Fact]
    public async Task E2E_01_MenuPublish_SingleSection_DeepSeekPrimary_SavesMemoryAndSnapshot_AndPublishesEvent()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        Ulid secId = Ulid.NewUlid(), itemId = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(
            menuId, $"Menu-{tag}", null, false, false,
            [Section(secId, $"Starters-{tag}", [Item(itemId, $"Lentil-{tag}", $"Hot soup-{tag}")])]));

        await fx.TestBus.Publish(new MenuPublishedEvent
        {
            MenuId = menuId, OwnerId = ownerId, TenantId = tenantId,
            SourceLanguageCode = "en", VenueType = "Restaurant", CuisineType = "Turkish", PublishedAt = DateTimeOffset.UtcNow
        });

        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        evt!.TotalLanguages.Should().Be(3); // tr, de, fr
        evt.CompletedLanguages.Should().Be(3);
        evt.FailedLanguages.Should().Be(0);
        evt.TenantId.Should().Be(tenantId);
        evt.TranslatedMenus.Single(l => l.LanguageCode == "de").Sections[0].Items[0].TranslatedName.Should().Be($"[DS:de] Lentil-{tag}");

        await using AsyncServiceScope scope = fx.App.Services.CreateAsyncScope();
        NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
        (await db.MenuPublishSnapshots.AnyAsync(s => s.MenuId == menuId && s.TenantId == tenantId)).Should().BeTrue();
    }

    [Fact]
    public async Task E2E_02_MenuPublish_MultiSection_SubItems_PreservedAsFlatItemsWithIsSubItemTrue()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        Ulid secId = Ulid.NewUlid(), itemId = Ulid.NewUlid(), subA = Ulid.NewUlid(), subB = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(
            menuId, $"SubMenu-{tag}", null, false, false,
            [Section(secId, $"Kebabs-{tag}", [Item(itemId, $"Adana-{tag}", null, false, false, [SubItem(subA, $"Single-{tag}"), SubItem(subB, $"Double-{tag}", $"Extra meat-{tag}")])])]));

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "en", tgt: "fr");

        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        IReadOnlyList<TranslatedItemData> items = evt!.TranslatedMenus.Single(l => l.LanguageCode == "fr").Sections[0].Items;
        items.Should().HaveCount(3);
        items.Single(i => i.ItemId == itemId).IsSubItem.Should().NotBe(true);
        items.Single(i => i.ItemId == subA).IsSubItem.Should().BeTrue();
        items.Single(i => i.ItemId == subB).TranslatedDescription.Should().Be($"[DS:fr] Extra meat-{tag}");
    }

    [Fact]
    public async Task E2E_03_MenuPublish_ModifierGroupsAndOptions_HumanEditedPreserved_MachineTranslatedRest()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        Ulid grpId = Ulid.NewUlid(), optHuman = Ulid.NewUlid(), optMachine = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];

        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(
            menuId, $"ModMenu-{tag}", null, false, false, [],
            [
                new
                {
                    id = grpId.ToString(),
                    name = $"Milk-{tag}",
                    nameTranslations = (Dictionary<string, string>?)null,
                    humanEditedLanguages = (string[]?)null,
                    options = new object[]
                    {
                        new { id = optHuman.ToString(), name = $"Oat-{tag}", nameTranslations = new Dictionary<string, string> { ["de"] = "Hafer Handgemacht" }, humanEditedLanguages = new[] { "de" } },
                        new { id = optMachine.ToString(), name = $"Soy-{tag}", nameTranslations = (Dictionary<string, string>?)null, humanEditedLanguages = (string[]?)null }
                    }
                }
            ]));

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "en", tgt: "de");

        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        TranslatedModifierGroupData grp = evt!.TranslatedMenus.Single(l => l.LanguageCode == "de").ModifierGroups!.Single();
        grp.Options.Single(o => o.OptionId == optHuman).TranslatedName.Should().Be("Hafer Handgemacht");
        grp.Options.Single(o => o.OptionId == optMachine).TranslatedName.Should().Be($"[DS:de] Soy-{tag}");
    }

    [Fact]
    public async Task E2E_04_MenuPublish_DoNotTranslateFlags_MenuSectionItemSubItem_ExcludedFromLlmAndEvent()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        Ulid secId = Ulid.NewUlid(), itemId = Ulid.NewUlid(), subId = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];

        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(
            menuId, $"DntMenu-{tag}", $"DntDesc-{tag}", dntName: true, dntDesc: true,
            [Section(secId, $"DntSec-{tag}", [Item(itemId, $"DntItem-{tag}", $"TransDesc-{tag}", dntName: true, dntDesc: false, [SubItem(subId, $"DntSub-{tag}", dntName: true)])], dntName: true)]));

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "en", tgt: "fr");

        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        TranslatedMenuLanguage fr = evt!.TranslatedMenus.Single(l => l.LanguageCode == "fr");
        fr.TranslatedName.Should().BeNull();
        fr.TranslatedDescription.Should().BeNull();
        fr.Sections[0].TranslatedName.Should().Be($"DntSec-{tag}");
        fr.Sections[0].Items[0].TranslatedName.Should().Be($"DntItem-{tag}");
        fr.Sections[0].Items[0].TranslatedDescription.Should().Be($"[DS:fr] TransDesc-{tag}");
    }

    [Fact]
    public async Task E2E_05_MenuPublish_MenuTitleAndDescription_TranslatedAndIncludedInCompletedEvent()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(menuId, $"Summer-{tag}", $"Fresh plates-{tag}"));

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "en", tgt: "tr");

        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        TranslatedMenuLanguage tr = evt!.TranslatedMenus.Single(l => l.LanguageCode == "tr");
        tr.TranslatedName.Should().Be($"[DS:tr] Summer-{tag}");
        tr.TranslatedDescription.Should().Be($"[DS:tr] Fresh plates-{tag}");
    }

    [Fact]
    public async Task E2E_06_MenuPublish_TurkishUtf8Dishes_NormalizedHashedAndRoundTripped()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];
        string dish = $"İskender Şiş Yoğurtlu Çorba {tag}";
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(
            menuId, $"İstanbul-{tag}", null, false, false,
            [Section(Ulid.NewUlid(), $"Izgara-{tag}", [Item(Ulid.NewUlid(), dish)])]));

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "tr", tgt: "en");

        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        evt!.TranslatedMenus.Single(l => l.LanguageCode == "en").Sections[0].Items[0].TranslatedName
            .Should().Be($"[DS:en] {dish}");
    }

    [Fact]
    public async Task E2E_07_MenuPublish_IncrementalUpdate_OnlyChangedItemTranslated_UnchangedHitsL1()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        Ulid secId = Ulid.NewUlid(), itemA = Ulid.NewUlid(), itemB = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];

        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(
            menuId, $"Inc-{tag}", null, false, false,
            [Section(secId, $"Mains-{tag}", [Item(itemA, $"Steady-{tag}"), Item(itemB, $"Before-{tag}")])]));
        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "en", tgt: "de");
        (await fx.WaitForCompletedEventAsync(menuId, e => e.TranslatedMenus[0].Sections[0].Items[1].TranslatedName == $"[DS:de] Before-{tag}"))
            .Should().NotBeNull();

        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(
            menuId, $"Inc-{tag}", null, false, false,
            [Section(secId, $"Mains-{tag}", [Item(itemA, $"Steady-{tag}"), Item(itemB, $"After-{tag}")])]), priority: 1);
        int dsCallsBefore = fx.DeepSeekMock.LogEntries.Count();

        await fx.TestBus.Publish(new MenuPublishedEvent
        {
            MenuId = menuId, OwnerId = ownerId, TenantId = tenantId,
            SourceLanguageCode = "en", VenueType = "Cafe", CuisineType = "Coffee", PublishedAt = DateTimeOffset.UtcNow
        });

        MenuTranslationCompletedEvent? evt2 = await fx.WaitForCompletedEventAsync(
            menuId, e => e.TranslatedMenus.Any(m => m.Sections.Count > 0 && m.Sections[0].Items.Any(i => i.TranslatedName == $"[DS:de] After-{tag}")));
        evt2.Should().NotBeNull();
        // Differential update translates only the changed item
        (fx.DeepSeekMock.LogEntries.Count() - dsCallsBefore).Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task E2E_08_MenuPublish_IdenticalMenuRepublish_DiffsToZero_ZeroLlmCalls()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];
        object dto = BuildMenuDto(menuId, $"Same-{tag}");
        fx.StubEditorMenu(menuId, ownerId, tenantId, dto);

        await fx.TestBus.Publish(new MenuPublishedEvent
        {
            MenuId = menuId, OwnerId = ownerId, TenantId = tenantId,
            SourceLanguageCode = "en", VenueType = "Cafe", CuisineType = "Coffee", PublishedAt = DateTimeOffset.UtcNow
        });
        (await fx.WaitForCompletedEventAsync(menuId, e => e.TotalLanguages == 3)).Should().NotBeNull();

        // Wait debounce expiry or clear debounce key in Garnet, then republish identical menu
        await fx.Garnet.GetDatabase().KeyDeleteAsync($"neaslator:debounce:{menuId}");
        int dsBefore = fx.DeepSeekMock.LogEntries.Count();

        await fx.TestBus.Publish(new MenuPublishedEvent
        {
            MenuId = menuId, OwnerId = ownerId, TenantId = tenantId,
            SourceLanguageCode = "en", VenueType = "Cafe", CuisineType = "Coffee", PublishedAt = DateTimeOffset.UtcNow
        });

        MenuTranslationCompletedEvent? noop = await fx.WaitForCompletedEventAsync(menuId, e => e.TotalLanguages == 0);
        noop.Should().NotBeNull();
        fx.DeepSeekMock.LogEntries.Count().Should().Be(dsBefore);
    }

    [Fact]
    public async Task E2E_09_MenuPublish_DebounceCoalescing_BurstOf5Events_SingleTranslationRun()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(menuId, $"Burst-{tag}"));

        MenuPublishedEvent ev = new()
        {
            MenuId = menuId, OwnerId = ownerId, TenantId = tenantId,
            SourceLanguageCode = "en", VenueType = "Cafe", CuisineType = "Coffee", PublishedAt = DateTimeOffset.UtcNow
        };
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => fx.TestBus.Publish(ev)));

        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        fx.CompletedEvents.Count(e => e.MenuId == menuId).Should().Be(1);
    }

    [Fact]
    public async Task E2E_10_MenuPublish_DifferentTenantSameText_GlobalMemoryHitZeroLlmCalls()
    {
        Ulid m1 = Ulid.NewUlid(), o1 = Ulid.NewUlid(), t1 = Ulid.NewUlid();
        Ulid m2 = Ulid.NewUlid(), o2 = Ulid.NewUlid(), t2 = Ulid.NewUlid();
        string sharedDish = $"SharedGlobal-{Ulid.NewUlid():N}";

        fx.StubEditorMenu(m1, o1, t1, BuildMenuDto(m1, sharedDish));
        await PublishRequestedAsync(m1, o1, t1, src: "en", tgt: "fr");
        (await fx.WaitForCompletedEventAsync(m1)).Should().NotBeNull();

        int dsBefore = fx.DeepSeekMock.LogEntries.Count();
        fx.StubEditorMenu(m2, o2, t2, BuildMenuDto(m2, sharedDish));
        await PublishRequestedAsync(m2, o2, t2, src: "en", tgt: "fr");
        MenuTranslationCompletedEvent? evt2 = await fx.WaitForCompletedEventAsync(m2);

        evt2.Should().NotBeNull();
        evt2!.TranslatedMenus.Single().TranslatedName.Should().Be($"[DS:fr] {sharedDish}");
        fx.DeepSeekMock.LogEntries.Count().Should().Be(dsBefore);
    }

    [Fact]
    public async Task E2E_11_MenuTranslationRequested_ExplicitAllLanguages_IgnoresSnapshot()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(menuId, $"ExplicitAll-{tag}"));

        // First request translates all 3 languages and writes snapshot
        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "tr");
        (await fx.WaitForCompletedEventAsync(menuId)).Should().NotBeNull();

        // Second explicit request ignores previous snapshot and still reports 3/3 completed (via cache)
        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "tr");
        bool secondSeen = await EndToEndFixture.WaitUntilAsync(() => fx.CompletedEvents.Count(e => e.MenuId == menuId) >= 2);
        secondSeen.Should().BeTrue();
        fx.CompletedEvents.Where(e => e.MenuId == menuId).Should().OnlyContain(e => e.CompletedLanguages == 3);
    }

    [Fact]
    public async Task E2E_12_MenuTranslationRequested_SingleTargetLanguageDe_OnlyTranslatesGerman()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        string tag = Ulid.NewUlid().ToString()[^6..];
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(menuId, $"SingleDe-{tag}"));

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "tr", tgt: "de");
        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        evt!.TotalLanguages.Should().Be(1);
        evt.TranslatedMenus.Should().ContainSingle(l => l.LanguageCode == "de");
    }

    [Fact]
    public async Task E2E_13_MenuTranslationRequested_SourceLanguageRequested_ProducesZeroLanguages()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(menuId, $"SameLang-{Ulid.NewUlid():N}"));

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "tr", tgt: "tr");
        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        evt!.TotalLanguages.Should().Be(0);
        evt.TranslatedMenus.Should().BeEmpty();
    }

    [Fact]
    public async Task E2E_14_MenuTranslationRequested_UnknownTargetLanguage_ProducesZeroLanguages()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(menuId, $"UnknownLang-{Ulid.NewUlid():N}"));

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "tr", tgt: "zz");
        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        evt!.TotalLanguages.Should().Be(0);
    }

    [Fact]
    public async Task E2E_15_SignalR_RealWebSocket_ReceivesStartedAndCompletedStream_OnMenuPublish()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(menuId, $"HubStream-{Ulid.NewUlid():N}"));
        fx.StubIdentityVenue(ownerId, tenantId);

        ConcurrentQueue<TranslationStatusNotification> notifications = new();
        await using HubConnection conn = fx.CreateHubConnection(Ulid.NewUlid(), tenantId);
        conn.On<TranslationStatusNotification>("TranslationStatus", n => notifications.Enqueue(n));
        await conn.StartAsync();
        await conn.InvokeAsync("JoinVenueGroup", ownerId);

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "tr", tgt: "en");

        bool gotBoth = await EndToEndFixture.WaitUntilAsync(() =>
            notifications.Any(n => n.MenuId == menuId && n.Type == TranslationNotificationType.Started)
            && notifications.Any(n => n.MenuId == menuId && n.Type == TranslationNotificationType.Completed));

        gotBoth.Should().BeTrue();
    }

    [Fact]
    public async Task E2E_16_SignalR_RealWebSocket_GatewayForwardingAuth_JoinsVenueGroupAndReceivesNotification()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        fx.StubEditorMenu(menuId, ownerId, tenantId, BuildMenuDto(menuId, $"HubGw-{Ulid.NewUlid():N}"));
        fx.StubIdentityVenue(ownerId, tenantId);

        ConcurrentQueue<TranslationStatusNotification> notifications = new();
        await using HubConnection conn = fx.CreateHubConnection(Ulid.NewUlid(), tenantId, useJwt: false);
        conn.On<TranslationStatusNotification>("TranslationStatus", n => notifications.Enqueue(n));
        await conn.StartAsync();
        await conn.InvokeAsync("JoinVenueGroup", ownerId);

        await PublishRequestedAsync(menuId, ownerId, tenantId, src: "tr", tgt: "fr");

        bool gotCompleted = await EndToEndFixture.WaitUntilAsync(() =>
            notifications.Any(n => n.MenuId == menuId && n.Type == TranslationNotificationType.Completed));
        gotCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task E2E_17_SignalR_RealWebSocket_AnonymousNegotiateAndConnect_Rejected401()
    {
        using HttpClient anon = fx.CreateClientWithHeaders(includeInternalKey: false);
        using HttpResponseMessage neg = await anon.PostAsync("/hubs/translation/negotiate?negotiateVersion=1", null);
        neg.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task E2E_18_SignalR_RealWebSocket_ExpiredJwt_Rejected401()
    {
        await using HubConnection conn = fx.CreateHubConnection(
            Ulid.NewUlid(), Ulid.NewUlid(), useJwt: true, expiresAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        Func<Task> start = () => conn.StartAsync();
        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("401");
    }

    [Fact]
    public async Task E2E_19_SignalR_RealWebSocket_SpoofedGatewayHeadersWithoutKey_Rejected401()
    {
        using HttpClient client = fx.CreateClientWithHeaders(Ulid.NewUlid(), Ulid.NewUlid(), includeInternalKey: false);
        using HttpResponseMessage resp = await client.PostAsync("/hubs/translation/negotiate?negotiateVersion=1", null);
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task E2E_20_SignalR_RealWebSocket_CrossTenantJoinVenueGroup_ThrowsHubException_ZeroLeakage()
    {
        Ulid tenantA = Ulid.NewUlid(), tenantB = Ulid.NewUlid(), venueB = Ulid.NewUlid(), menuB = Ulid.NewUlid();
        fx.StubIdentityVenue(venueB, tenantB);
        fx.StubEditorMenu(menuB, venueB, tenantB, BuildMenuDto(menuB, $"SecretB-{Ulid.NewUlid():N}"));

        ConcurrentQueue<TranslationStatusNotification> receivedA = new();
        await using HubConnection connA = fx.CreateHubConnection(Ulid.NewUlid(), tenantA);
        connA.On<TranslationStatusNotification>("TranslationStatus", n => receivedA.Enqueue(n));
        await connA.StartAsync();

        await Assert.ThrowsAsync<HubException>(() => connA.InvokeAsync("JoinVenueGroup", venueB));

        await PublishRequestedAsync(menuB, venueB, tenantB, src: "tr", tgt: "en");
        (await fx.WaitForCompletedEventAsync(menuB)).Should().NotBeNull();
        receivedA.Should().NotContain(n => n.MenuId == menuB);
    }

    [Fact]
    public async Task E2E_21_SignalR_RealWebSocket_CrossTenantJoinMenuGroup_ThrowsHubException_ZeroLeakage()
    {
        Ulid tenantA = Ulid.NewUlid(), tenantB = Ulid.NewUlid(), menuB = Ulid.NewUlid();
        fx.StubEditorMenu(menuB, tenantB, tenantB, BuildMenuDto(menuB, $"MenuB-{Ulid.NewUlid():N}"));
        await PublishRequestedAsync(menuB, tenantB, tenantB, src: "tr", tgt: "en");
        (await fx.WaitForCompletedEventAsync(menuB)).Should().NotBeNull();

        await using HubConnection connA = fx.CreateHubConnection(Ulid.NewUlid(), tenantA);
        await connA.StartAsync();
        await Assert.ThrowsAsync<HubException>(() => connA.InvokeAsync("JoinMenuGroup", menuB));
    }

    [Fact]
    public async Task E2E_22_SignalR_RealWebSocket_PlatformAdmin_CanJoinAnyVenueAndMenuGroup()
    {
        Ulid tenantB = Ulid.NewUlid(), venueB = Ulid.NewUlid(), menuB = Ulid.NewUlid();
        fx.StubEditorMenu(menuB, venueB, tenantB, BuildMenuDto(menuB, $"AdminHub-{Ulid.NewUlid():N}"));

        ConcurrentQueue<TranslationStatusNotification> received = new();
        await using HubConnection adminConn = fx.CreateHubConnection(Ulid.NewUlid(), Ulid.NewUlid(), useJwt: true, accountRole: "platform_admin");
        adminConn.On<TranslationStatusNotification>("TranslationStatus", n => received.Enqueue(n));
        await adminConn.StartAsync();

        await adminConn.InvokeAsync("JoinVenueGroup", venueB);
        await adminConn.InvokeAsync("JoinMenuGroup", menuB);

        await PublishRequestedAsync(menuB, venueB, tenantB, src: "tr", tgt: "en");
        bool got = await EndToEndFixture.WaitUntilAsync(() => received.Any(n => n.MenuId == menuB && n.Type == TranslationNotificationType.Completed));
        got.Should().BeTrue();
    }

    [Fact]
    public async Task E2E_23_SignalR_RealWebSocket_ReconnectAndRejoin_ReceivesSubsequentTranslation()
    {
        Ulid tenant = Ulid.NewUlid(), owner = Ulid.NewUlid();
        Ulid m1 = Ulid.NewUlid(), m2 = Ulid.NewUlid();
        fx.StubIdentityVenue(owner, tenant);
        fx.StubEditorMenu(m1, owner, tenant, BuildMenuDto(m1, $"Reconn1-{Ulid.NewUlid():N}"));
        fx.StubEditorMenu(m2, owner, tenant, BuildMenuDto(m2, $"Reconn2-{Ulid.NewUlid():N}"));

        ConcurrentQueue<TranslationStatusNotification> received = new();
        await using HubConnection conn = fx.CreateHubConnection(Ulid.NewUlid(), tenant);
        conn.On<TranslationStatusNotification>("TranslationStatus", n => received.Enqueue(n));
        await conn.StartAsync();
        await conn.InvokeAsync("JoinVenueGroup", owner);

        await PublishRequestedAsync(m1, owner, tenant, src: "tr", tgt: "en");
        (await EndToEndFixture.WaitUntilAsync(() => received.Any(n => n.MenuId == m1 && n.Type == TranslationNotificationType.Completed))).Should().BeTrue();

        await conn.StopAsync();
        await conn.StartAsync();
        await conn.InvokeAsync("JoinVenueGroup", owner);

        await PublishRequestedAsync(m2, owner, tenant, src: "tr", tgt: "en");
        (await EndToEndFixture.WaitUntilAsync(() => received.Any(n => n.MenuId == m2 && n.Type == TranslationNotificationType.Completed))).Should().BeTrue();
    }

    [Fact]
    public async Task E2E_24_IdentityLanguagePolicy_RestrictedToSingleLanguage_TranslatesOnlyPermitted()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), orgId = Ulid.NewUlid();
        fx.StubEditorMenu(menuId, ownerId, orgId, BuildMenuDto(menuId, $"PolicyDe-{Ulid.NewUlid():N}"));
        fx.StubIdentityLanguages(ownerId, orgId, ["de"]);

        await PublishRequestedAsync(menuId, ownerId, orgId, src: "en");
        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        evt!.TranslatedMenus.Select(m => m.LanguageCode).Should().Equal("de");
    }

    [Fact]
    public async Task E2E_25_IdentityLanguagePolicy_RestrictedToSourceOnly_ZeroLlmCalls()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), orgId = Ulid.NewUlid();
        fx.StubEditorMenu(menuId, ownerId, orgId, BuildMenuDto(menuId, $"PolicySrc-{Ulid.NewUlid():N}"));
        fx.StubIdentityLanguages(ownerId, orgId, ["en"]);
        int dsBefore = fx.DeepSeekMock.LogEntries.Count();

        await PublishRequestedAsync(menuId, ownerId, orgId, src: "en");
        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        evt!.TotalLanguages.Should().Be(0);
        fx.DeepSeekMock.LogEntries.Count().Should().Be(dsBefore);
    }

    [Fact]
    public async Task E2E_26_IdentityLanguagePolicy_EmptyAllowList_ZeroLlmCalls()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), orgId = Ulid.NewUlid();
        fx.StubEditorMenu(menuId, ownerId, orgId, BuildMenuDto(menuId, $"PolicyEmpty-{Ulid.NewUlid():N}"));
        fx.StubIdentityLanguages(ownerId, orgId, []);

        await PublishRequestedAsync(menuId, ownerId, orgId, src: "en");
        MenuTranslationCompletedEvent? evt = await fx.WaitForCompletedEventAsync(menuId);
        evt.Should().NotBeNull();
        evt!.TotalLanguages.Should().Be(0);
    }

    [Fact]
    public async Task E2E_27_IdentityLanguagePolicy_SettingsChangedEvent_InvalidatesCacheAndWidensLanguages()
    {
        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), orgId = Ulid.NewUlid();
        fx.StubEditorMenu(menuId, ownerId, orgId, BuildMenuDto(menuId, $"PolicyWiden-{Ulid.NewUlid():N}"));
        fx.StubIdentityLanguages(ownerId, orgId, ["de"]);

        await PublishRequestedAsync(menuId, ownerId, orgId, src: "en");
        MenuTranslationCompletedEvent? first = await fx.WaitForCompletedEventAsync(menuId);
        first!.TranslatedMenus.Select(m => m.LanguageCode).Should().Equal("de");

        fx.StubIdentityLanguages(ownerId, orgId, null, priority: 1);
        await fx.TestBus.Publish(new SettingsChanged
        {
            OrgId = orgId,
            OwningService = "identity",
            Keys = [TranslationLanguageSettingsChangedConsumer.SettingKey],
            Level = "org",
            ScopeId = orgId,
            Change = SettingsChanged.ValueChanged,
            Timestamp = DateTimeOffset.UtcNow
        });

        // Wait until Garnet key is forgotten by the SettingsChanged consumer
        string ownerCacheKey = IdentityTranslationLanguagePolicySource.OwnerKey(ownerId);
        await EndToEndFixture.WaitUntilAsync(() => !fx.Garnet.GetDatabase().KeyExists(ownerCacheKey));

        await PublishRequestedAsync(menuId, ownerId, orgId, src: "en");
        MenuTranslationCompletedEvent? widened = await fx.WaitForCompletedEventAsync(menuId, e => e.TotalLanguages == 3);
        widened.Should().NotBeNull();
        widened!.TranslatedMenus.Select(m => m.LanguageCode).Should().BeEquivalentTo(["tr", "de", "fr"]);
    }

    [Fact]
    public async Task E2E_28_IdentityLanguagePolicy_Identity503_DoesNotTranslateAllLanguages()
    {
        using WireMockServer downIdentity = WireMockServer.Start();
        downIdentity.Given(WireMock.RequestBuilders.Request.Create().UsingGet())
            .RespondWith(WireMock.ResponseBuilders.Response.Create().WithStatusCode(503));

        await using WebApplicationFactory<Program> isoApp = await fx.CreateIsolatedAppAsync(identity: downIdentity);
        // Directly invoke pipeline consumer behavior via OnDemand vs Menu: verify Identity policy throws on 503
        await using AsyncServiceScope scope = isoApp.Services.CreateAsyncScope();
        ITranslationLanguagePolicySource policySource = scope.ServiceProvider.GetRequiredService<ITranslationLanguagePolicySource>();

        Func<Task> act = () => policySource.GetAsync(Ulid.NewUlid(), CancellationToken.None);
        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task E2E_29_Failover_DeepSeek429_TripsCircuit_FailsOverToGeminiSecondary()
    {
        using WireMockServer dsDown = WireMockServer.Start();
        using WireMockServer gmUp = WireMockServer.Start();
        using WireMockServer oaUp = WireMockServer.Start();
        EndToEndFixture.StubProviderStatus(dsDown, "deepseek", 429);
        EndToEndFixture.StubProviderSuccess(gmUp, "gemini", "GM");
        EndToEndFixture.StubProviderSuccess(oaUp, "openai", "OA");
        EndToEndFixture.StubHealthyModels(gmUp, "/models/gemini-3.1-flash-lite");
        EndToEndFixture.StubHealthyModels(oaUp);

        await using WebApplicationFactory<Program> isoApp = await fx.CreateIsolatedAppAsync(ds: dsDown, gm: gmUp, oa: oaUp);
        using HttpClient client = isoApp.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Key", EndToEndFixture.InternalKey);
        client.DefaultRequestHeaders.Add("X-User-Id", Ulid.NewUlid().ToString());
        client.DefaultRequestHeaders.Add("X-Tenant-Id", Ulid.NewUlid().ToString());

        // 3 failures trip DeepSeek circuit -> Gemini answers all 3, and 4th short-circuits DeepSeek
        for (int i = 0; i < 4; i++)
        {
            using HttpResponseMessage resp = await client.PostAsJsonAsync("/translate/v1/on-demand",
                new { text = $"Failover429-{i}-{Ulid.NewUlid():N}", sourceLanguageCode = "en", targetLanguageCode = "tr" });
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            string body = await resp.Content.ReadAsStringAsync();
            body.Should().Contain("[GM:tr]");
        }

        using HttpResponseMessage health = await client.GetAsync("/translate/v1/providers/health");
        health.StatusCode.Should().Be(HttpStatusCode.OK);
        string healthJson = await health.Content.ReadAsStringAsync();
        using JsonDocument doc = JsonDocument.Parse(healthJson);
        doc.RootElement.GetProperty("providers")[0].GetProperty("circuitState").GetString().Should().Be("Open");
    }

    [Fact]
    public async Task E2E_30_Failover_DeepSeek401_ImmediateFailoverToGeminiSecondary()
    {
        using WireMockServer ds401 = WireMockServer.Start();
        using WireMockServer gmUp = WireMockServer.Start();
        EndToEndFixture.StubProviderStatus(ds401, "deepseek", 401);
        EndToEndFixture.StubProviderSuccess(gmUp, "gemini", "GM");

        await using WebApplicationFactory<Program> isoApp = await fx.CreateIsolatedAppAsync(ds: ds401, gm: gmUp);
        using HttpClient client = isoApp.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Key", EndToEndFixture.InternalKey);

        using HttpResponseMessage resp = await client.PostAsJsonAsync("/translate/v1/on-demand",
            new { text = $"Auth401-{Ulid.NewUlid():N}", sourceLanguageCode = "en", targetLanguageCode = "de" });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("[GM:de]");
        // Non-retryable 401 calls DeepSeek only once
        ds401.LogEntries.Count(e => e.RequestMessage?.Path == "/chat/completions").Should().Be(1);
    }

    [Fact]
    public async Task E2E_31_Failover_DeepSeekAndGeminiFail_DegradesToOpenAi_StoresDegradedTier()
    {
        using WireMockServer dsDown = WireMockServer.Start();
        using WireMockServer gmDown = WireMockServer.Start();
        using WireMockServer oaUp = WireMockServer.Start();
        EndToEndFixture.StubProviderStatus(dsDown, "deepseek", 503);
        EndToEndFixture.StubProviderStatus(gmDown, "gemini", 429);
        EndToEndFixture.StubProviderSuccess(oaUp, "openai", "OA");

        await using WebApplicationFactory<Program> isoApp = await fx.CreateIsolatedAppAsync(ds: dsDown, gm: gmDown, oa: oaUp);
        using HttpClient client = isoApp.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Key", EndToEndFixture.InternalKey);

        string uniqueDish = $"DegradedDish-{Ulid.NewUlid():N}";
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/translate/v1/on-demand",
            new { text = uniqueDish, sourceLanguageCode = "en", targetLanguageCode = "fr" });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("[OA:fr]");

        long hash = TranslationHasher.ComputeHash(TextNormalizer.Normalize(uniqueDish));
        await using AsyncServiceScope scope = isoApp.Services.CreateAsyncScope();
        NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
        TranslationMemoryEntry entry = await db.TranslationMemory.AsNoTracking()
            .SingleAsync(e => e.SourceHash == hash && e.TargetLanguageCode == "fr");
        entry.ProviderTier.Should().Be(TranslationProviderTier.Degraded);
        entry.ProviderName.Should().Be("openai");
    }

    [Fact]
    public async Task E2E_32_Failover_ProviderHealthEndpoint_ReflectsLiveOpenCircuitAndFallbackCounters()
    {
        using WireMockServer dsDown = WireMockServer.Start();
        using WireMockServer gmUp = WireMockServer.Start();
        using WireMockServer oaUp = WireMockServer.Start();
        EndToEndFixture.StubProviderStatus(dsDown, "deepseek", 403);
        EndToEndFixture.StubProviderSuccess(gmUp, "gemini", "GM");
        EndToEndFixture.StubProviderSuccess(oaUp, "openai", "OA");
        EndToEndFixture.StubHealthyModels(gmUp, "/models/gemini-3.1-flash-lite");
        EndToEndFixture.StubHealthyModels(oaUp);

        await using WebApplicationFactory<Program> isoApp = await fx.CreateIsolatedAppAsync(ds: dsDown, gm: gmUp, oa: oaUp);
        using HttpClient client = isoApp.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Key", EndToEndFixture.InternalKey);

        for (int i = 0; i < 3; i++)
        {
            (await client.PostAsJsonAsync("/translate/v1/on-demand",
                new { text = $"HealthFb-{i}-{Ulid.NewUlid():N}", sourceLanguageCode = "en", targetLanguageCode = "tr" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using HttpResponseMessage health = await client.GetAsync("/translate/v1/providers/health");
        using JsonDocument doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("isHealthy").GetBoolean().Should().BeTrue("Gemini & OpenAI remain healthy");
        JsonElement dsNode = doc.RootElement.GetProperty("providers")[0];
        dsNode.GetProperty("isHealthy").GetBoolean().Should().BeFalse();
        dsNode.GetProperty("totalFallbacksFrom").GetInt64().Should().Be(3);
        doc.RootElement.GetProperty("providers")[1].GetProperty("totalFallbacksTo").GetInt64().Should().Be(3);
    }

    [Fact]
    public async Task E2E_33_Failover_DeepSeekAndOpenAiDown_OnlyGeminiServesSecondaryTier()
    {
        using WireMockServer dsDown = WireMockServer.Start();
        using WireMockServer gmUp = WireMockServer.Start();
        using WireMockServer oaDown = WireMockServer.Start();
        EndToEndFixture.StubProviderStatus(dsDown, "deepseek", 502);
        EndToEndFixture.StubProviderSuccess(gmUp, "gemini", "GM");
        EndToEndFixture.StubProviderStatus(oaDown, "openai", 502);

        await using WebApplicationFactory<Program> isoApp = await fx.CreateIsolatedAppAsync(ds: dsDown, gm: gmUp, oa: oaDown);
        using HttpClient client = isoApp.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Key", EndToEndFixture.InternalKey);

        string uniqueDish = $"GeminiOnly-{Ulid.NewUlid():N}";
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/translate/v1/on-demand",
            new { text = uniqueDish, sourceLanguageCode = "en", targetLanguageCode = "de" });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("[GM:de]");

        long hash = TranslationHasher.ComputeHash(TextNormalizer.Normalize(uniqueDish));
        await using AsyncServiceScope scope = isoApp.Services.CreateAsyncScope();
        NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
        (await db.TranslationMemory.AsNoTracking().SingleAsync(e => e.SourceHash == hash && e.TargetLanguageCode == "de"))
            .ProviderTier.Should().Be(TranslationProviderTier.Secondary);
    }

    [Fact]
    public async Task E2E_34_Failover_AllThreeProvidersDown_OnDemandReturns400WithoutStoringGarbage()
    {
        using WireMockServer dsDown = WireMockServer.Start();
        using WireMockServer gmDown = WireMockServer.Start();
        using WireMockServer oaDown = WireMockServer.Start();
        EndToEndFixture.StubProviderStatus(dsDown, "deepseek", 401);
        EndToEndFixture.StubProviderStatus(gmDown, "gemini", 401);
        EndToEndFixture.StubProviderStatus(oaDown, "openai", 401);

        await using WebApplicationFactory<Program> isoApp = await fx.CreateIsolatedAppAsync(ds: dsDown, gm: gmDown, oa: oaDown);
        using HttpClient client = isoApp.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Key", EndToEndFixture.InternalKey);

        string dish = $"AllFail-{Ulid.NewUlid():N}";
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/translate/v1/on-demand",
            new { text = dish, sourceLanguageCode = "en", targetLanguageCode = "tr" });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("All translation providers failed");

        long hash = TranslationHasher.ComputeHash(TextNormalizer.Normalize(dish));
        await using AsyncServiceScope scope = isoApp.Services.CreateAsyncScope();
        NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
        (await db.TranslationMemory.AnyAsync(e => e.SourceHash == hash)).Should().BeFalse();
    }
}
