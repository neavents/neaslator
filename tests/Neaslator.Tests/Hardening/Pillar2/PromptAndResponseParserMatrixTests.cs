using System.Net;
using System.Text.Json;
using FluentAssertions;
using Neaslator.Infrastructure.Providers;

namespace Neaslator.Tests.Hardening.Pillar2;

/// <summary>
/// Exhaustive coverage of <see cref="TranslationPromptBuilder"/> and
/// <see cref="TranslationResponseParser"/>: all envelope formats, markdown fences,
/// hash validation, HTTP retryability across all status codes, and injection resistance.
/// </summary>
public sealed class PromptAndResponseParserMatrixTests
{
    private static TranslationBatchRequest Req(params long[] hashes) => new()
    {
        SourceLanguageCode = "tr",
        TargetLanguageCode = "en",
        VenueType = "Restaurant",
        CuisineType = "Turkish",
        SectionName = "Mezeler",
        Items = hashes.Select(h => new TranslationBatchItem { SourceHash = h, Name = $"Item {h}", Description = "Desc" }).ToList()
    };

    [Theory]
    [InlineData(HttpStatusCode.Continue, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.PaymentRequired, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.MethodNotAllowed, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    [InlineData(HttpStatusCode.Gone, false)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, false)]
    [InlineData(HttpStatusCode.UnprocessableEntity, false)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.NotImplemented, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.GatewayTimeout, true)]
    public void HttpFailure_ClassifiesEveryStatusCodeRetryabilityAccurately(HttpStatusCode status, bool expectedRetryable)
    {
        TranslationBatchResult res = TranslationResponseParser.HttpFailure(status, "upstream-error", TimeSpan.FromMilliseconds(12), null);
        res.IsSuccess.Should().BeFalse();
        res.IsRetryable.Should().Be(expectedRetryable);
        res.ErrorMessage.Should().Contain(((int)status).ToString());
    }

    [Theory]
    [InlineData("[{\"hash\":10,\"translated_name\":\"Humus\",\"translated_description\":\"Nohut\"}]")]
    [InlineData("{\"translations\":[{\"hash\":10,\"translated_name\":\"Humus\"}]}")]
    [InlineData("{\"items\":[{\"hash\":10,\"translated_name\":\"Humus\"}]}")]
    [InlineData("{\"results\":[{\"hash\":10,\"translated_name\":\"Humus\"}]}")]
    [InlineData("{\"data\":[{\"hash\":10,\"translated_name\":\"Humus\"}]}")]
    [InlineData("{\"menu_items\":[{\"hash\":10,\"translated_name\":\"Humus\"}]}")]
    [InlineData("{\"unexpected_wrapper\":[{\"hash\":10,\"translated_name\":\"Humus\"}]}")]
    [InlineData("{\"meta\":\"ok\",\"tags\":[1,2,3],\"output\":[{\"hash\":10,\"translated_name\":\"Humus\"}]}")]
    [InlineData("{\"hash\":10,\"translated_name\":\"Humus\"}")]
    [InlineData("```json\n{\"translations\":[{\"hash\":10,\"translated_name\":\"Humus\"}]}\n```")]
    [InlineData("```json\r\n[{\"hash\":10,\"translated_name\":\"Humus\"}]\r\n```")]
    [InlineData("```\n[{\"hash\":10,\"translated_name\":\"Humus\"}]\n```")]
    public void ParseAndValidate_AllValidEnvelopeAndFenceVariants_Succeed(string rawJson)
    {
        TranslationBatchResult res = TranslationResponseParser.ParseAndValidate(
            rawJson, Req(10), new TokenUsage(100, 30, 10), TimeSpan.FromMilliseconds(5), null);

        res.IsSuccess.Should().BeTrue();
        res.Translations.Should().ContainSingle(t => t.SourceHash == 10 && t.TranslatedName == "Humus");
        res.TokenUsage.Should().Be(new TokenUsage(100, 30, 10));
    }

