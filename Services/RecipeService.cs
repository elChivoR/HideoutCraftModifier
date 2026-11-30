using System.Reflection;
using HideoutCraftModifier.Models;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Enums.Hideout;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.Locales;
using SPTarkov.Server.Core.Utils;

namespace HideoutCraftModifier.Services;

/// <summary>
/// Core service that manages CRUD operations on hideout crafting recipes.
/// Operates directly on SPT's in-memory HideoutTable so changes take effect
/// immediately without a server restart. Persists user changes to config.json
/// so they survive restarts.
/// </summary>
[Injectable(InjectionType.Singleton)]
public class RecipeService(
    ISptLogger<RecipeService> logger,
    HideoutTable hideoutTable,
    LocaleService localeService,
    ItemHelper itemHelper,
    ModHelper modHelper,
    JsonUtil jsonUtil,
    QuestUnlockService questUnlockService,
    SaveServer saveServer)
{
    /// <summary>
    /// Shortest allowed craft time. SPT's server never runs a craft for less than 5s after
    /// skill reductions, but the client counts down from the recipe value; below this the
    /// client can finish (and let the player take the product) before the server does,
    /// which duplicates the reward and kicks the player to the main menu.
    /// Vanilla's shortest recipe is also 10s.
    /// </summary>
    public const double MinProductionTime = 10;

    private ModConfig _config = new();
    private string _modPath = "";
    // Cached to avoid calling localeService.GetLocaleDb("en") on every item name resolution,
    // which was causing ~500ms delays when rendering the full recipe table.
    private Dictionary<string, string>? _localeCache;
    // Snapshot of all original SPT recipes taken before ApplyConfig() removes/modifies any.
    // Used to restore deleted or modified recipes without a server restart.
    private Dictionary<string, HideoutProduction> _originalRecipes = [];
    // The exact recipe objects present after Initialize. A mod loading later may add new
    // recipes or replace existing ones with new objects (same ID), which drops HCM's edits.
    private HashSet<HideoutProduction> _seenRecipes = new(ReferenceEqualityComparer.Instance);

    public static readonly List<string> AllStations =
        Enum.GetNames<HideoutAreas>()
            .Where(n => n != "NotSet" && n != "EmergencyWall")
            .OrderBy(n => n)
            .ToList();

    public static string PrettyStation(string? area) => area switch
    {
        "Vents"                 => "Vents",
        "Security"              => "Security",
        "WaterCloset"           => "Lavatory",
        "Stash"                 => "Stash",
        "Generator"             => "Generator",
        "Heating"               => "Heating",
        "WaterCollector"        => "Water Collector",
        "MedStation"            => "Medstation",
        "Kitchen"               => "Nutrition Unit",
        "RestSpace"             => "Rest Space",
        "Workbench"             => "Workbench",
        "IntelligenceCenter"    => "Intelligence Center",
        "ShootingRange"         => "Shooting Range",
        "Library"               => "Library",
        "ScavCase"              => "Scav Case",
        "Illumination"          => "Illumination",
        "PlaceOfFame"           => "Hall of Fame",
        "AirFilteringUnit"      => "Air Filtering Unit",
        "SolarPower"            => "Solar Power",
        "BoozeGenerator"        => "Booze Generator",
        "BitcoinFarm"           => "Bitcoin Farm",
        "ChristmasIllumination" => "Christmas Tree",
        "EmergencyWall"         => "Defective Wall",
        "Gym"                   => "Gym",
        "WeaponStand"           => "Weapon Rack",
        "WeaponStandSecondary"  => "Weapon Rack (2nd)",
        "EquipmentPresetsStand" => "Gear Rack",
        "CircleOfCultists"      => "Cultist Circle",
        _                       => System.Text.RegularExpressions.Regex.Replace(area ?? "", "(?<=[a-z])(?=[A-Z])", " ")
    };

    public ModConfig Config => _config;

    /// <summary>
    /// Loads config.json, caches English locale DB, and applies saved modifications
    /// to SPT's in-memory recipe list. Called once during server startup.
    /// </summary>
    public void Initialize()
    {
        _modPath = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
        var configPath = Path.Combine(_modPath, "config.json");
        if (!File.Exists(configPath))
        {
            File.WriteAllText(configPath, jsonUtil.Serialize(new ModConfig(), true));
            logger.Success("[HCM] Created default config.json");
        }
        _config = modHelper.GetJsonDataFromFile<ModConfig>(_modPath, "config.json") ?? new ModConfig();
        // Force English locale regardless of user's SPT language setting
        _localeCache = localeService.GetLocaleDb("en");
        // Deep-clone before ApplyConfig so the snapshot is not mutated when ApplyConfig
        // modifies the live recipe objects in place (same references otherwise).
        _originalRecipes = hideoutTable.Production.Recipes?
            .ToDictionary(r => (string)r.Id, Snapshot)
            ?? [];
        ApplyConfig();
        _seenRecipes = new(hideoutTable.Production.Recipes ?? [], ReferenceEqualityComparer.Instance);
        questUnlockService.Sync();

        // First-run (or upgrade from a version without visibleStations): seed from
        // stations that actually have at least one recipe so the bar isn't overwhelming.
        if (_config.VisibleStations.Count == 0)
        {
            _config.VisibleStations = hideoutTable.Production.Recipes?
                .Where(r => r.AreaType.HasValue)
                .Select(r => r.AreaType!.Value.ToString())
                .Where(AllStations.Contains)
                .Distinct()
                .OrderBy(a => a)
                .ToList() ?? [.. AllStations];
            SaveConfig();
        }
    }

    /// <summary>
    /// Resolves a template ID to a human-readable item name using SPT's locale database.
    /// Falls back to the raw template ID if no translation is found.
    /// </summary>
    public string ResolveItemName(string templateId)
    {
        _localeCache ??= localeService.GetLocaleDb("en");
        // SPT locale keys follow the pattern "{templateId} Name"
        return _localeCache.TryGetValue($"{templateId} Name", out var name) ? name : templateId;
    }

    public List<ItemSearchResult> SearchItems(string query, int maxResults = 15)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length < 2) return [];
        _localeCache ??= localeService.GetLocaleDb("en");

        return _localeCache
            .Where(kv => kv.Key.EndsWith(" Name") && kv.Value.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key[..^5])
            .Where(tpl => tpl.Length == 24 && itemHelper.IsValidItem(new MongoId(tpl), new HashSet<MongoId>()))
            .Take(maxResults)
            .Select(tpl => new ItemSearchResult
            {
                TemplateId = tpl,
                Name = _localeCache[$"{tpl} Name"]
            })
            .ToList();
    }

    public List<RecipeViewModel> GetAllRecipes()
    {
        var recipes = hideoutTable.Production.Recipes;
        if (recipes is null) return [];

        return recipes.Select(r => ToViewModel(r, _config.Additions.Any(a => IsAddedRecipe(r, a)))).ToList();
    }

    public List<string> GetCraftingAreaTypes()
    {
        var recipes = hideoutTable.Production.Recipes;
        if (recipes is null) return [];
        return recipes
            .Where(r => r.AreaType.HasValue)
            .Select(r => r.AreaType!.Value.ToString())
            .Distinct()
            .OrderBy(a => a)
            .ToList();
    }

    /// <summary>
    /// Returns the stations that should appear in the station bar.
    /// Always populated after Initialize() runs (seeded from stations-with-recipes on first run).
    /// </summary>
    public List<string> GetVisibleStations() => [.. _config.VisibleStations];

    public void SaveVisibleStations(List<string> stations)
    {
        _config.VisibleStations = [.. stations.OrderBy(s => s)];
        SaveConfig();
    }

    public RecipeViewModel? GetRecipe(string recipeId)
    {
        var recipe = FindRecipe(recipeId);
        if (recipe is null) return null;
        return ToViewModel(recipe, _config.Additions.Any(a => IsAddedRecipe(recipe, a)));
    }

    /// <summary>
    /// Modifies an existing recipe in memory and persists the change to config.json.
    /// Only non-null fields in the modification are applied (partial update).
    /// </summary>
    public void ModifyRecipe(string recipeId, RecipeModification mod)
    {
        var recipe = FindRecipe(recipeId);
        if (recipe is null) return;

        if (mod.ProductionTime.HasValue) mod.ProductionTime = ClampProductionTime(mod.ProductionTime.Value);

        // Apply only the fields that were explicitly set (nullable pattern for partial updates)
        if (mod.ProductionTime.HasValue) recipe.ProductionTime = mod.ProductionTime.Value;
        if (mod.Count.HasValue) recipe.Count = mod.Count.Value;
        if (mod.ProductionLimitCount.HasValue) recipe.ProductionLimitCount = mod.ProductionLimitCount.Value;
        if (mod.Locked.HasValue) recipe.Locked = mod.Locked.Value;
        if (mod.Continuous.HasValue) recipe.Continuous = mod.Continuous.Value;
        if (mod.NeedFuelForAllProductionTime.HasValue) recipe.NeedFuelForAllProductionTime = mod.NeedFuelForAllProductionTime.Value;
        if (mod.IsEncoded.HasValue) recipe.IsEncoded = mod.IsEncoded.Value;
        if (mod.IsCodeProduction.HasValue) recipe.IsCodeProduction = mod.IsCodeProduction.Value;
        if (mod.Requirements is not null) recipe.Requirements = mod.Requirements.Select(ToRequirement).ToList();

        var addition = _config.Additions.FirstOrDefault(a => a.Id == recipeId);
        if (addition is not null)
        {
            if (mod.ProductionTime.HasValue) addition.ProductionTime = mod.ProductionTime.Value;
            if (mod.Count.HasValue) addition.Count = mod.Count.Value;
            if (mod.ProductionLimitCount.HasValue) addition.ProductionLimitCount = mod.ProductionLimitCount.Value;
            if (mod.Locked.HasValue) addition.Locked = mod.Locked.Value;
            if (mod.Continuous.HasValue) addition.Continuous = mod.Continuous.Value;
            if (mod.NeedFuelForAllProductionTime.HasValue) addition.NeedFuelForAllProductionTime = mod.NeedFuelForAllProductionTime.Value;
            if (mod.IsEncoded.HasValue) addition.IsEncoded = mod.IsEncoded.Value;
            if (mod.IsCodeProduction.HasValue) addition.IsCodeProduction = mod.IsCodeProduction.Value;
            if (mod.Requirements is not null) addition.Requirements = mod.Requirements;
        }
        else
        {
            var existing = _config.Modifications.FirstOrDefault(m => m.RecipeId == recipeId);
            if (existing is not null)
                _config.Modifications.Remove(existing);
            mod.RecipeId = recipeId;
            _config.Modifications.Add(mod);
        }

        questUnlockService.Sync();
        SaveConfig();
    }

    /// <summary>
    /// Sets the craft time of many recipes at once, keeping every other saved change.
    /// newTime gets the current time and the original SPT time (null for custom recipes)
    /// and returns the new time, or null to leave that recipe alone. Saves once.
    /// Returns how many recipes changed.
    /// </summary>
    public int SetProductionTimes(IEnumerable<string> recipeIds, Func<double, double?, double?> newTime)
    {
        var changed = 0;
        foreach (var id in recipeIds)
        {
            var recipe = FindRecipe(id);
            if (recipe is null) continue;
            var original = _originalRecipes.TryGetValue(id, out var o) ? o.ProductionTime : null;
            var target = newTime(recipe.ProductionTime ?? 0, original);
            if (target is null) continue;
            var time = ClampProductionTime(target.Value);
            recipe.ProductionTime = time;

            var addition = _config.Additions.FirstOrDefault(a => a.Id == id);
            if (addition is not null)
            {
                addition.ProductionTime = time;
            }
            else
            {
                // Merge into the existing modification instead of replacing it,
                // so other edited fields are kept.
                var mod = _config.Modifications.FirstOrDefault(m => m.RecipeId == id);
                if (mod is null)
                {
                    mod = new RecipeModification { RecipeId = id };
                    _config.Modifications.Add(mod);
                }
                mod.ProductionTime = time;
            }
            changed++;
        }

        if (changed > 0) SaveConfig();
        return changed;
    }

    /// <summary>
    /// Creates a new recipe, injects it into SPT's in-memory table, and persists it.
    /// Returns the generated MongoId so the UI can select the new recipe.
    /// </summary>
    public string AddRecipe(RecipeAddition addition)
    {
        if (!Enum.TryParse<HideoutAreas>(addition.AreaType, out var areaType))
            throw new ArgumentException($"Unknown areaType '{addition.AreaType}'");

        var recipeId = new MongoId();
        addition.Id = (string)recipeId;
        addition.ProductionTime = ClampProductionTime(addition.ProductionTime);
        var recipe = BuildRecipe(addition, areaType);

        hideoutTable.Production.Recipes!.Add(recipe);

        _config.Additions.Add(addition);
        questUnlockService.Sync();
        SaveConfig();

        logger.Success($"[HCM] Added recipe: {ResolveItemName(addition.EndProduct)} in {addition.AreaType}");
        return recipe.Id;
    }

    /// <summary>
    /// Removes a recipe from memory. If it was user-added, removes from additions.
    /// If it was an original SPT recipe, tracks the ID in removals so it stays
    /// removed on next server start.
    /// </summary>
    public bool RemoveRecipe(string recipeId)
    {
        var recipes = hideoutTable.Production.Recipes;
        if (recipes is null) return false;

        var recipe = recipes.FirstOrDefault(r => ((string)r.Id) == recipeId);
        if (recipe is null) return false;

        recipes.Remove(recipe);

        // If this was a user-added recipe, just remove it from additions.
        // Otherwise, track the original recipe ID in removals for persistence.
        var addedRecipe = _config.Additions.FirstOrDefault(a => a.Id == recipeId);
        if (addedRecipe is not null)
        {
            _config.Additions.Remove(addedRecipe);
        }
        else
        {
            if (!_config.Removals.Contains(recipeId))
                _config.Removals.Add(recipeId);
        }

        var modification = _config.Modifications.FirstOrDefault(m => m.RecipeId == recipeId);
        if (modification is not null)
            _config.Modifications.Remove(modification);

        PurgeProductions([recipeId]);
        questUnlockService.Sync();
        SaveConfig();
        logger.Success($"[HCM] Removed recipe {recipeId}");
        return true;
    }

    /// <summary>
    /// Drops profile productions that point at recipes that no longer exist. SPT looks every
    /// profile production up in the recipe table on each hideout tick and logs
    /// "Could not find recipe ... for area type" forever if it is missing (e.g. an active
    /// continuous craft such as the Water Collector filter whose recipe was deleted).
    /// </summary>
    private void PurgeProductions(IEnumerable<string> recipeIds)
    {
        var ids = recipeIds.Select(id => new MongoId(id)).ToList();
        foreach (var profile in saveServer.GetProfiles().Values)
        {
            var production = profile.CharacterData?.PmcData?.Hideout?.Production;
            if (production is null) continue;
            foreach (var id in ids) production.Remove(id);
        }
    }

    public bool IsModified(string recipeId) =>
        _config.Modifications.Any(m => m.RecipeId == recipeId);

    /// <summary>
    /// Clones a set of recipes to a different hideout station by creating new additions.
    /// Returns the number of recipes successfully cloned.
    /// </summary>
    public int CloneRecipes(IEnumerable<string> recipeIds, string targetAreaType)
    {
        var count = 0;
        foreach (var recipeId in recipeIds)
        {
            var vm = GetRecipe(recipeId);
            if (vm is null) continue;
            AddRecipe(new RecipeAddition
            {
                AreaType = targetAreaType,
                EndProduct = vm.EndProductId,
                ProductionTime = vm.ProductionTime,
                Count = vm.Count,
                ProductionLimitCount = vm.ProductionLimitCount,
                Locked = vm.Locked,
                Continuous = false, // continuous crafts only work on the two vanilla recipes
                NeedFuelForAllProductionTime = vm.NeedFuelForAllProductionTime,
                IsEncoded = vm.IsEncoded,
                IsCodeProduction = vm.IsCodeProduction,
                Requirements = vm.Requirements.Select(r => new RequirementConfig
                {
                    Type = r.Type,
                    TemplateId = r.TemplateId,
                    AreaType = r.AreaType,
                    RequiredLevel = r.RequiredLevel,
                    Count = r.Count,
                    IsFunctional = r.IsFunctional,
                    QuestId = r.QuestId,
                    Resource = r.Resource
                }).ToList()
            });
            count++;
        }
        return count;
    }

    /// <summary>
    /// Returns ViewModels for all original SPT recipes that the user has deleted,
    /// so the UI can display and restore them.
    /// </summary>
    public List<RecipeViewModel> GetRemovedRecipes()
    {
        return _config.Removals
            .Select(id => _originalRecipes.TryGetValue(id, out var r) ? ToViewModel(r, false) : null)
            .Where(vm => vm is not null)
            .Cast<RecipeViewModel>()
            .ToList();
    }

    /// <summary>
    /// Restores a recipe to its original SPT state.
    /// For deleted recipes: re-adds to the live table and removes from Removals.
    /// For modified recipes: reverts live fields to snapshot values and removes from Modifications.
    /// </summary>
    /// <summary>
    /// Returns true if the recipe has any user-applied changes (modification or removal).
    /// </summary>
    public bool HasUserChanges(string recipeId) =>
        _config.Removals.Contains(recipeId) || _config.Modifications.Any(m => m.RecipeId == recipeId);

    /// <summary>
    /// Restores a recipe to its original SPT values. Returns true if changes were actually
    /// reverted, false if there was nothing to restore (recipe already at original state).
    /// </summary>
    public bool RestoreRecipe(string recipeId)
    {
        if (!_originalRecipes.TryGetValue(recipeId, out var original)) return false;

        var recipes = hideoutTable.Production.Recipes;
        if (recipes is null) return false;

        var didSomething = false;

        // Restore deleted recipe
        if (_config.Removals.Contains(recipeId))
        {
            _config.Removals.Remove(recipeId);
            recipes.Add(original);
            didSomething = true;
        }

        // Revert modifications by copying original field values back onto the live recipe
        var modification = _config.Modifications.FirstOrDefault(m => m.RecipeId == recipeId);
        if (modification is not null)
        {
            _config.Modifications.Remove(modification);
            var live = recipes.FirstOrDefault(r => (string)r.Id == recipeId);
            if (live is not null)
            {
                live.ProductionTime = original.ProductionTime;
                live.Count = original.Count;
                live.ProductionLimitCount = original.ProductionLimitCount;
                live.Locked = original.Locked;
                live.Continuous = original.Continuous;
                live.NeedFuelForAllProductionTime = original.NeedFuelForAllProductionTime;
                live.IsEncoded = original.IsEncoded;
                live.IsCodeProduction = original.IsCodeProduction;
                live.Requirements = original.Requirements;
            }
            didSomething = true;
        }

        if (!didSomething) return false;

        questUnlockService.Sync();
        SaveConfig();
        logger.Success($"[HCM] Restored recipe {recipeId}");
        return true;
    }

    /// <summary>
    /// Applies saved config to SPT's in-memory recipe list on startup.
    /// Order matters: removals first, then modifications, then additions.
    /// </summary>
    /// <summary>
    /// Second pass, run after every other mod has loaded. Mods that load after (or at the same
    /// priority as) HCM can add recipes HCM never saw, or replace recipes and quests with new
    /// objects (e.g. Quest Backport), which drops HCM's edits and injected quest unlocks.
    /// Their recipes become the new "original" and saved edits/removals are applied again.
    /// </summary>
    public void ApplyLateRecipes()
    {
        var recipes = hideoutTable.Production.Recipes;
        if (recipes is null) return;

        var late = recipes
            .Where(r => !_seenRecipes.Contains(r) && _config.Additions.All(a => a.Id != (string)r.Id))
            .ToList();
        // Quests may have been replaced too, losing the injected unlock rewards, so the
        // quest sync below always runs even when no recipe changed.
        foreach (var recipe in late) _originalRecipes[(string)recipe.Id] = Snapshot(recipe);
        var lateIds = late.Select(r => (string)r.Id).ToHashSet();

        var removedCount = recipes.RemoveAll(r => lateIds.Contains((string)r.Id) && _config.Removals.Contains((string)r.Id));
        var modifiedCount = 0;
        foreach (var mod in _config.Modifications.Where(m => lateIds.Contains(m.RecipeId)))
        {
            var recipe = recipes.FirstOrDefault(r => (string)r.Id == mod.RecipeId);
            if (recipe is null) continue;
            ApplyModification(recipe, mod);
            modifiedCount++;
        }

        questUnlockService.Sync();
        if (removedCount + modifiedCount > 0)
            logger.Success($"[HCM] Applied config to recipes added or replaced by other mods: {modifiedCount} modified, {removedCount} removed");
    }

    private HideoutProduction Snapshot(HideoutProduction recipe) =>
        jsonUtil.Deserialize<HideoutProduction>(jsonUtil.Serialize(recipe))!;

    private void ApplyModification(HideoutProduction recipe, RecipeModification mod)
    {
        if (mod.ProductionTime.HasValue) recipe.ProductionTime = mod.ProductionTime.Value;
        if (mod.Count.HasValue) recipe.Count = mod.Count.Value;
        if (mod.ProductionLimitCount.HasValue) recipe.ProductionLimitCount = mod.ProductionLimitCount.Value;
        if (mod.Locked.HasValue) recipe.Locked = mod.Locked.Value;
        if (mod.Continuous.HasValue) recipe.Continuous = mod.Continuous.Value;
        if (mod.NeedFuelForAllProductionTime.HasValue) recipe.NeedFuelForAllProductionTime = mod.NeedFuelForAllProductionTime.Value;
        if (mod.IsEncoded.HasValue) recipe.IsEncoded = mod.IsEncoded.Value;
        if (mod.IsCodeProduction.HasValue) recipe.IsCodeProduction = mod.IsCodeProduction.Value;
        if (mod.Requirements is not null) recipe.Requirements = mod.Requirements.Select(ToRequirement).ToList();
    }

    private void ApplyConfig()
    {
        var recipes = hideoutTable.Production.Recipes;
        if (recipes is null) return;

        var removedCount = 0;
        foreach (var recipeId in _config.Removals)
        {
            var recipe = recipes.FirstOrDefault(r => ((string)r.Id) == recipeId);
            if (recipe is not null)
            {
                recipes.Remove(recipe);
                removedCount++;
            }
        }

        // Configs saved by older versions could hold craft times below the minimum.
        var clampedCount = 0;
        foreach (var mod in _config.Modifications.Where(m => m.ProductionTime < MinProductionTime))
        {
            mod.ProductionTime = MinProductionTime;
            clampedCount++;
        }
        foreach (var addition in _config.Additions.Where(a => a.ProductionTime < MinProductionTime))
        {
            addition.ProductionTime = MinProductionTime;
            clampedCount++;
        }
        if (clampedCount > 0)
            logger.Warning($"[HCM] Raised {clampedCount} craft time(s) to the {MinProductionTime}s minimum (shorter crafts break taking the product)");
        // Continuous crafts only work on the vanilla recipes that are already continuous
        // (water collector, bitcoin farm); on any other recipe the product can never be taken.
        var continuousFixed = 0;
        foreach (var mod in _config.Modifications.Where(m => m.Continuous == true
                     && !(_originalRecipes.TryGetValue(m.RecipeId, out var orig) && orig.Continuous == true)))
        {
            mod.Continuous = null;
            continuousFixed++;
        }
        foreach (var addition in _config.Additions.Where(a => a.Continuous))
        {
            addition.Continuous = false;
            continuousFixed++;
        }
        if (continuousFixed > 0)
            logger.Warning($"[HCM] Turned off Continuous on {continuousFixed} recipe(s): it only works on the vanilla Water Collector and Bitcoin Farm recipes");
        var needsSave = clampedCount > 0 || continuousFixed > 0;

        var modifiedCount = 0;
        foreach (var mod in _config.Modifications)
        {
            var recipe = recipes.FirstOrDefault(r => ((string)r.Id) == mod.RecipeId);
            if (recipe is null) continue; // may be added by a mod that loads after HCM, see ApplyLateRecipes

            ApplyModification(recipe, mod);
            modifiedCount++;
        }

        var addedCount = 0;
        foreach (var addition in _config.Additions)
        {
            if (!Enum.TryParse<HideoutAreas>(addition.AreaType, out var areaType))
            {
                logger.Warning($"[HCM] Skipping addition with unknown areaType '{addition.AreaType}' — remove it from config.json");
                continue;
            }
            if (string.IsNullOrEmpty(addition.Id))
            {
                addition.Id = (string)new MongoId();
                needsSave = true;
            }
            recipes.Add(BuildRecipe(addition, areaType));
            addedCount++;
        }
        if (needsSave) SaveConfig();

        if (removedCount + modifiedCount + addedCount > 0)
            logger.Success($"[HCM] Applied config: {addedCount} added, {modifiedCount} modified, {removedCount} removed");
    }

    /// <summary>
    /// Persists config to disk on a background thread to avoid blocking the UI.
    /// </summary>
    private void SaveConfig()
    {
        var configPath = Path.Combine(_modPath, "config.json");
        var json = jsonUtil.Serialize(_config, true);
        Task.Run(() => File.WriteAllTextAsync(configPath, json));
    }

    private static double ClampProductionTime(double seconds) => Math.Max(seconds, MinProductionTime);

    /// <summary>
    /// Builds the live recipe for a user addition. Shared by AddRecipe and ApplyConfig so a
    /// recipe behaves the same in the session it was created as after a server restart.
    /// </summary>
    private HideoutProduction BuildRecipe(RecipeAddition addition, HideoutAreas areaType)
    {
        return new HideoutProduction
        {
            Id = new MongoId(addition.Id),
            AreaType = areaType,
            ProductionTime = addition.ProductionTime,
            EndProduct = new MongoId(addition.EndProduct),
            Count = addition.Count,
            ProductionLimitCount = addition.ProductionLimitCount,
            Requirements = addition.Requirements.Select(ToRequirement).ToList(),
            Locked = addition.Locked,
            Continuous = addition.Continuous,
            NeedFuelForAllProductionTime = addition.NeedFuelForAllProductionTime,
            IsEncoded = addition.IsEncoded,
            IsCodeProduction = addition.IsCodeProduction
        };
    }

    private HideoutProduction? FindRecipe(string recipeId)
    {
        return hideoutTable.Production.Recipes?.FirstOrDefault(r => ((string)r.Id) == recipeId);
    }

    private RecipeViewModel ToViewModel(HideoutProduction recipe, bool isCustom)
    {
        var endProductId = (string)recipe.EndProduct;
        var recipeId = (string)recipe.Id;
        return new RecipeViewModel
        {
            Id = recipeId,
            AreaType = recipe.AreaType ?? HideoutAreas.NotSet,
            EndProductId = endProductId,
            EndProductName = ResolveItemName(endProductId),
            ProductionTime = recipe.ProductionTime ?? 0,
            Count = recipe.Count ?? 1,
            ProductionLimitCount = recipe.ProductionLimitCount ?? 0,
            Locked = recipe.Locked ?? false,
            Continuous = recipe.Continuous ?? false,
            NeedFuelForAllProductionTime = recipe.NeedFuelForAllProductionTime ?? false,
            IsEncoded = recipe.IsEncoded ?? false,
            IsCodeProduction = recipe.IsCodeProduction ?? false,
            IsCustom = isCustom,
            IsModified = !isCustom && IsModified(recipeId),
            QuestUnlockProblem = questUnlockService.GetProblem(recipeId),
            Requirements = recipe.Requirements?.Select(r => new RequirementViewModel
            {
                Type = r.Type ?? "",
                TemplateId = r.TemplateId,
                ItemName = r.TemplateId is not null ? ResolveItemName(r.TemplateId) : null,
                AreaType = r.AreaType,
                RequiredLevel = r.RequiredLevel,
                Count = r.Count,
                IsFunctional = r.IsFunctional,
                QuestId = r.QuestId,
                QuestName = r.QuestId is not null ? questUnlockService.ResolveQuestName(r.QuestId) : null,
                Resource = r.Resource
            }).ToList() ?? []
        };
    }

    private static bool IsAddedRecipe(HideoutProduction recipe, RecipeAddition addition)
    {
        // Match on the unique recipe Id, not EndProduct/AreaType — otherwise a custom
        // recipe for an item/area that also has a default recipe would flag both as custom.
        return !string.IsNullOrEmpty(addition.Id) && (string)recipe.Id == addition.Id;
    }

    /// <summary>
    /// Maps a config requirement to SPT's Requirement model.
    /// MongoId requires explicit null casting because its parameterless constructor
    /// generates a new ID instead of representing null.
    /// </summary>
    private static Requirement ToRequirement(RequirementConfig config)
    {
        return new Requirement
        {
            Type = config.Type,
            TemplateId = config.TemplateId is not null ? new MongoId(config.TemplateId) : (MongoId?)null,
            AreaType = config.AreaType,
            RequiredLevel = config.RequiredLevel,
            Count = config.Count,
            IsFunctional = config.IsFunctional ?? false,
            IsEncoded = false,
            QuestId = config.QuestId is not null ? new MongoId(config.QuestId) : (MongoId?)null,
            Resource = config.Resource
        };
    }
}
