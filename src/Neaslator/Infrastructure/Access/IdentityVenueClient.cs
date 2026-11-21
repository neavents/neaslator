using System.Net;
using System.Text.Json.Serialization;

namespace Neaslator.Infrastructure.Access;

public enum VenueLookupOutcome
{
    Found,
    NotFound,
    Unavailable,
}

public sealed record VenueLookupResult(VenueLookupOutcome Outcome, Ulid? TenantId);

public interface IIdentityVenueClient
{
    Task<VenueLookupResult> GetVenueOwnerAsync(Ulid venueId, CancellationToken ct);
}

internal sealed partial class IdentityVenueClient(HttpClient http, ILogger<IdentityVenueClient> logger) : IIdentityVenueClient
{
    public const string HttpClientName = "IdentityAccess";

    public async Task<VenueLookupResult> GetVenueOwnerAsync(Ulid venueId, CancellationToken ct)
    {
        if (http.BaseAddress is null)
            return new VenueLookupResult(VenueLookupOutcome.NotFound, null);

        try
        {
            using HttpResponseMessage response = await http
                .GetAsync(new Uri($"internal/v1/venues/{venueId}", UriKind.Relative), ct)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
                return new VenueLookupResult(VenueLookupOutcome.NotFound, null);

            if (!response.IsSuccessStatusCode)
            {
                LogIdentityStatus(logger, (int)response.StatusCode, venueId);
                return new VenueLookupResult(VenueLookupOutcome.Unavailable, null);
            }

            VenueBody? body = await response.Content
                .ReadFromJsonAsync<VenueBody>(ct)
                .ConfigureAwait(false);

            return Ulid.TryParse(body?.OrgId, out Ulid orgId) && orgId != Ulid.Empty
                ? new VenueLookupResult(VenueLookupOutcome.Found, orgId)
                : new VenueLookupResult(VenueLookupOutcome.NotFound, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogIdentityUnavailable(logger, ex, venueId);
            return new VenueLookupResult(VenueLookupOutcome.Unavailable, null);
        }
    }

    public static Func<string, string, string, CancellationToken, Task<string?>> SnapshotFallback(IHttpClientFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return async (org, user, version, ct) =>
        {
            using HttpClient client = factory.CreateClient(HttpClientName);
            if (client.BaseAddress is null)
                return null;

            using HttpResponseMessage response = await client
                .GetAsync(new Uri(AccessSnapshotHeader.FallbackPath(org, user, version), UriKind.Relative), ct)
                .ConfigureAwait(false);

            return response.IsSuccessStatusCode
                ? await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)
                : null;
        };
    }

    private sealed record VenueBody([property: JsonPropertyName("orgId")] string? OrgId);

    [LoggerMessage(EventId = 7401, Level = LogLevel.Warning,
        Message = "Identity answered {StatusCode} while resolving owner for venue {VenueId}")]
    private static partial void LogIdentityStatus(ILogger logger, int statusCode, Ulid venueId);

    [LoggerMessage(EventId = 7402, Level = LogLevel.Warning,
        Message = "Identity did not answer while resolving owner for venue {VenueId}")]
    private static partial void LogIdentityUnavailable(ILogger logger, Exception ex, Ulid venueId);
}
