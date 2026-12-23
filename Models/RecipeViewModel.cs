using SPTarkov.Server.Core.Models.Enums.Hideout;

namespace HideoutCraftModifier.Models;

public class RecipeViewModel
{
    public string Id { get; set; } = "";
    public HideoutAreas AreaType { get; set; }
    public string AreaName => AreaType.ToString();
    public string EndProductId { get; set; } = "";
    public string EndProductName { get; set; } = "";
    public double ProductionTime { get; set; }
    public int Count { get; set; } = 1;
    public int ProductionLimitCount { get; set; }
    public bool Locked { get; set; }
    public bool Continuous { get; set; }
    public bool NeedFuelForAllProductionTime { get; set; }
    public bool IsEncoded { get; set; }
    public bool IsCodeProduction { get; set; }
    public List<RequirementViewModel> Requirements { get; set; } = [];
    public bool IsCustom { get; set; }
    public bool IsModified { get; set; }
    /// <summary>Why the recipe's quest unlock can't work, or null when it's fine / has no quest requirement.</summary>
    public string? QuestUnlockProblem { get; set; }
}

public class RequirementViewModel
{
    public string Type { get; set; } = "";
    public string? TemplateId { get; set; }
    public string? ItemName { get; set; }
    public int? AreaType { get; set; }
    public string? AreaName => AreaType.HasValue ? ((HideoutAreas)AreaType.Value).ToString() : null;
    public int? RequiredLevel { get; set; }
    public int? Count { get; set; }
    public bool? IsFunctional { get; set; }
    public string? QuestId { get; set; }
    public string? QuestName { get; set; }
    public int? Resource { get; set; }
}

public class ItemSearchResult
{
    public string TemplateId { get; set; } = "";
    public string Name { get; set; } = "";
    public override string ToString() => Name;
}

public class QuestSearchResult
{
    public string QuestId { get; set; } = "";
    public string Name { get; set; } = "";
    public override string ToString() => Name;
}

/// <summary>A profile the UI can pick, or the saved changes of one that no longer exists.</summary>
public record ProfileOption(string Id, string Name, int? Level, bool Exists, int ChangeCount, string? CanUndo)
{
    public string Label => Id == Services.ConfigMigration.LegacyKey ? Name : !Exists ? $"{Name} (deleted profile)" : Level is null ? Name : $"{Name} (level {Level})";
}

/// <summary>What copying or migrating changes into a profile would do. Shown before confirming.</summary>
public record TransferPreview
{
    /// <summary>Changes that will be written.</summary>
    public List<string> Applied { get; init; } = [];
    /// <summary>Changes of the target that will be lost.</summary>
    public List<string> Replaced { get; init; } = [];
    /// <summary>Source changes that can't work here, with the reason.</summary>
    public List<string> Unusable { get; init; } = [];
    /// <summary>Crafts in progress that will be lost.</summary>
    public List<string> LostCrafts { get; init; } = [];
    public bool TargetOnline { get; init; }
}
