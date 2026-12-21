using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Neaslator.Infrastructure.MenuData;

/// <summary>
/// The editor endpoint wraps the menu in { smartMenuDto, detailsDto }. Only the first is
/// needed here; detailsDto is audit/hyper metadata.
/// </summary>
internal sealed record EditorMenuEnvelope
{
    [JsonPropertyName("smartMenuDto")]
    public MenuServiceResponse? SmartMenuDto { get; init; }
}

internal sealed record MenuServiceResponse
{
    // The editor DTO names this smartMenuId; sections/items/sub-items use plain "id".
    [JsonPropertyName("smartMenuId")]
    public Ulid Id { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    // The menu's own description and its two opt-out flags. All three are on SmartMenuDto and have
    // been since before this service existed — they were simply never read here, so the menu's title
    // was not part of any snapshot and therefore never translated.
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("doNotTranslateName")]
    public bool DoNotTranslateName { get; init; }

    [JsonPropertyName("doNotTranslateDescription")]
    public bool DoNotTranslateDescription { get; init; }

    [JsonPropertyName("sections")]
    public IReadOnlyList<MenuSectionResponse> Sections { get; init; } = [];

    [JsonPropertyName("modifierGroups")]
    public IReadOnlyList<ModifierGroupResponse>? ModifierGroups { get; init; }
}

internal sealed record ModifierGroupResponse
{
    [JsonPropertyName("id")]
    public Ulid Id { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("doNotTranslateName")]
    public bool DoNotTranslateName { get; init; }

    [JsonPropertyName("nameTranslations")]
    public IReadOnlyDictionary<string, string>? NameTranslations { get; init; }

    [JsonPropertyName("humanEditedLanguages")]
    public IReadOnlyList<string>? HumanEditedLanguages { get; init; }

    [JsonPropertyName("options")]
    public IReadOnlyList<ModifierOptionResponse>? Options { get; init; }
}

internal sealed record ModifierOptionResponse
{
    [JsonPropertyName("id")]
    public Ulid Id { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("doNotTranslateName")]
    public bool DoNotTranslateName { get; init; }

    [JsonPropertyName("nameTranslations")]
    public IReadOnlyDictionary<string, string>? NameTranslations { get; init; }

    [JsonPropertyName("humanEditedLanguages")]
    public IReadOnlyList<string>? HumanEditedLanguages { get; init; }
}

internal sealed record MenuSectionResponse
{
    [JsonPropertyName("id")]
    public Ulid Id { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("doNotTranslateName")]
    public bool DoNotTranslateName { get; init; }

    [JsonPropertyName("doNotTranslateDescription")]
    public bool DoNotTranslateDescription { get; init; }

    [JsonPropertyName("items")]
    public IReadOnlyList<MenuItemResponse> Items { get; init; } = [];
}

internal sealed record MenuItemResponse
{
    [JsonPropertyName("id")]
    public Ulid Id { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("doNotTranslateName")]
    public bool DoNotTranslateName { get; init; }

    [JsonPropertyName("doNotTranslateDescription")]
    public bool DoNotTranslateDescription { get; init; }

    [JsonPropertyName("subItems")]
    public IReadOnlyList<MenuSubItemResponse> SubItems { get; init; } = [];

    [JsonPropertyName("portionOptions")]
    public IReadOnlyList<PortionOptionResponse>? PortionOptions { get; init; }
}

internal sealed record PortionOptionResponse
{
    [JsonPropertyName("id")]
    public Ulid Id { get; init; }

    [JsonPropertyName("portion")]
    public JsonElement? Portion { get; init; }

    [JsonPropertyName("doNotTranslate")]
    public bool DoNotTranslate { get; init; }

    [JsonPropertyName("doNotTranslateName")]
    public bool DoNotTranslateName { get; init; }

    [JsonPropertyName("doNotTranslateLabel")]
    public bool DoNotTranslateLabel { get; init; }

    [JsonPropertyName("nameTranslations")]
    public IReadOnlyDictionary<string, string>? NameTranslations { get; init; }

    [JsonPropertyName("humanEditedAt")]
    public IReadOnlyDictionary<string, DateTimeOffset>? HumanEditedAt { get; init; }

    public string? ExtractTranslatableLabel()
    {
        if (Portion is not { ValueKind: JsonValueKind.Object } obj)
            return null;

        string? type = ReadString(obj, "$type");
        return type switch
        {
            "NamedPortion" => ReadString(obj, "portionName"),
            "QuantityPortion" => FormatQuantity(obj),
            "VolumePortion" => FormatNamedMeasure(obj, "milliliters", "ml"),
            "WeightPortion" => FormatNamedMeasure(obj, "grams", "g"),
            "MeasuredPortion" => ReadString(obj, "name"),
            _ => ReadString(obj, "portionName") ?? ReadString(obj, "name")
        };
    }

    private static string? FormatQuantity(JsonElement obj)
    {
        string? unitName = ReadString(obj, "unitName");
        if (string.IsNullOrWhiteSpace(unitName)) return null;
        if (obj.TryGetProperty("count", out JsonElement countEl) && countEl.TryGetInt32(out int count))
            return string.Create(CultureInfo.InvariantCulture, $"{count} {unitName.Trim()}");
        return unitName.Trim();
    }

    private static string? FormatNamedMeasure(JsonElement obj, string numberProp, string suffix)
    {
        string? name = ReadString(obj, "name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (obj.TryGetProperty(numberProp, out JsonElement numEl) && numEl.TryGetDecimal(out decimal amount))
            return string.Create(CultureInfo.InvariantCulture, $"{name.Trim()} ({amount:0.##}{suffix})");
        return name.Trim();
    }

    private static string? ReadString(JsonElement obj, string propName)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                string? val = prop.Value.GetString();
                return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
            }
        }
        return null;
    }
}

internal sealed record MenuSubItemResponse
{
    [JsonPropertyName("id")]
    public Ulid Id { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("doNotTranslateName")]
    public bool DoNotTranslateName { get; init; }

    [JsonPropertyName("doNotTranslateDescription")]
    public bool DoNotTranslateDescription { get; init; }
}
