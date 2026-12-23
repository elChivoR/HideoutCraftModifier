using System.Reflection;
using HideoutCraftModifier.Models;
using HideoutCraftModifier.Patches;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Helpers.Commerce;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Enums.Hideout;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.Locales;
using SPTarkov.Server.Core.Services.Profile;
using SPTarkov.Server.Core.Utils;
using Path = System.IO.Path;

namespace HideoutCraftModifier.Services;

/// <summary>
/// Core service that manages each profile's hideout recipe changes. SPT's recipe table is
/// left as it is: a profile with changes gets its own list (see ProfileView), which replaces
/// the shared one whenever SPT works for that profile, so changes need no server restart.
/// Persists the changes to config.json so they survive restarts.
/// </summary>
[Injectable(InjectionType.Singleton)]
public partial class RecipeService(
    ISptLogger<RecipeService> logger,
    HideoutTable hideoutTable,
    TemplateTable templateTable,
    LocaleService localeService,
    ItemHelper itemHelper,
    RewardHelper rewardHelper,
    ModHelper modHelper,
    JsonUtil jsonUtil,
    HttpResponseUtil httpResponseUtil,
    QuestUnlockService questUnlockService,
    ProfileActivityService profileActivityService,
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
    // Several administrators can edit at once: every change of _config happens under this lock.
    private readonly Lock _gate = new();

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

    /// <summary>Why profiles are not getting their recipes, or why the config can't be saved. Null when all is well.</summary>
    public string? Problem => _patchProblem ?? _saveProblem;
    private string? _patchProblem;
    private string? _saveProblem;

    /// <summary>Profile picked last in the UI, so reopening the page returns to it.</summary>
    public string? LastSelectedProfile { get; set; }

    /// <summary>
    /// Loads config.json, caches English locale DB, and gives every profile its recipes.
    /// Called once during server startup, after SPT has loaded the profiles.
    /// </summary>
    public void Initialize()
    {
        _modPath = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
        var configPath = Path.Combine(_modPath, "config.json");
        if (!File.Exists(configPath))
        {
            File.WriteAllText(configPath, jsonUtil.Serialize(new ModConfig { ConfigVersion = ConfigMigration.CurrentVersion }, true));
            logger.Success("[HCM] Created default config.json");
        }
        try
        {
            _config = modHelper.GetJsonDataFromFile<ModConfig>(_modPath, "config.json") ?? new ModConfig();
        }
        catch (Exception)
        {
            // Let the server stop: without the custom recipes, SPT would delete their crafts in progress
            logger.Error($"[HCM] config.json is damaged and can't be read. The server stops here to protect crafts in progress. Fix the file, or delete it to start without recipe changes: {configPath}");
            throw;
        }
        // Force English locale regardless of user's SPT language setting
        _localeCache = localeService.GetLocaleDb("en");

        lock (_gate)
        {
            if (_config.ConfigVersion < ConfigMigration.CurrentVersion) MigrateConfig(configPath);
            ApplyPatches();

            var changed = Normalize();
            changed |= AddMissingProfiles();
            // Deleted profiles that had no changes leave nothing worth keeping
            foreach (var (id, changes) in _config.Profiles.ToList())
                if (changes is { Count: 0, Previous: null } && !ProfileExists(id)) changed |= _config.Profiles.Remove(id);
            foreach (var (id, changes) in _config.Profiles)
            {
                if (!Publish(id) || changes.Count == 0) continue;
                logger.Success($"[HCM] Applied config to profile {changes.Name ?? id}: {changes.Additions.Count} added, {changes.Modifications.Count} modified, {changes.Removals.Count} removed");
            }

            // First-run (or upgrade from a version without visibleStations): seed from
            // stations that actually have at least one recipe so the bar isn't overwhelming.
            if (_config.VisibleStations.Count == 0)
            {
                _config.VisibleStations = BaseRecipes()
                    .Concat(ProfileScope.Views.Values.SelectMany(v => v.Recipes))
                    .Select(r => r.AreaType.ToString())
                    .Where(AllStations.Contains)
                    .Distinct()
                    .OrderBy(a => a)
                    .ToList();
                changed = true;
            }
            if (changed) SaveConfig();
        }
    }

    private void MigrateConfig(string configPath)
    {
        var backupName = _config.ConfigVersion < 1 ? "config.pre-5.0.json" : $"config.v{_config.ConfigVersion}.json";
        var backupPath = Path.Combine(_modPath, backupName);
        try
        {
            if (!File.Exists(backupPath))
            {
                // Copy + rename, so an interrupted copy is never taken for a valid backup
                File.Copy(configPath, backupPath + ".tmp", true);
                File.Move(backupPath + ".tmp", backupPath);
            }
        }
        catch (Exception ex)
        {
            // Work with the old changes in memory, but leave the file alone: the next start retries.
            logger.Warning($"[HCM] Could not back up config.json, it won't be saved until the next start: {ex.Message}");
            _saveProblem = $"config.json could not be backed up before its migration, so changes made now are not saved: {ex.Message}";
        }

        var profileIds = saveServer.GetProfiles().Keys.Select(id => (string)id).ToList();
        var dropped = ConfigMigration.Migrate(_config, profileIds, Clone);
        if (dropped > 0)
            logger.Warning($"[HCM] Dropped {dropped} saved change(s) on recipes that craft a different product in SPT 5.0. Your previous config is in {backupName}");
        if (_config.Profiles.ContainsKey(ConfigMigration.LegacyKey))
            logger.Warning("[HCM] Recipe changes are now per profile, but there are no profiles yet: yours are kept for the first one");
        else if (_config.Profiles.Count > 0)
            logger.Success($"[HCM] Recipe changes are now per profile: copied yours to {_config.Profiles.Count} profile(s). Your previous config is in {backupName}");
        foreach (var id in _config.Profiles.Keys) UpdateName(id);
        SaveConfig();
    }

    /// <summary>
    /// Gives every profile that isn't in the config yet its own entry. They start without
    /// changes, except that old shared changes still waiting for a profile go to them.
    /// Returns true if the config changed.
    /// </summary>
    private bool AddMissingProfiles()
    {
        var missing = saveServer.GetProfiles().Keys.Select(id => (string)id).Where(id => !_config.Profiles.ContainsKey(id)).ToList();
        if (missing.Count == 0) return false;

        _config.Profiles.Remove(ConfigMigration.LegacyKey, out var waiting);
        foreach (var id in missing)
        {
            var changes = _config.Profiles[id] = new ProfileChanges();
            if (waiting is not null) Write(changes, Clone(waiting));
            UpdateName(id);
            logger.Success($"[HCM] Added profile {DisplayName(id)} to the config with {changes.Count} recipe change(s)");
        }
        return true;
    }

    /// <summary>
    /// Called when a player starts the game: a profile created while the server was running
    /// gets its entry now. Never throws, so a problem here can't keep the player from entering.
    /// </summary>
    public void RegisterProfile(MongoId profileId)
    {
        try
        {
            lock (_gate)
            {
                if (_config.Profiles.ContainsKey(profileId) || !ProfileExists(profileId)) return;
                var before = _config.Profiles.Keys.ToHashSet();
                AddMissingProfiles();
                foreach (var id in _config.Profiles.Keys.Where(id => !before.Contains(id))) Publish(id);
                SaveConfig();
            }
        }
        catch (Exception ex)
        {
            logger.Error($"[HCM] Could not add profile {profileId} to the config: {ex.Message}");
        }
    }

    /// <summary>
    /// Installs the patches and checks that SPT's own code really sees a profile's recipes.
    /// Without them every profile would silently get the original ones.
    /// </summary>
    private void ApplyPatches()
    {
        try
        {
            ProfileScopePatches.Apply(hideoutTable, templateTable, httpResponseUtil, RegisterProfile);

            var questId = templateTable.Quests.Keys.First();
            var probe = new HideoutProduction
            {
                Id = new MongoId(), AreaType = HideoutAreas.Workbench, EndProduct = new MongoId(), ProductionTime = 1, Count = 1,
                ProductionLimitCount = 0, Locked = true, Continuous = false, NeedFuelForAllProductionTime = false,
                IsEncoded = false, IsCodeProduction = false,
                Requirements = [new Requirement { Type = "QuestComplete", QuestId = questId }]
            };
            var reward = new Reward
            {
                Id = new MongoId(), Type = RewardType.ProductionScheme, TraderId = new((int)probe.AreaType),
                Items = [new Item { Id = new MongoId(), Template = probe.EndProduct }]
            };
            var rewards = new Dictionary<string, List<Reward>> { ["Success"] = [reward] };
            var view = new ProfileView([probe], new Dictionary<MongoId, Dictionary<string, List<Reward>>> { [questId] = rewards }, new Dictionary<string, string>());
            var works = ProfileScope.With(view, () =>
                rewardHelper.GetRewardProductionMatch(reward, questId) is [var match] && ReferenceEquals(match, probe)
                && ReferenceEquals(templateTable.Quests[questId].Rewards, rewards));
            if (!works) throw new InvalidOperationException("SPT does not see the recipes of a profile");
        }
        catch (Exception ex)
        {
            _patchProblem = $"HCM could not hook into this SPT version, so every profile is using the original recipes: {ex.Message}";
            logger.Error($"[HCM] {_patchProblem}");
        }
    }

    /// <summary>
    /// Second pass, run after every other mod has loaded. Mods that load after (or at the same
    /// priority as) HCM can add recipes or replace recipes and quests with new objects (e.g.
    /// Quest Backport), so every profile's list is built again on top of theirs.
    /// </summary>
    public void ApplyLateRecipes()
    {
        lock (_gate)
            foreach (var id in _config.Profiles.Keys) Publish(id);
    }

    /// <summary>SPT's own recipes (with those of other mods), as they were before any HCM change.</summary>
    private List<HideoutProduction> BaseRecipes() => ProfileScope.With(null, () => hideoutTable.Production.Recipes) ?? [];

    private RecipeChanges ChangesOf(string profileId) =>
        _config.Profiles.TryGetValue(profileId, out var changes) ? changes : new RecipeChanges();

    private ProfileChanges EditableChangesOf(string profileId)
    {
        if (!_config.Profiles.TryGetValue(profileId, out var changes))
            _config.Profiles[profileId] = changes = new ProfileChanges();
        return changes;
    }

    /// <summary>The view a profile has in game. Built on the spot for deleted profiles, which have none.</summary>
    private ProfileView ViewOf(string profileId)
    {
        if (PublishedView(profileId) is { } view) return view;
        var changes = ChangesOf(profileId);
        return changes.Count > 0
            ? questUnlockService.BuildView(BuildRecipes(changes))
            : new ProfileView(BaseRecipes(), new Dictionary<MongoId, Dictionary<string, List<Reward>>>(), new Dictionary<string, string>());
    }

    /// <summary>Gives the profile its current recipes. Returns false for a profile that doesn't exist.</summary>
    private bool Publish(string profileId)
    {
        if (!ProfileExists(profileId)) return false;
        UpdateName(profileId);
        var changes = ChangesOf(profileId);
        if (changes.Count > 0)
            ProfileScope.Views[new MongoId(profileId)] = questUnlockService.BuildView(BuildRecipes(changes));
        else
            ProfileScope.Views.TryRemove(new MongoId(profileId), out _);
        return true;
    }

    /// <summary>
    /// Publishes and saves edited changes, and drops crafts in progress whose recipe is gone.
    /// SPT looks every profile production up in the recipe list on each hideout tick and logs
    /// "Could not find recipe ... for area type" forever if it is missing (e.g. an active
    /// continuous craft such as the Water Collector filter whose recipe was deleted).
    /// </summary>
    private void Commit(string profileId)
    {
        var before = RecipeIds(PublishedRecipes(profileId));
        Publish(profileId);
        var production = Productions(profileId);
        foreach (var id in LostCrafts(profileId, before, RecipeIds(PublishedRecipes(profileId))))
            production!.Remove(id);
        SaveConfig();
    }

    private ProfileView? PublishedView(string profileId) =>
        ProfileExists(profileId) ? ProfileScope.Views.GetValueOrDefault(new MongoId(profileId)) : null;

    /// <summary>The recipes the profile has in game right now.</summary>
    private List<HideoutProduction> PublishedRecipes(string profileId) => PublishedView(profileId)?.Recipes ?? BaseRecipes();

    private static HashSet<MongoId> RecipeIds(List<HideoutProduction> recipes) => recipes.Select(r => r.Id).ToHashSet();

    private Dictionary<MongoId, Production?>? Productions(string profileId) =>
        FindProfile(profileId)?.CharacterData?.PmcData?.Hideout?.Production;

    private List<MongoId> LostCrafts(string profileId, HashSet<MongoId> before, HashSet<MongoId> after) =>
        Productions(profileId)?.Keys.Where(id => before.Contains(id) && !after.Contains(id)).ToList() ?? [];

    /// <summary>
    /// A profile's recipe list. Order matters: removals first, then modifications, then additions.
    /// Untouched recipes are shared with SPT's table; modified ones are copies.
    /// </summary>
    private List<HideoutProduction> BuildRecipes(RecipeChanges changes)
    {
        var removals = changes.Removals.ToHashSet();
        var modifications = changes.Modifications.GroupBy(m => m.RecipeId).ToDictionary(g => g.Key, g => g.Last());
        var recipes = new List<HideoutProduction>();
        foreach (var original in BaseRecipes())
        {
            var id = (string)original.Id;
            if (removals.Contains(id)) continue;
            var recipe = original;
            if (modifications.TryGetValue(id, out var mod))
            {
                recipe = Snapshot(original);
                ApplyModification(recipe, mod);
            }
            recipes.Add(recipe);
        }
        foreach (var addition in changes.Additions)
        {
            if (Enum.TryParse<HideoutAreas>(addition.AreaType, out var areaType))
                recipes.Add(BuildRecipe(addition, areaType));
            else
                logger.Warning($"[HCM] Skipping addition with unknown areaType '{addition.AreaType}' — remove it from config.json");
        }
        return recipes;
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

    public List<RecipeViewModel> GetAllRecipes(string profileId)
    {
        lock (_gate)
        {
            var changes = ChangesOf(profileId);
            var view = ViewOf(profileId);
            return view.Recipes.Select(r => ToViewModel(r, changes, view)).ToList();
        }
    }

    /// <summary>
    /// Returns the stations that should appear in the station bar.
    /// Always populated after Initialize() runs (seeded from stations-with-recipes on first run).
    /// </summary>
    public List<string> GetVisibleStations() => [.. _config.VisibleStations];

    public void SaveVisibleStations(List<string> stations)
    {
        lock (_gate)
        {
            _config.VisibleStations = [.. stations.OrderBy(s => s)];
            SaveConfig();
        }
    }

    /// <summary>
    /// Modifies one of the profile's recipes and persists the change.
    /// Only non-null fields in the modification are applied (partial update).
    /// </summary>
    public void ModifyRecipe(string profileId, string recipeId, RecipeModification mod)
    {
        lock (_gate)
        {
            if (ViewOf(profileId).Recipes.All(r => (string)r.Id != recipeId)) return;
            if (mod.ProductionTime.HasValue) mod.ProductionTime = ClampProductionTime(mod.ProductionTime.Value);

            var changes = EditableChangesOf(profileId);
            var addition = changes.Additions.FirstOrDefault(a => a.Id == recipeId);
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
                changes.Modifications.RemoveAll(m => m.RecipeId == recipeId);
                mod.RecipeId = recipeId;
                changes.Modifications.Add(mod);
            }
            Commit(profileId);
        }
    }

    /// <summary>
    /// Sets the craft time of many recipes at once, keeping every other saved change.
    /// newTime gets the current time and the original SPT time (null for custom recipes)
    /// and returns the new time, or null to leave that recipe alone. Saves once.
    /// Returns how many recipes changed.
    /// </summary>
    public int SetProductionTimes(string profileId, IEnumerable<string> recipeIds, Func<double, double?, double?> newTime)
    {
        lock (_gate)
        {
            var current = ViewOf(profileId).Recipes.ToLookup(r => (string)r.Id);
            var originals = BaseRecipes().ToLookup(r => (string)r.Id);
            var changes = EditableChangesOf(profileId);
            var changed = 0;
            foreach (var id in recipeIds)
            {
                if (current[id].FirstOrDefault() is not { } recipe) continue;
                var target = newTime(recipe.ProductionTime, originals[id].FirstOrDefault()?.ProductionTime);
                if (target is null) continue;
                var time = ClampProductionTime(target.Value);

                var addition = changes.Additions.FirstOrDefault(a => a.Id == id);
                if (addition is not null)
                {
                    addition.ProductionTime = time;
                }
                else
                {
                    // Merge into the existing modification instead of replacing it,
                    // so other edited fields are kept.
                    var mod = changes.Modifications.FirstOrDefault(m => m.RecipeId == id);
                    if (mod is null)
                    {
                        mod = new RecipeModification { RecipeId = id };
                        changes.Modifications.Add(mod);
                    }
                    mod.ProductionTime = time;
                }
                changed++;
            }

            if (changed > 0) Commit(profileId);
            return changed;
        }
    }

    /// <summary>
    /// Creates a new recipe for the profile and persists it.
    /// Returns the generated MongoId so the UI can select the new recipe.
    /// </summary>
    public string AddRecipe(string profileId, RecipeAddition addition)
    {
        lock (_gate)
        {
            PrepareAddition(addition);
            EditableChangesOf(profileId).Additions.Add(addition);
            Commit(profileId);
        }
        logger.Success($"[HCM] Added recipe: {ResolveItemName(addition.EndProduct)} in {addition.AreaType}");
        return addition.Id!;
    }

    private static void PrepareAddition(RecipeAddition addition)
    {
        if (!Enum.TryParse<HideoutAreas>(addition.AreaType, out _))
            throw new ArgumentException($"Unknown areaType '{addition.AreaType}'");
        addition.Id = (string)new MongoId();
        addition.ProductionTime = ClampProductionTime(addition.ProductionTime);
    }

    /// <summary>
    /// Removes recipes from the profile. User-added ones are dropped from additions; for
    /// original SPT recipes the ID is tracked in removals so they stay removed.
    /// </summary>
    public void RemoveRecipes(string profileId, IEnumerable<string> recipeIds)
    {
        lock (_gate)
        {
            var existing = ViewOf(profileId).Recipes.Select(r => (string)r.Id).ToHashSet();
            var changes = EditableChangesOf(profileId);
            foreach (var id in recipeIds.Where(existing.Contains).ToList())
            {
                if (changes.Additions.RemoveAll(a => a.Id == id) == 0 && !changes.Removals.Contains(id))
                    changes.Removals.Add(id);
                changes.Modifications.RemoveAll(m => m.RecipeId == id);
                logger.Success($"[HCM] Removed recipe {id}");
            }
            Commit(profileId);
        }
    }

    /// <summary>
    /// Clones a set of recipes to a different hideout station by creating new additions.
    /// Returns the number of recipes successfully cloned.
    /// </summary>
    public int CloneRecipes(string profileId, IEnumerable<string> recipeIds, string targetAreaType)
    {
        lock (_gate)
        {
            var ids = recipeIds.ToHashSet();
            var clones = GetAllRecipes(profileId).Where(vm => ids.Contains(vm.Id)).Select(vm => new RecipeAddition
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
            }).ToList();
            foreach (var clone in clones) PrepareAddition(clone);
            EditableChangesOf(profileId).Additions.AddRange(clones);
            Commit(profileId);
            return clones.Count;
        }
    }

    /// <summary>
    /// Returns ViewModels for all original SPT recipes the profile has deleted,
    /// so the UI can display and restore them.
    /// </summary>
    public List<RecipeViewModel> GetRemovedRecipes(string profileId)
    {
        lock (_gate)
        {
            var changes = ChangesOf(profileId);
            var removals = changes.Removals.ToHashSet();
            var view = ViewOf(profileId);
            return BaseRecipes().Where(r => removals.Contains((string)r.Id)).Select(r => ToViewModel(r, changes, view)).ToList();
        }
    }

    /// <summary>
    /// Restores recipes to their original SPT values, whether modified or deleted.
    /// Returns how many had something to restore.
    /// </summary>
    public int RestoreRecipes(string profileId, IEnumerable<string> recipeIds)
    {
        lock (_gate)
        {
            var changes = EditableChangesOf(profileId);
            var restored = recipeIds.ToList().Count(id =>
                changes.Removals.RemoveAll(r => r == id) + changes.Modifications.RemoveAll(m => m.RecipeId == id) > 0);
            if (restored > 0)
            {
                Commit(profileId);
                logger.Success($"[HCM] Restored {restored} recipe(s)");
            }
            return restored;
        }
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

    /// <summary>
    /// Fixes values saved by older versions that break crafts. Returns true if any was changed.
    /// </summary>
    private bool Normalize()
    {
        var continuousIds = BaseRecipes().Where(r => r.Continuous).Select(r => (string)r.Id).ToHashSet();
        var clampedCount = 0;
        var continuousFixed = 0;
        foreach (var changes in _config.Profiles.Values)
        {
            foreach (var mod in changes.Modifications.Where(m => m.ProductionTime < MinProductionTime))
            {
                mod.ProductionTime = MinProductionTime;
                clampedCount++;
            }
            foreach (var addition in changes.Additions.Where(a => a.ProductionTime < MinProductionTime))
            {
                addition.ProductionTime = MinProductionTime;
                clampedCount++;
            }
            // Continuous crafts only work on the vanilla recipes that are already continuous
            // (water collector, bitcoin farm); on any other recipe the product can never be taken.
            foreach (var mod in changes.Modifications.Where(m => m.Continuous == true && !continuousIds.Contains(m.RecipeId)))
            {
                mod.Continuous = null;
                continuousFixed++;
            }
            foreach (var addition in changes.Additions.Where(a => a.Continuous))
            {
                addition.Continuous = false;
                continuousFixed++;
            }
        }
        if (clampedCount > 0)
            logger.Warning($"[HCM] Raised {clampedCount} craft time(s) to the {MinProductionTime}s minimum (shorter crafts break taking the product)");
        if (continuousFixed > 0)
            logger.Warning($"[HCM] Turned off Continuous on {continuousFixed} recipe(s): it only works on the vanilla Water Collector and Bitcoin Farm recipes");

        // Hand-written additions may lack an ID
        var withoutId = _config.Profiles.Values.SelectMany(c => c.Additions).Where(a => string.IsNullOrEmpty(a.Id)).ToList();
        foreach (var addition in withoutId) addition.Id = (string)new MongoId();

        return clampedCount + continuousFixed + withoutId.Count > 0;
    }

    /// <summary>
    /// Persists config to disk. Always called under the lock, so saves keep their order, and
    /// through a temporary file, so a crash can't leave a half-written config.
    /// </summary>
    private void SaveConfig()
    {
        // Set when the pre-migration backup failed: overwriting the file would lose the original
        if (_saveProblem is not null && !_saveFailed) return;
        var configPath = Path.Combine(_modPath, "config.json");
        try
        {
            File.WriteAllText(configPath + ".tmp", jsonUtil.Serialize(_config, true));
            File.Move(configPath + ".tmp", configPath, true);
            _saveProblem = null;
            _saveFailed = false;
        }
        catch (Exception ex)
        {
            _saveFailed = true;
            _saveProblem = $"config.json could not be saved, so the latest changes will be lost when the server stops: {ex.Message}";
            logger.Error($"[HCM] {_saveProblem}");
        }
    }
    private bool _saveFailed;

    private static double ClampProductionTime(double seconds) => Math.Max(seconds, MinProductionTime);

    /// <summary>
    /// Builds the live recipe for a user addition.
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

    private RecipeViewModel ToViewModel(HideoutProduction recipe, RecipeChanges changes, ProfileView view)
    {
        var endProductId = (string)recipe.EndProduct;
        var recipeId = (string)recipe.Id;
        // Match on the unique recipe Id, not EndProduct/AreaType — otherwise a custom
        // recipe for an item/area that also has a default recipe would flag both as custom.
        var isCustom = changes.Additions.Any(a => a.Id == recipeId);
        return new RecipeViewModel
        {
            Id = recipeId,
            AreaType = recipe.AreaType,
            EndProductId = endProductId,
            EndProductName = ResolveItemName(endProductId),
            ProductionTime = recipe.ProductionTime,
            Count = recipe.Count,
            ProductionLimitCount = recipe.ProductionLimitCount,
            Locked = recipe.Locked,
            Continuous = recipe.Continuous,
            NeedFuelForAllProductionTime = recipe.NeedFuelForAllProductionTime,
            IsEncoded = recipe.IsEncoded,
            IsCodeProduction = recipe.IsCodeProduction,
            IsCustom = isCustom,
            IsModified = !isCustom && changes.Modifications.Any(m => m.RecipeId == recipeId),
            QuestUnlockProblem = view.QuestProblems.GetValueOrDefault(recipeId),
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
