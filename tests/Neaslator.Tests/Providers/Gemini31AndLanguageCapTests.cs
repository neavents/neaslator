using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Options;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.Providers;
using Neavents.Messaging.Contracts.Subscriptions;
using NSubstitute;

namespace Neaslator.Tests.Providers;

public sealed class Gemini31AndLanguageCapTests
{
    [Fact]
    public void ProviderOptionDefaults_ConfigureGemini31FlashLiteAsPrimary()
    {
        GeminiOptions gemini = new();
        gemini.Model.Should().Be("gemini-3.1-flash-lite");
        gemini.Tier.Should().Be(TranslationProviderTier.Primary);
        gemini.DisableThinking.Should().BeTrue();

        OpenAiOptions openai = new();
        openai.Model.Should().Be("gpt-4o-mini");
        openai.Tier.Should().Be(TranslationProviderTier.Secondary);

        DeepSeekOptions deepSeek = new();
        deepSeek.Tier.Should().Be(TranslationProviderTier.Degraded);
    }

    [Fact]
    public async Task GeminiProvider_Gemini31FlashLite_SendsThinkingLevelMinimal_NotThinkingBudget_AndOmitsPromptHash()
    {
        string? capturedBody = null;
        string? capturedUri = null;
        using HttpClient http = new(new StubHandler((req, body) =>
        {
            capturedUri = req.RequestUri?.ToString();
            capturedBody = body;
            string inner = JsonSerializer.Serialize(new
            {
                translations = new[] { new { id = 0, translated_name = "Pistachio Katmer", translated_description = "Antep pistachio" } }
            });
            string wire = JsonSerializer.Serialize(new
            {
                candidates = new[] { new { content = new { parts = new[] { new { text = inner } } } } },
                usageMetadata = new { promptTokenCount = 80, candidatesTokenCount = 24, cachedContentTokenCount = 0 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(wire, Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) };

        GeminiProvider provider = new(http, Options.Create(new GeminiOptions { ApiKey = "test-key" }));
        TranslationBatchResult result = await provider.TranslateBatchAsync(new TranslationBatchRequest
        {
            SourceLanguageCode = "tr",
            TargetLanguageCode = "en",
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            SectionName = "Tatlılar",
            Items =
            [
                new TranslationBatchItem
                {
                    SourceHash = 9876543210987654L,
                    Kind = "item_name",
                    Name = "Fıstıklı Katmer",
                    Description = "Antep fıstığı"
                }
            ]
        }, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Translations.Should().ContainSingle(t => t.SourceHash == 9876543210987654L && t.TranslatedName == "Pistachio Katmer");
        capturedUri.Should().Be("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.1-flash-lite:generateContent");

        using JsonDocument doc = JsonDocument.Parse(capturedBody!);
        JsonElement thinkingConfig = doc.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig");
        thinkingConfig.GetProperty("thinkingLevel").GetString().Should().Be("MINIMAL");
        thinkingConfig.TryGetProperty("thinkingBudget", out _).Should().BeFalse("Gemini 3 rejects thinkingBudget with 400");

        string userText = doc.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString()!;
        using JsonDocument userDoc = JsonDocument.Parse(userText);
        JsonElement firstItem = userDoc.RootElement.GetProperty("items")[0];
        firstItem.GetProperty("id").GetInt32().Should().Be(0);
        firstItem.TryGetProperty("hash", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GeminiProvider_Gemini25Model_SendsThinkingBudgetZero_NotThinkingLevel()
    {
        string? capturedBody = null;
        using HttpClient http = new(new StubHandler((_, body) =>
        {
            capturedBody = body;
            string inner = JsonSerializer.Serialize(new
            {
                translations = new[] { new { id = 0, translated_name = "Tea", translated_description = (string?)null } }
            });
            string wire = JsonSerializer.Serialize(new
            {
                candidates = new[] { new { content = new { parts = new[] { new { text = inner } } } } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(wire, Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) };

        GeminiProvider provider = new(http, Options.Create(new GeminiOptions
        {
            ApiKey = "test-key",
            Model = "gemini-2.5-flash-lite",
            DisableThinking = true
        }));

        TranslationBatchResult result = await provider.TranslateBatchAsync(new TranslationBatchRequest
        {
            SourceLanguageCode = "tr",
            TargetLanguageCode = "en",
            VenueType = "Cafe",
            CuisineType = "General",
            SectionName = "Drinks",
            Items = [new TranslationBatchItem { SourceHash = 42L, Kind = "item_name", Name = "Çay" }]
        }, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        using JsonDocument doc = JsonDocument.Parse(capturedBody!);
        JsonElement thinkingConfig = doc.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig");
        thinkingConfig.GetProperty("thinkingBudget").GetInt32().Should().Be(0);
        thinkingConfig.TryGetProperty("thinkingLevel", out _).Should().BeFalse();
    }

    [Fact]
    public void TranslationLanguagePolicy_FilterTargetLanguages_RespectsAllowedAndPlanCap()
    {
        string[] all = ["en", "de", "ru", "ar", "fr", "es"];

        TranslationLanguagePolicy.Unrestricted.FilterTargetLanguages(all).Should().Equal(all);

        new TranslationLanguagePolicy(null, MaxLanguages: 3)
            .FilterTargetLanguages(all).Should().Equal("en", "de", "ru");

        new TranslationLanguagePolicy(["fr", "es", "de", "en"], MaxLanguages: 2)
            .FilterTargetLanguages(all).Should().Equal("en", "de");

        new TranslationLanguagePolicy(null, MaxLanguages: 0)
            .FilterTargetLanguages(all).Should().BeEmpty();
    }

    [Fact]
    public async Task TranslationEntitlementsRebuiltConsumer_InvalidatesOrgCacheOnlyForOrganizations()
    {
        ITranslationLanguagePolicySource policies = Substitute.For<ITranslationLanguagePolicySource>();
        TranslationEntitlementsRebuiltConsumer consumer = new(policies);
        Ulid orgId = Ulid.NewUlid();

        ConsumeContext<EntitlementsRebuilt> orgCtx = Substitute.For<ConsumeContext<EntitlementsRebuilt>>();
        orgCtx.Message.Returns(new EntitlementsRebuilt
        {
            CorrelationId = Guid.NewGuid(),
            SubscriberId = Ulid.NewUlid(),
            SubscriberType = "organization",
            ExternalId = orgId,
            ActiveFeatureCodes = ["qrsmartmenu"],
            EntitlementEpoch = 1,
            Timestamp = DateTime.UtcNow
        });
        await consumer.Consume(orgCtx);
        await policies.Received(1).ForgetOrganisationAsync(orgId, Arg.Any<CancellationToken>());

        ConsumeContext<EntitlementsRebuilt> personalCtx = Substitute.For<ConsumeContext<EntitlementsRebuilt>>();
        personalCtx.Message.Returns(new EntitlementsRebuilt
        {
            CorrelationId = Guid.NewGuid(),
            SubscriberId = Ulid.NewUlid(),
            SubscriberType = "personal",
            ExternalId = Ulid.NewUlid(),
            ActiveFeatureCodes = [],
            EntitlementEpoch = 1,
            Timestamp = DateTime.UtcNow
        });
        await consumer.Consume(personalCtx);
        await policies.Received(1).ForgetOrganisationAsync(Arg.Any<Ulid>(), Arg.Any<CancellationToken>());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
        }
    }
}
