namespace Neaslator.Infrastructure.Diff;

public sealed record MenuSnapshot
{
    /// <summary>The menu's own title.</summary>
    /// <remarks>
    /// The snapshot held only <see cref="Sections"/>, so the menu's title was never a translation
    /// unit: it was not diffed, not sent to a provider, and had nothing to assemble into the
    /// completed event. A menu translated into twenty-nine languages read "Mezeler" in all of them
    /// while its sections read "Kalte Vorspeisen" and "冷前菜", and coverage reported complete —
    /// truthfully, because every unit it counted had been translated.
    /// <para>
    /// Defaulted rather than required so a snapshot deserialised from a row written before this
    /// field existed still loads. An empty title produces no unit, which is the same as before.
    /// </para>
    /// </remarks>
    public string Name { get; init; } = string.Empty;

    /// <summary>The menu's own description, or null when it has none.</summary>
    public string? Description { get; init; }

    public bool DoNotTranslateName { get; init; }

    public bool DoNotTranslateDescription { get; init; }

    public required IReadOnlyList<SectionSnapshot> Sections { get; init; }

    /// <summary>The menu's modifier groups; empty on a snapshot stored before modifiers were translated, so the next run translates them all.</summary>
    public IReadOnlyList<ModifierGroupSnapshot> ModifierGroups { get; init; } = [];

    /// <summary>Source language code recorded when this snapshot was saved, so a source-language change invalidates the diff.</summary>
    public string? SourceLanguageCode { get; init; }

    /// <summary>Target languages that completed cleanly on this snapshot. Languages absent from this list are translated even when source text did not change.</summary>
    public IReadOnlyList<string>? CompletedLanguages { get; init; }
}

public sealed record ModifierGroupSnapshot
{
    public required Ulid Id { get; init; }
    public required string Name { get; init; }
    public bool DoNotTranslateName { get; init; }
    public IReadOnlyList<ModifierOptionSnapshot> Options { get; init; } = [];

    /// <summary>Names a person wrote in menu-service, by language; they travel instead of the translator's.</summary>
    public IReadOnlyDictionary<string, string>? HumanNames { get; init; }
}

public sealed record ModifierOptionSnapshot
{
    public required Ulid Id { get; init; }
    public required string Name { get; init; }
    public bool DoNotTranslateName { get; init; }

    /// <inheritdoc cref="ModifierGroupSnapshot.HumanNames"/>
    public IReadOnlyDictionary<string, string>? HumanNames { get; init; }
}

public sealed record SectionSnapshot
{
    public required Ulid Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public bool DoNotTranslateName { get; init; }
    public bool DoNotTranslateDescription { get; init; }
    public required IReadOnlyList<ItemSnapshot> Items { get; init; }
}

public sealed record ItemSnapshot
{
    public required Ulid Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public bool DoNotTranslateName { get; init; }
    public bool DoNotTranslateDescription { get; init; }
    public IReadOnlyList<SubItemSnapshot> SubItems { get; init; } = [];
    public IReadOnlyList<PortionOptionSnapshot> Portions { get; init; } = [];
}

public sealed record PortionOptionSnapshot
{
    public required Ulid Id { get; init; }
    public required string Label { get; init; }
    public bool DoNotTranslate { get; init; }
    public IReadOnlyDictionary<string, string>? HumanNames { get; init; }
}

public sealed record SubItemSnapshot
{
    public required Ulid Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public bool DoNotTranslateName { get; init; }
    public bool DoNotTranslateDescription { get; init; }
}
