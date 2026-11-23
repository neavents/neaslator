using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.MenuData;
using NSubstitute;

namespace Neaslator.Tests.Hardening.Pillar5;

/// <summary>
/// Outbound HTTP wire tests for <see cref="HttpMenuDataProvider"/> and <see cref="IdentityVenueClient"/>
/// across auth headers, tenant isolation, error statuses, timeouts, and null/partial upstream JSON.
/// </summary>
public sealed class UpstreamClientsWireTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task HttpMenuDataProvider_NonSuccessStatuses_ReturnNullGracefully(HttpStatusCode status)
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(status));
        using HttpClient http = new(handler) { BaseAddress = new Uri("http://menu-api:8080") };
        HttpMenuDataProvider provider = new(http, NullLogger<HttpMenuDataProvider>.Instance);

        MenuSnapshot? snap = await provider.GetMenuSnapshotAsync(Ulid.NewUlid(), Ulid.NewUlid(), Ulid.NewUlid(), CancellationToken.None);
        snap.Should().BeNull();
    }

    [Fact]
    public async Task HttpMenuDataProvider_SendsPerRequestVenueAndTenantHeaders_EvenUnderConcurrentVenues()
    {
        RecordingHandler handler = new(req =>
        {
            string menuId = req.RequestUri!.Segments[^1];
            string json = JsonSerializer.Serialize(new
            {
                smartMenuDto = new
                {
                    smartMenuId = menuId,
                    name = $"Menu-{req.Headers.GetValues("X-Venue-Id").Single()}",
                    sections = (object?)null,
                    modifierGroups = (object?)null
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("http://menu-api:8080") };
        HttpMenuDataProvider provider = new(http, NullLogger<HttpMenuDataProvider>.Instance);

        Task<MenuSnapshot?>[] tasks = Enumerable.Range(0, 20).Select(_ =>
        {
            Ulid m = Ulid.NewUlid();
            Ulid v = Ulid.NewUlid();
            Ulid t = Ulid.NewUlid();
            return Task.Run<MenuSnapshot?>(async () =>
            {
                MenuSnapshot? s = await provider.GetMenuSnapshotAsync(m, v, t, CancellationToken.None);
                s.Should().NotBeNull();
                s!.Name.Should().Be($"Menu-{v}");
                return s;
            });
        }).ToArray();

        await Task.WhenAll(tasks);

        // TenantId null falls back to ownerId
        Ulid onlyOwner = Ulid.NewUlid();
        await provider.GetMenuSnapshotAsync(Ulid.NewUlid(), onlyOwner, null, CancellationToken.None);
        handler.LastHeaders!["X-Venue-Id"].Should().Be(onlyOwner.ToString());
        handler.LastHeaders!["X-Tenant-Id"].Should().Be(onlyOwner.ToString());
    }

    [Fact]
    public async Task HttpMenuDataProvider_MapsAllFlagsSubItemsAndHumanModifierNames()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid secId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        Ulid subId = Ulid.NewUlid();
        Ulid grpId = Ulid.NewUlid();
        Ulid optId = Ulid.NewUlid();

        string body = JsonSerializer.Serialize(new
        {
            smartMenuDto = new
            {
                smartMenuId = menuId.ToString(),
                name = "Bistro",
                description = "Daily specials",
                doNotTranslateName = true,
                doNotTranslateDescription = false,
                sections = new[]
                {
                    new
                    {
                        id = secId.ToString(),
                        name = "Mains",
                        doNotTranslateName = false,
                        doNotTranslateDescription = true,
                        items = new[]
                        {
                            new
                            {
                                id = itemId.ToString(),
                                name = "Steak",
                                description = "Aged beef",
                                doNotTranslateName = false,
                                doNotTranslateDescription = true,
                                subItems = new[]
                                {
                                    new
                                    {
                                        id = subId.ToString(),
                                        name = "300g",
                                        description = "Cut",
                                        doNotTranslateName = true,
                                        doNotTranslateDescription = false
                                    }
                                }
                            }
                        }
                    }
                },
                modifierGroups = new object[]
                {
                    new
                    {
                        id = grpId.ToString(),
                        name = "Sauce",
                        nameTranslations = (Dictionary<string, string>?)new Dictionary<string, string> { ["de"] = "Soße" },
                        humanEditedLanguages = (string[]?)new[] { "de", "fr" }, // fr missing in translations -> ignored cleanly
                        options = new object[]
                        {
                            new { id = optId.ToString(), name = "Pepper", nameTranslations = (Dictionary<string, string>?)null, humanEditedLanguages = (string[]?)null },
                            new { id = Ulid.NewUlid().ToString(), name = "   ", nameTranslations = (Dictionary<string, string>?)null, humanEditedLanguages = (string[]?)null }
                        }
                    },
                    new
                    {
                        id = Ulid.NewUlid().ToString(),
                        name = "",
                        nameTranslations = (Dictionary<string, string>?)null,
                        humanEditedLanguages = (string[]?)null,
                        options = Array.Empty<object>()
                    }
                }
            }
        });

        RecordingHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
        using HttpClient http = new(handler) { BaseAddress = new Uri("http://menu-api:8080") };
        HttpMenuDataProvider provider = new(http, NullLogger<HttpMenuDataProvider>.Instance);

        MenuSnapshot? snap = await provider.GetMenuSnapshotAsync(menuId, Ulid.NewUlid(), Ulid.NewUlid(), CancellationToken.None);
        snap.Should().NotBeNull();
        snap!.DoNotTranslateName.Should().BeTrue();
        snap.DoNotTranslateDescription.Should().BeFalse();
        snap.Sections.Single().Items.Single().DoNotTranslateDescription.Should().BeTrue();
        snap.Sections.Single().Items.Single().SubItems.Single().DoNotTranslateName.Should().BeTrue();
        snap.ModifierGroups.Should().ContainSingle(g => g.Id == grpId);
        snap.ModifierGroups.Single().HumanNames.Should().ContainKey("de").WhoseValue.Should().Be("Soße");
        snap.ModifierGroups.Single().Options.Should().ContainSingle(o => o.Id == optId);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, VenueLookupOutcome.Unavailable)]
    [InlineData(HttpStatusCode.Forbidden, VenueLookupOutcome.Unavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, VenueLookupOutcome.Unavailable)]
    [InlineData(HttpStatusCode.InternalServerError, VenueLookupOutcome.Unavailable)]
    [InlineData(HttpStatusCode.BadGateway, VenueLookupOutcome.Unavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, VenueLookupOutcome.Unavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout, VenueLookupOutcome.Unavailable)]
    [InlineData(HttpStatusCode.NotFound, VenueLookupOutcome.NotFound)]
    public async Task IdentityVenueClient_MapsAllUpstreamStatusesAccurately(
        HttpStatusCode status, VenueLookupOutcome expectedOutcome)
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(status));
        using HttpClient http = new(handler) { BaseAddress = new Uri("http://identity-api:8080") };
        IdentityVenueClient client = new(http, NullLogger<IdentityVenueClient>.Instance);

        VenueLookupResult res = await client.GetVenueOwnerAsync(Ulid.NewUlid(), CancellationToken.None);
        res.Outcome.Should().Be(expectedOutcome);
        res.TenantId.Should().BeNull();
    }

    [Fact]
    public async Task IdentityVenueClient_HandlesEmptyBaseAddress_InvalidOrgId_Exceptions_AndSnapshotFallback()
    {
        using HttpClient noBase = new(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        IdentityVenueClient noBaseClient = new(noBase, NullLogger<IdentityVenueClient>.Instance);
        (await noBaseClient.GetVenueOwnerAsync(Ulid.NewUlid(), CancellationToken.None)).Outcome.Should().Be(VenueLookupOutcome.NotFound);

        using HttpClient badOrgHttp = new(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"orgId\":\"{Ulid.Empty}\"}}", Encoding.UTF8, "application/json")
        }))
        { BaseAddress = new Uri("http://identity-api:8080") };
        (await new IdentityVenueClient(badOrgHttp, NullLogger<IdentityVenueClient>.Instance)
            .GetVenueOwnerAsync(Ulid.NewUlid(), CancellationToken.None)).Outcome.Should().Be(VenueLookupOutcome.NotFound);

        using HttpClient timeoutHttp = new(new RecordingHandler(_ => throw new TaskCanceledException("8s timeout")))
        { BaseAddress = new Uri("http://identity-api:8080") };
        (await new IdentityVenueClient(timeoutHttp, NullLogger<IdentityVenueClient>.Instance)
            .GetVenueOwnerAsync(Ulid.NewUlid(), CancellationToken.None)).Outcome.Should().Be(VenueLookupOutcome.Unavailable);

        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        RecordingHandler snapHandler = new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"v\":\"1.0\"}") });
        factory.CreateClient(IdentityVenueClient.HttpClientName)
            .Returns(_ => new HttpClient(snapHandler) { BaseAddress = new Uri("http://identity-api:8080") });
        Func<string, string, string, CancellationToken, Task<string?>> fallback = IdentityVenueClient.SnapshotFallback(factory);

        string? snapJson = await fallback("org1", "usr1", "1.0.ddev9", CancellationToken.None);
        snapJson.Should().Be("{\"v\":\"1.0\"}");
        snapHandler.LastUri.Should().Contain("device=dev9");
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public Dictionary<string, string>? LastHeaders { get; private set; }
        public string? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, IEnumerable<string>> h in request.Headers)
                headers[h.Key] = string.Join(",", h.Value);
            LastHeaders = headers;
            LastUri = request.RequestUri?.ToString();
            return Task.FromResult(responder(request));
        }
    }
}
