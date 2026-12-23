using System.Text.Json.Serialization;

namespace HideoutCraftModifier.Models;

/// <summary>
/// Root config persisted to config.json. Every SPT profile has its own recipe changes.
/// </summary>
public record ModConfig
{
    /// <summary>
    /// Last config migration applied (see ConfigMigration). 0 = written before SPT 5.0.
    /// </summary>
    [JsonPropertyName("configVersion")]
    public int ConfigVersion { get; set; }

    /// <summary>
    /// Recipe changes by profile ID. Entries of deleted profiles are kept so their changes can
    /// still be copied. <see cref="ConfigMigration.LegacyKey"/> holds changes from before HCM 2.0
    /// while there is no profile to give them to.
    /// </summary>
    [JsonPropertyName("profiles")]
    public Dictionary<string, ProfileChanges> Profiles { get; set; } = [];

    /// <summary>
    /// Stations that appear in the "Add craft" station picker. Empty = show all.
    /// </summary>
    [JsonPropertyName("visibleStations")]
    public List<string> VisibleStations { get; set; } = [];

    // Before version 2 the changes were stored here, shared by every profile. Read only to migrate.
    [JsonPropertyName("modifications"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RecipeModification>? LegacyModifications { get; set; }

    [JsonPropertyName("additions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RecipeAddition>? LegacyAdditions { get; set; }

    [JsonPropertyName("removals"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LegacyRemovals { get; set; }
}

/// <summary>
/// A set of user changes: modifications (edits to existing recipes), additions (new recipes),
/// and removals (IDs of deleted original recipes).
/// </summary>
public record RecipeChanges
{
    [JsonPropertyName("modifications")]
    public List<RecipeModification> Modifications { get; set; } = [];

    [JsonPropertyName("additions")]
    public List<RecipeAddition> Additions { get; set; } = [];

    [JsonPropertyName("removals")]
    public List<string> Removals { get; set; } = [];

    [JsonIgnore]
    public int Count => Modifications.Count + Additions.Count + Removals.Count;
}

/// <summary>The changes of one profile.</summary>
public record ProfileChanges : RecipeChanges
{
    /// <summary>Last known profile name, shown once the profile itself is gone.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>The changes this profile had before the last copy or migration into it (undo).</summary>
    [JsonPropertyName("previous"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecipeChanges? Previous { get; set; }

    /// <summary>Where that last copy or migration came from.</summary>
    [JsonPropertyName("previousReplacedBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousReplacedBy { get; set; }
}

/// <summary>
/// Partial update for an existing recipe. Nullable fields mean "don't change".
/// </summary>
public record RecipeModification
{
    [JsonPropertyName("recipeId")]
    public string RecipeId { get; set; } = "";

    [JsonPropertyName("productionTime")]
    public double? ProductionTime { get; set; }

    [JsonPropertyName("count")]
    public int? Count { get; set; }

    [JsonPropertyName("productionLimitCount")]
    public int? ProductionLimitCount { get; set; }

    [JsonPropertyName("locked")]
    public bool? Locked { get; set; }

    [JsonPropertyName("continuous")]
    public bool? Continuous { get; set; }

    [JsonPropertyName("needFuelForAllProductionTime")]
    public bool? NeedFuelForAllProductionTime { get; set; }

    [JsonPropertyName("isEncoded")]
    public bool? IsEncoded { get; set; }

    [JsonPropertyName("isCodeProduction")]
    public bool? IsCodeProduction { get; set; }

    [JsonPropertyName("requirements")]
    public List<RequirementConfig>? Requirements { get; set; }
}

public record RecipeAddition
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("areaType")]
    public string AreaType { get; set; } = "";

    [JsonPropertyName("endProduct")]
    public string EndProduct { get; set; } = "";

    [JsonPropertyName("productionTime")]
    public double ProductionTime { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; } = 1;

    [JsonPropertyName("productionLimitCount")]
    public int ProductionLimitCount { get; set; }

    [JsonPropertyName("locked")]
    public bool Locked { get; set; }

    [JsonPropertyName("continuous")]
    public bool Continuous { get; set; }

    [JsonPropertyName("needFuelForAllProductionTime")]
    public bool NeedFuelForAllProductionTime { get; set; }

    [JsonPropertyName("isEncoded")]
    public bool IsEncoded { get; set; }

    [JsonPropertyName("isCodeProduction")]
    public bool IsCodeProduction { get; set; }

    [JsonPropertyName("requirements")]
    public List<RequirementConfig> Requirements { get; set; } = [];
}

/// <summary>
/// Represents a single requirement for a recipe. The Type field determines
/// which other fields are relevant:
///   - "Item": TemplateId + Count
///   - "Tool": TemplateId + IsFunctional
///   - "Area": AreaType (int enum) + RequiredLevel
///   - "QuestComplete": QuestId
///   - "Resource": TemplateId + Resource (amount)
/// </summary>
public record RequirementConfig
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("templateId")]
    public string? TemplateId { get; set; }

    [JsonPropertyName("areaType")]
    public int? AreaType { get; set; }

    [JsonPropertyName("requiredLevel")]
    public int? RequiredLevel { get; set; }

    [JsonPropertyName("count")]
    public int? Count { get; set; }

    [JsonPropertyName("isFunctional")]
    public bool? IsFunctional { get; set; }

    [JsonPropertyName("questId")]
    public string? QuestId { get; set; }

    [JsonPropertyName("resource")]
    public int? Resource { get; set; }
}
