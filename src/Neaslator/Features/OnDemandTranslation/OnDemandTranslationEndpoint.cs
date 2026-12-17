using System.Diagnostics;
using Microsoft.Extensions.Options;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.Normalization;
using Neaslator.Infrastructure.Providers;
using Neaslator.Observability;

namespace Neaslator.Features.OnDemandTranslation;

public static class OnDemandTranslationEndpoint
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/translate/v1/on-demand", (
            HttpContext httpContext,
            OnDemandTranslationRequest request,
            ITranslationCache cache,
            ITranslationRouter router,
            DistributedTranslationLock translationLock,
            TenantOnDemandRateLimiter rateLimiter,
            IOptions<OnDemandTranslationOptions> options,
            CancellationToken ct) =>
            HandleAsync(
                request,
                GatewayCaller.From(httpContext.Request),
                httpContext,
                cache,
                router,
                translationLock,
                rateLimiter,
                options.Value,
                ct));
    }

    internal static Task<IResult> HandleAsync(
        OnDemandTranslationRequest request,
        ITranslationCache cache,
        ITranslationRouter router,
        DistributedTranslationLock translationLock,
        CancellationToken ct) =>
        HandleAsync(
            request,
            new GatewayCaller(null, IsPlatformAdmin: false, IsServiceCall: true),
            httpContext: null,
            cache,
            router,
            translationLock,
            rateLimiter: null,
            new OnDemandTranslationOptions(),
            ct);

    internal static async Task<IResult> HandleAsync(
        OnDemandTranslationRequest request,
        GatewayCaller caller,
        HttpContext? httpContext,
        ITranslationCache cache,
        ITranslationRouter router,
        DistributedTranslationLock translationLock,
        TenantOnDemandRateLimiter? rateLimiter,
        OnDemandTranslationOptions options,
        CancellationToken ct)
    {
        using Activity? activity = NeaslatorActivitySources.OnDemand.StartActivity("OnDemandTranslation");
        long startTicks = Stopwatch.GetTimestamp();

        if (!caller.MayUseOnDemandTranslation())
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Forbidden");
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "FORBIDDEN",
                detail: "Missing permission to trigger on-demand translations.");
        }

        activity?.SetTag("neaslator.on_demand.source_language", request.SourceLanguageCode);
        activity?.SetTag("neaslator.on_demand.target_language", request.TargetLanguageCode);
        activity?.SetTag("neaslator.on_demand.text_length", request.Text?.Length ?? 0);
        activity?.SetTag("neaslator.on_demand.venue_type", request.VenueType ?? "General");
        activity?.SetTag("neaslator.on_demand.cuisine_type", request.CuisineType ?? "General");

        if (httpContext?.Request.ContentLength is long contentLength && contentLength > options.MaxPayloadBytes)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Payload exceeds byte limit");
            NeaslatorMetrics.OnDemandPayloadRejectedTotal.Add(1, new KeyValuePair<string, object?>("reason", "content_length"));
            return PayloadTooLarge($"Request payload exceeds maximum allowed size of {options.MaxPayloadBytes} bytes.");
        }

        if (request.Text is not null && request.Text.Length > options.MaxTextLength)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Text exceeds length limit");
            NeaslatorMetrics.OnDemandPayloadRejectedTotal.Add(1, new KeyValuePair<string, object?>("reason", "text_length"));
            return PayloadTooLarge($"Text exceeds maximum allowed length of {options.MaxTextLength} characters.");
        }

        if ((request.SourceLanguageCode?.Length ?? 0) > options.MaxLanguageCodeLength
            || (request.TargetLanguageCode?.Length ?? 0) > options.MaxLanguageCodeLength
            || (request.VenueType?.Length ?? 0) > options.MaxContextLength
            || (request.CuisineType?.Length ?? 0) > options.MaxContextLength)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Metadata field exceeds length limit");
            NeaslatorMetrics.OnDemandPayloadRejectedTotal.Add(1, new KeyValuePair<string, object?>("reason", "field_length"));
            return PayloadTooLarge("One or more translation fields exceed the maximum allowed length.");
        }

        if (string.IsNullOrWhiteSpace(request.Text)
            || InputGuard.ContainsDisallowedControlChars(request.Text, allowTabAndNewline: true))
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Text is required");
            return Results.BadRequest(new { error = "Text is required" });
        }

        if (string.IsNullOrWhiteSpace(request.SourceLanguageCode)
            || InputGuard.ContainsDisallowedControlChars(request.SourceLanguageCode))
        {
            activity?.SetStatus(ActivityStatusCode.Error, "SourceLanguageCode is required");
            return Results.BadRequest(new { error = "SourceLanguageCode is required" });
        }

        if (string.IsNullOrWhiteSpace(request.TargetLanguageCode)
            || InputGuard.ContainsDisallowedControlChars(request.TargetLanguageCode))
        {
            activity?.SetStatus(ActivityStatusCode.Error, "TargetLanguageCode is required");
            return Results.BadRequest(new { error = "TargetLanguageCode is required" });
        }

        if (request.VenueType is not null && InputGuard.ContainsDisallowedControlChars(request.VenueType))
        {
            activity?.SetStatus(ActivityStatusCode.Error, "VenueType contains invalid control characters");
            return Results.BadRequest(new { error = "VenueType contains invalid control characters" });
        }

        if (request.CuisineType is not null && InputGuard.ContainsDisallowedControlChars(request.CuisineType))
        {
            activity?.SetStatus(ActivityStatusCode.Error, "CuisineType contains invalid control characters");
            return Results.BadRequest(new { error = "CuisineType contains invalid control characters" });
        }

        string normalized = TextNormalizer.Normalize(request.Text);
        if (normalized.Length == 0)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Text is required");
            return Results.BadRequest(new { error = "Text is required" });
        }

        string normalizedSourceLang = TranslationCacheKeys.NormalizeLanguage(request.SourceLanguageCode);
        string normalizedTargetLang = TranslationCacheKeys.NormalizeLanguage(request.TargetLanguageCode);

        if (string.Equals(normalizedSourceLang, normalizedTargetLang, StringComparison.Ordinal))
            return Results.Ok(new OnDemandTranslationResponse(normalized, "Identity", 0));

        long hash = TranslationHasher.ComputeHash(normalized);

        activity?.SetTag("neaslator.on_demand.source_hash", hash);
        activity?.SetTag("neaslator.on_demand.normalized_length", normalized.Length);

        // Cache lookup runs BEFORE rate limiting so cache hits consume zero tenant/service quota.
        var lookups = await cache.LookupAsync(
            hash,
            normalized,
            normalizedSourceLang,
            [normalizedTargetLang],
            ct);

        CacheLookupResult lookup = lookups[0];
        if (lookup.Translation is not null)
        {
            double cacheLatency = Stopwatch.GetElapsedTime(startTicks).TotalSeconds;
            activity?.SetTag("neaslator.on_demand.source", lookup.Source.ToString());
            activity?.SetTag("neaslator.on_demand.cache_hit", true);
            activity?.SetTag("neaslator.on_demand.latency_ms", cacheLatency * 1000);
            activity?.AddEvent(new ActivityEvent("cache_hit",
                tags: new ActivityTagsCollection([
                    new("cache_level", lookup.Source.ToString()),
                    new("provider_tier", lookup.Translation.ProviderTier.ToString())
                ])));

            NeaslatorMetrics.OnDemandRequestsTotal.Add(1,
                new KeyValuePair<string, object?>("source", lookup.Source == CacheSource.L1Garnet ? "cache_l1" : "cache_l2"));
            NeaslatorMetrics.OnDemandLatencySeconds.Record(cacheLatency,
                new KeyValuePair<string, object?>("source", "cache"));

            return Results.Ok(new OnDemandTranslationResponse(
                lookup.Translation.TranslatedText,
                lookup.Source.ToString(),
                0));
        }

        if (rateLimiter is not null)
        {
            RateLimitDecision decision = rateLimiter.TryAcquire(caller, httpContext?.Request);
            if (!decision.Allowed)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Tenant rate limit exceeded");
                activity?.AddEvent(new ActivityEvent("rate_limit_exceeded",
                    tags: new ActivityTagsCollection([
                        new("tenant_id", caller.TenantId?.ToString() ?? "none"),
                        new("retry_after_seconds", decision.RetryAfterSeconds)
                    ])));
                NeaslatorMetrics.OnDemandRateLimitedTotal.Add(1,
                    new KeyValuePair<string, object?>("has_tenant", caller.TenantId is not null));
                if (httpContext is not null)
                    httpContext.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

                return Results.Problem(
                    type: "https://tools.ietf.org/html/rfc6585#section-4",
                    title: "RATE_LIMIT_EXCEEDED",
                    statusCode: StatusCodes.Status429TooManyRequests,
                    detail: $"On-demand translation rate limit exceeded for this tenant. Retry after {decision.RetryAfterSeconds}s.");
            }
        }

        activity?.SetTag("neaslator.on_demand.cache_hit", false);
        activity?.AddEvent(new ActivityEvent("cache_miss"));

        LockResult translationLease = await translationLock
            .TryAcquireAsync(normalizedSourceLang, hash, normalizedTargetLang, ct);

        if (translationLease.Outcome == LockOutcome.ResolvedByPeer
            && TryReadPeerTranslation(translationLease.CachedValue) is { } peerText)
        {
            double peerLatency = Stopwatch.GetElapsedTime(startTicks).TotalSeconds;
            activity?.SetTag("neaslator.on_demand.source", "peer");
            activity?.AddEvent(new ActivityEvent("resolved_by_peer"));
            NeaslatorMetrics.OnDemandRequestsTotal.Add(1,
                new KeyValuePair<string, object?>("source", "cache_peer"));
            NeaslatorMetrics.OnDemandLatencySeconds.Record(peerLatency,
                new KeyValuePair<string, object?>("source", "cache_peer"));

            return Results.Ok(new OnDemandTranslationResponse(peerText, "PeerResolved", 0));
        }

        try
        {
            TranslationBatchRequest batchRequest = new()
            {
                SourceLanguageCode = normalizedSourceLang,
                TargetLanguageCode = normalizedTargetLang,
                VenueType = request.VenueType ?? "General",
                CuisineType = request.CuisineType ?? "General",
                SectionName = "On-Demand",
                Items =
                [
                    new TranslationBatchItem
                    {
                        SourceHash = hash,
                        Name = normalized,
                        Description = null
                    }
                ]
            };

            TranslationBatchResult result;
            try
            {
                result = await router.TranslateAsync(batchRequest, ct);
            }
            catch (Exception ex)
            {
                activity?.AddEvent(new ActivityEvent("exception",
                    tags: new ActivityTagsCollection([
                        new("exception.type", ex.GetType().FullName ?? ex.GetType().Name),
                        new("exception.message", ex.Message)
                    ])));
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                NeaslatorMetrics.OnDemandRequestsTotal.Add(1, new KeyValuePair<string, object?>("source", "error"));
                return Results.Problem(
                    title: "TRANSLATION_PROVIDER_UNAVAILABLE",
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    detail: ex.Message);
            }

            if (!result.IsSuccess || result.Translations.Count == 0)
            {
                string failureReason = result.ErrorMessage ?? "Translation provider returned no translations";
                activity?.SetStatus(ActivityStatusCode.Error, failureReason);
                NeaslatorMetrics.OnDemandRequestsTotal.Add(1, new KeyValuePair<string, object?>("source", "error"));
                return Results.Problem(
                    title: result.ErrorCode ?? "TRANSLATION_PROVIDER_FAILED",
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    detail: failureReason);
            }

            TranslatedUnit translated = result.Translations[0];
            string translatedName = translated.TranslatedName.Replace("\0", string.Empty);
            if (string.IsNullOrWhiteSpace(translatedName))
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Translation provider returned empty translation");
                NeaslatorMetrics.OnDemandRequestsTotal.Add(1, new KeyValuePair<string, object?>("source", "error"));
                return Results.Problem(
                    title: "TRANSLATION_EMPTY_RESULT",
                    statusCode: StatusCodes.Status502BadGateway,
                    detail: "Translation provider returned empty translation");
            }

            await cache.StoreAsync(
                hash, normalized,
                normalizedSourceLang,
                normalizedTargetLang,
                translatedName,
                result.ProviderTier,
                result.ProviderName,
                translated.ConfidenceScore,
                ct);

            double providerLatency = Stopwatch.GetElapsedTime(startTicks).TotalSeconds;
            activity?.SetTag("neaslator.on_demand.source", "provider");
            activity?.SetTag("neaslator.on_demand.provider", result.ProviderName);
            activity?.SetTag("neaslator.on_demand.provider_tier", result.ProviderTier.ToString());
            activity?.SetTag("neaslator.on_demand.latency_ms", providerLatency * 1000);
            activity?.SetTag("neaslator.on_demand.input_tokens", result.TokenUsage.InputTokens);
            activity?.SetTag("neaslator.on_demand.output_tokens", result.TokenUsage.OutputTokens);

            NeaslatorMetrics.OnDemandRequestsTotal.Add(1, new KeyValuePair<string, object?>("source", "provider"));
            NeaslatorMetrics.OnDemandLatencySeconds.Record(providerLatency,
                new KeyValuePair<string, object?>("source", "provider"));

            return Results.Ok(new OnDemandTranslationResponse(
                translatedName,
                "provider",
                (int)result.Latency.TotalMilliseconds));
        }
        finally
        {
            if (translationLease.LockKey is { } key && translationLease.LockValue is { } value)
                await translationLock.ReleaseAsync(key, value);
        }
    }

    private static IResult PayloadTooLarge(string detail) => Results.Problem(
        type: "https://tools.ietf.org/html/rfc9110#section-15.5.14",
        title: "PAYLOAD_TOO_LARGE",
        statusCode: StatusCodes.Status413PayloadTooLarge,
        detail: detail);

    private static string? TryReadPeerTranslation(string? cachedValue)
    {
        if (string.IsNullOrWhiteSpace(cachedValue)) return null;

        try
        {
            CachedTranslation? cached = System.Text.Json.JsonSerializer.Deserialize<CachedTranslation>(cachedValue);
            return string.IsNullOrWhiteSpace(cached?.TranslatedText) ? null : cached.TranslatedText;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

public sealed record OnDemandTranslationRequest(
    string Text,
    string SourceLanguageCode,
    string TargetLanguageCode,
    string? VenueType = null,
    string? CuisineType = null);

public sealed record OnDemandTranslationResponse(
    string TranslatedText,
    string Source,
    int LatencyMs);
