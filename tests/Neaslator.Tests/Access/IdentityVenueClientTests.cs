using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Neaslator.Infrastructure.Access;
using NSubstitute;
using WireMock.Server;
using WireMockRequest = WireMock.RequestBuilders.Request;
using WireMockResponse = WireMock.ResponseBuilders.Response;

namespace Neaslator.Tests.Access;

public sealed class IdentityVenueClientTests : IDisposable
{
    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    [Fact]
    public async Task GetVenueOwnerAsync_NoBaseAddress_ReturnsNotFound()
    {
        using HttpClient http = new();
        IdentityVenueClient client = new(http, NullLogger<IdentityVenueClient>.Instance);

        VenueLookupResult result = await client.GetVenueOwnerAsync(Ulid.NewUlid(), CancellationToken.None);

        result.Outcome.Should().Be(VenueLookupOutcome.NotFound);
        result.TenantId.Should().BeNull();
    }

    [Fact]
    public async Task GetVenueOwnerAsync_200ValidOrgId_ReturnsFound()
    {
        Ulid venueId = Ulid.NewUlid();
        Ulid orgId = Ulid.NewUlid();
        _server.Given(WireMockRequest.Create().WithPath($"/internal/v1/venues/{venueId}").UsingGet())
            .RespondWith(WireMockResponse.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new { orgId = orgId.ToString() })));

        using HttpClient http = new() { BaseAddress = new Uri(_server.Url!) };
        IdentityVenueClient client = new(http, NullLogger<IdentityVenueClient>.Instance);

        VenueLookupResult result = await client.GetVenueOwnerAsync(venueId, CancellationToken.None);

        result.Outcome.Should().Be(VenueLookupOutcome.Found);
        result.TenantId.Should().Be(orgId);
    }

    [Theory]
    [InlineData(200, "{\"orgId\":\"not-a-ulid\"}")]
    [InlineData(404, "{}")]
    public async Task GetVenueOwnerAsync_NotFoundOrInvalidBody_ReturnsNotFound(int statusCode, string body)
    {
        Ulid venueId = Ulid.NewUlid();
        _server.Given(WireMockRequest.Create().WithPath($"/internal/v1/venues/{venueId}").UsingGet())
            .RespondWith(WireMockResponse.Create().WithStatusCode(statusCode)
                .WithHeader("Content-Type", "application/json")
                .WithBody(body));

        using HttpClient http = new() { BaseAddress = new Uri(_server.Url!) };
        IdentityVenueClient client = new(http, NullLogger<IdentityVenueClient>.Instance);

        VenueLookupResult result = await client.GetVenueOwnerAsync(venueId, CancellationToken.None);

        result.Outcome.Should().Be(VenueLookupOutcome.NotFound);
    }

    [Fact]
    public async Task GetVenueOwnerAsync_503OrTransportError_ReturnsUnavailable()
    {
        Ulid venueId = Ulid.NewUlid();
        _server.Given(WireMockRequest.Create().WithPath($"/internal/v1/venues/{venueId}").UsingGet())
            .RespondWith(WireMockResponse.Create().WithStatusCode(503));

        using HttpClient http503 = new() { BaseAddress = new Uri(_server.Url!) };
        IdentityVenueClient client503 = new(http503, NullLogger<IdentityVenueClient>.Instance);
        (await client503.GetVenueOwnerAsync(venueId, CancellationToken.None)).Outcome
            .Should().Be(VenueLookupOutcome.Unavailable);

        using HttpClient failingHttp = new(new ThrowingHandler()) { BaseAddress = new Uri("http://localhost:1/") };
        IdentityVenueClient failingClient = new(failingHttp, NullLogger<IdentityVenueClient>.Instance);
        (await failingClient.GetVenueOwnerAsync(venueId, CancellationToken.None)).Outcome
            .Should().Be(VenueLookupOutcome.Unavailable);
    }

    [Fact]
    public async Task SnapshotFallback_Handles200And404AndNoBaseAddress()
    {
        Ulid orgId = Ulid.NewUlid();
        Ulid userId = Ulid.NewUlid();
        _server.Given(WireMockRequest.Create().WithPath($"/internal/v1/access/snapshots/{orgId}/{userId}").UsingGet())
            .RespondWith(WireMockResponse.Create().WithStatusCode(200).WithBody("{\"ok\":true}"));

        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(IdentityVenueClient.HttpClientName)
            .Returns(_ => new HttpClient { BaseAddress = new Uri(_server.Url!) });

        Func<string, string, string, CancellationToken, Task<string?>> fallback = IdentityVenueClient.SnapshotFallback(factory);

        (await fallback(orgId.ToString(), userId.ToString(), "1.0", CancellationToken.None)).Should().Be("{\"ok\":true}");
        (await fallback(orgId.ToString(), Ulid.NewUlid().ToString(), "1.0", CancellationToken.None)).Should().BeNull();

        IHttpClientFactory noBaseFactory = Substitute.For<IHttpClientFactory>();
        noBaseFactory.CreateClient(IdentityVenueClient.HttpClientName).Returns(_ => new HttpClient());
        Func<string, string, string, CancellationToken, Task<string?>> noBaseFallback = IdentityVenueClient.SnapshotFallback(noBaseFactory);
        (await noBaseFallback(orgId.ToString(), userId.ToString(), "1.0", CancellationToken.None)).Should().BeNull();
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused", null, HttpStatusCode.ServiceUnavailable);
    }
}