    [Theory]
    [InlineData(null, "Empty response")]
    [InlineData("", "Empty response")]
    [InlineData("   ", "JSON parse failed")]
    [InlineData("not-json", "JSON parse failed")]
    [InlineData("42", "JSON parse failed")]
    [InlineData("\"hello\"", "JSON parse failed")]
    [InlineData("[]", "Expected 1 items, got 0")]
    [InlineData("{}", "Expected 1 items, got 0")]
    [InlineData("{\"a\":[{\"hash\":10,\"translated_name\":\"X\"}],\"b\":[{\"hash\":10,\"translated_name\":\"Y\"}]}", "Expected 1 items, got 0")]
    [InlineData("[null]", "Null item")]
    [InlineData("[{\"hash\":999,\"translated_name\":\"WrongHash\"}]", "Unexpected hash 999")]
    [InlineData("[{\"hash\":10,\"translated_name\":\"\"}]", "Empty translated_name")]
    [InlineData("[{\"hash\":10,\"translated_name\":\"   \"}]", "Empty translated_name")]
    [InlineData("[{\"hash\":10,\"translated_name\":\"A\"},{\"hash\":20,\"translated_name\":\"B\"}]", "Expected 1 items, got 2")]
    [InlineData("```json\n[{\"hash\":10,\"translated_name\":\"Unclosed\"}]", "JSON parse failed")]
    public void ParseAndValidate_InvalidOrCorruptResponses_FailSafelyAsRetryable(string? rawJson, string expectedErrorFragment)
    {
        TranslationBatchResult res = TranslationResponseParser.ParseAndValidate(
            rawJson, Req(10), new TokenUsage(5, 0, 0), TimeSpan.FromMilliseconds(2), null);

        res.IsSuccess.Should().BeFalse();
        res.IsRetryable.Should().BeTrue();
        res.Translations.Should().BeEmpty();
        res.ErrorMessage.Should().Contain(expectedErrorFragment);
    }

    [Fact]
    public void ParseAndValidate_DuplicateHashAndPartialArray_FailValidation()
    {
        string dup = "[{\"hash\":10,\"translated_name\":\"A\"},{\"hash\":10,\"translated_name\":\"B\"}]";
        TranslationBatchResult dupRes = TranslationResponseParser.ParseAndValidate(
            dup, Req(10, 20), new TokenUsage(10, 5, 0), TimeSpan.Zero, null);
        dupRes.IsSuccess.Should().BeFalse();
        dupRes.ErrorMessage.Should().Contain("Duplicate hash 10");

        string partial = "[{\"hash\":10,\"translated_name\":\"A\"}]";
        TranslationBatchResult partialRes = TranslationResponseParser.ParseAndValidate(
            partial, Req(10, 20), new TokenUsage(10, 5, 0), TimeSpan.Zero, null);
        partialRes.IsSuccess.Should().BeFalse();
        partialRes.ErrorMessage.Should().Contain("Expected 2 items, got 1");
    }

    [Theory]
    [InlineData("Restaurant", "Turkish", "tr", "en")]
    [InlineData("Cafe", "French", "fr", "ar")]
    [InlineData("Sushi Bar", "Japanese", "ja", "de")]
    [InlineData("Street Food", "Mexican", "es", "tr")]
    public void BuildSystemPrompt_AndBuildUserPayload_PreserveContextAndEscapeSpecialCharacters(
        string venue, string cuisine, string src, string tgt)
    {
        string sys = TranslationPromptBuilder.BuildSystemPrompt(venue, cuisine, src, tgt);
        sys.Should().Contain(venue).And.Contain(cuisine).And.Contain(src).And.Contain(tgt);
        sys.Should().Contain("\"translations\"");

        string payload = TranslationPromptBuilder.BuildUserPayload("Meze \"Özel\" \\ Şef",
        [
            new TranslationBatchItem { SourceHash = -1234567890123456L, Name = "İskender \"Özel\"", Description = "Line1\nLine2" },
            new TranslationBatchItem { SourceHash = long.MaxValue, Name = "Çay", Description = null }
        ]);

        using JsonDocument doc = JsonDocument.Parse(payload);
        doc.RootElement.GetProperty("section_name").GetString().Should().Be("Meze \"Özel\" \\ Şef");
        JsonElement items = doc.RootElement.GetProperty("items");
        items.GetArrayLength().Should().Be(2);
        items[0].GetProperty("id").GetInt32().Should().Be(0);
        items[1].GetProperty("id").GetInt32().Should().Be(1);
        items[0].TryGetProperty("hash", out _).Should().BeFalse("source hash is omitted to save input tokens");
        items[1].TryGetProperty("hash", out _).Should().BeFalse();
    }
}
