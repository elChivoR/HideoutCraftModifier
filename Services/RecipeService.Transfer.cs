using HideoutCraftModifier.Models;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Profile;

namespace HideoutCraftModifier.Services;

/// <summary>Profiles, and copying, moving and migrating changes between them.</summary>
public partial class RecipeService
{
    // Minutes without requests after which a player counts as offline
    private const int OnlineMinutes = 5;

    /// <summary>Every profile, then the saved changes of profiles that no longer exist.</summary>
    public List<ProfileOption> GetProfiles()
    {
        lock (_gate)
        {
            var profiles = saveServer.GetProfiles().Keys.Select(id => (string)id).ToHashSet();
            return profiles
                .Concat(_config.Profiles.Where(p => !profiles.Contains(p.Key) && p.Value.Count > 0).Select(p => p.Key))
                .Select(id =>
                {
                    var changes = _config.Profiles.GetValueOrDefault(id);
                    var name = ProfileName(id) ?? changes?.Name ?? (id == ConfigMigration.LegacyKey ? "Changes waiting for a profile" : id);
                    var level = FindProfile(id)?.CharacterData?.PmcData?.Info?.Level;
                    return new ProfileOption(id, name, level, profiles.Contains(id), changes?.Count ?? 0,
                        changes?.Previous is null ? null : changes.PreviousReplacedBy ?? "");
                })
                .OrderByDescending(p => p.Exists)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public bool ProfileExists(string profileId) => FindProfile(profileId) is not null;

    public bool IsOnline(string profileId) =>
        ProfileExists(profileId) && profileActivityService.ActiveWithinLastMinutes(new MongoId(profileId), OnlineMinutes);

    // The "legacy" entry is not an ID, and MongoId rejects anything else
    private SptProfile? FindProfile(string profileId) =>
        MongoId.IsValidMongoId(profileId) ? saveServer.GetProfiles().GetValueOrDefault(new MongoId(profileId)) : null;

    private string? ProfileName(string profileId)
    {
        var profile = FindProfile(profileId);
        var nickname = profile?.CharacterData?.PmcData?.Info?.Nickname;
        return string.IsNullOrWhiteSpace(nickname) ? profile?.ProfileInfo?.Username : nickname;
    }

    private void UpdateName(string profileId)
    {
        if (_config.Profiles.TryGetValue(profileId, out var changes)) changes.Name = ProfileName(profileId) ?? changes.Name;
    }

    /// <summary>Which of these recipes the profile has changed: only those can be copied.</summary>
    public int CountChanged(string profileId, IEnumerable<string> recipeIds)
    {
        lock (_gate) return Entries(ChangesOf(profileId)).Keys.Intersect(recipeIds).Count();
    }

    /// <summary>What copying the changes on some recipes would do to a profile.</summary>
    public TransferPreview PreviewCopy(string sourceId, IEnumerable<string> recipeIds, string targetId, bool overwrite)
    {
        lock (_gate) return PlanCopy(sourceId, recipeIds, targetId, overwrite).Preview;
    }

    /// <summary>What replacing all of a profile's changes with another's would do.</summary>
    public TransferPreview PreviewMigration(string sourceId, string targetId)
    {
        lock (_gate) return PlanMigration(sourceId, targetId).Preview;
    }

    /// <summary>
    /// Copies the changes on some recipes to other profiles. With move, a change is taken out of
    /// the source only once every target has it. Returns how many changes were written.
    /// </summary>
    public int CopyChanges(string sourceId, IReadOnlyCollection<string> recipeIds, IReadOnlyCollection<string> targetIds, bool overwrite, bool move)
    {
        lock (_gate)
        {
            // Planned before writing anything, so an invalid target leaves every profile as it was
            var plans = targetIds.Distinct().Select(id => (Id: id, Plan: PlanCopy(sourceId, recipeIds, id, overwrite))).ToList();
            var written = 0;
            foreach (var (id, plan) in plans.Where(p => p.Plan.Preview.Applied.Count > 0))
            {
                Replace(id, plan.Result, $"copy from {DisplayName(sourceId)}");
                written += plan.Preview.Applied.Count;
            }

            if (move && plans.Count > 0)
            {
                var source = Entries(ChangesOf(sourceId));
                var targets = plans.Select(p => Entries(ChangesOf(p.Id))).ToList();
                var moved = recipeIds.Where(id => source.TryGetValue(id, out var change)
                    && targets.All(t => t.TryGetValue(id, out var there) && Same(change, there))).ToHashSet();
                if (moved.Count > 0)
                {
                    var rest = Clone(ChangesOf(sourceId));
                    foreach (var id in moved) Remove(rest, id);
                    Replace(sourceId, rest, "move to another profile");
                }
            }
            return written;
        }
    }

    /// <summary>Replaces all of a profile's changes with a copy of another's. The source is left alone.</summary>
    public TransferPreview MigrateChanges(string sourceId, string targetId)
    {
        lock (_gate)
        {
            var (result, preview) = PlanMigration(sourceId, targetId);
            Replace(targetId, result, $"migration from {DisplayName(sourceId)}");
            return preview;
        }
    }

    /// <summary>Brings back the changes a profile had before the last copy, move or migration.</summary>
    public bool UndoTransfer(string profileId)
    {
        lock (_gate)
        {
            if (_config.Profiles.GetValueOrDefault(profileId) is not { Previous: { } previous } changes) return false;
            Write(changes, previous);
            changes.Previous = null;
            changes.PreviousReplacedBy = null;
            Commit(profileId);
            return true;
        }
    }

    /// <summary>
    /// Deletes the saved changes of a profile that no longer exists, for good. Refuses for existing
    /// profiles and for old changes still waiting for one. Returns false if nothing was deleted.
    /// </summary>
    public bool DeleteSavedChanges(string profileId)
    {
        lock (_gate)
        {
            if (profileId == ConfigMigration.LegacyKey || ProfileExists(profileId)) return false;
            var name = DisplayName(profileId);
            if (!_config.Profiles.Remove(profileId)) return false;
            SaveConfig();
            logger.Success($"[HCM] Deleted the saved changes of deleted profile {name}");
            return true;
        }
    }

    /// <summary>Crafts in progress that undoing would lose.</summary>
    public List<string> PreviewUndo(string profileId)
    {
        lock (_gate)
            return ChangesOf(profileId) is ProfileChanges { Previous: { } previous } ? DescribeLostCrafts(profileId, previous) : [];
    }

    private (RecipeChanges Result, TransferPreview Preview) PlanCopy(string sourceId, IEnumerable<string> recipeIds, string targetId, bool overwrite)
    {
        CheckTransfer(sourceId, targetId);
        var source = Entries(ChangesOf(sourceId));
        var target = Entries(ChangesOf(targetId));
        var result = Clone(ChangesOf(targetId));
        var preview = new TransferPreview { TargetOnline = IsOnline(targetId) };

        foreach (var id in recipeIds.Distinct())
        {
            if (!source.TryGetValue(id, out var change)) continue;
            if (WhyUnusable(change) is { } reason)
            {
                preview.Unusable.Add($"{Describe(change)}: {reason}");
                continue;
            }
            if (target.TryGetValue(id, out var existing))
            {
                if (Same(change, existing)) continue;
                preview.Replaced.Add(Describe(existing));
                if (!overwrite) continue;
            }
            Remove(result, id);
            Add(result, change);
            preview.Applied.Add(Describe(change));
        }
        preview.LostCrafts.AddRange(DescribeLostCrafts(targetId, result));
        return (result, preview);
    }

    private (RecipeChanges Result, TransferPreview Preview) PlanMigration(string sourceId, string targetId)
    {
        CheckTransfer(sourceId, targetId);
        var result = new RecipeChanges();
        var preview = new TransferPreview { TargetOnline = IsOnline(targetId) };
        var source = Entries(ChangesOf(sourceId));

        foreach (var change in source.Values)
        {
            if (WhyUnusable(change) is { } reason)
            {
                preview.Unusable.Add($"{Describe(change)}: {reason}");
                continue;
            }
            Add(result, change);
            preview.Applied.Add(Describe(change));
        }
        var after = Entries(result);
        preview.Replaced.AddRange(Entries(ChangesOf(targetId))
            .Where(t => !after.TryGetValue(t.Key, out var change) || !Same(change, t.Value))
            .Select(t => Describe(t.Value)));
        preview.LostCrafts.AddRange(DescribeLostCrafts(targetId, result));
        return (result, preview);
    }

    private void CheckTransfer(string sourceId, string targetId)
    {
        if (sourceId == targetId) throw new InvalidOperationException("Source and target are the same profile.");
        if (!ProfileExists(targetId)) throw new InvalidOperationException("The target profile no longer exists.");
    }

    /// <summary>Writes new changes to a profile, keeping the old ones for undo.</summary>
    private void Replace(string profileId, RecipeChanges result, string reason)
    {
        var changes = EditableChangesOf(profileId);
        changes.Previous = Clone(changes);
        changes.PreviousReplacedBy = $"{reason}, {DateTime.Now:yyyy-MM-dd HH:mm}";
        Write(changes, result);
        Commit(profileId);
        logger.Success($"[HCM] Changes of profile {DisplayName(profileId)} replaced by a {reason}");
    }

    private static void Write(ProfileChanges changes, RecipeChanges from)
    {
        changes.Modifications = from.Modifications;
        changes.Additions = from.Additions;
        changes.Removals = from.Removals;
    }

    private string DisplayName(string profileId) =>
        ProfileName(profileId) ?? _config.Profiles.GetValueOrDefault(profileId)?.Name ?? profileId;

    // Copies only the changes themselves, never a profile's name or undo data
    private RecipeChanges Clone(RecipeChanges changes) =>
        jsonUtil.Deserialize<RecipeChanges>(jsonUtil.Serialize(new RecipeChanges
        {
            Modifications = changes.Modifications,
            Additions = changes.Additions,
            Removals = changes.Removals
        }))!;

    /// <summary>Changes by recipe ID: a RecipeAddition, a RecipeModification, or the ID itself when removed.</summary>
    private static Dictionary<string, object> Entries(RecipeChanges changes)
    {
        var entries = new Dictionary<string, object>();
        foreach (var id in changes.Removals) entries[id] = id;
        foreach (var mod in changes.Modifications) entries[mod.RecipeId] = mod;
        foreach (var addition in changes.Additions) entries[addition.Id!] = addition;
        return entries;
    }

    private void Add(RecipeChanges changes, object change)
    {
        // Through Clone, so two profiles never share (and edit) the same objects
        var copy = Clone(change switch
        {
            RecipeAddition a => new RecipeChanges { Additions = [a] },
            RecipeModification m => new RecipeChanges { Modifications = [m] },
            _ => new RecipeChanges { Removals = [(string)change] }
        });
        changes.Additions.AddRange(copy.Additions);
        changes.Modifications.AddRange(copy.Modifications);
        changes.Removals.AddRange(copy.Removals);
    }

    private static void Remove(RecipeChanges changes, string id)
    {
        changes.Additions.RemoveAll(a => a.Id == id);
        changes.Modifications.RemoveAll(m => m.RecipeId == id);
        changes.Removals.RemoveAll(r => r == id);
    }

    private static bool Same(object a, object b) =>
        a.GetType() == b.GetType() && System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b);

    /// <summary>Why a change can't work on this server (e.g. it uses items of a mod that is gone), or null.</summary>
    private string? WhyUnusable(object change)
    {
        if (change is RecipeAddition addition)
        {
            if (!AllStations.Contains(addition.AreaType)) return "unknown station";
            if (!ItemExists(addition.EndProduct)) return "its product no longer exists";
        }
        else
        {
            var id = change is RecipeModification m ? m.RecipeId : (string)change;
            if (BaseRecipes().All(r => (string)r.Id != id)) return "the recipe no longer exists";
        }

        var requirements = (change as RecipeAddition)?.Requirements ?? (change as RecipeModification)?.Requirements ?? [];
        if (requirements.Any(r => r.TemplateId is not null && !ItemExists(r.TemplateId))) return "a required item no longer exists";
        if (requirements.Any(r => r.Type == "QuestComplete" && !questUnlockService.QuestExists(r.QuestId))) return "its quest no longer exists";
        return null;
    }

    private bool ItemExists(string templateId) =>
        MongoId.IsValidMongoId(templateId) && itemHelper.GetItem(new MongoId(templateId)).Key;

    private string Describe(object change)
    {
        if (change is RecipeAddition addition)
            return $"New: {ResolveItemName(addition.EndProduct)} ({PrettyStation(addition.AreaType)})";
        var id = change is RecipeModification m ? m.RecipeId : (string)change;
        var recipe = BaseRecipes().FirstOrDefault(r => (string)r.Id == id);
        var name = recipe is null ? id : $"{ResolveItemName(recipe.EndProduct)} ({PrettyStation(recipe.AreaType.ToString())})";
        return $"{(change is RecipeModification ? "Edited" : "Removed")}: {name}";
    }

    private List<string> DescribeLostCrafts(string profileId, RecipeChanges after)
    {
        var current = PublishedRecipes(profileId);
        return LostCrafts(profileId, RecipeIds(current), RecipeIds(BuildRecipes(after)))
            .Select(id => ResolveItemName(current.First(r => r.Id == id).EndProduct))
            .ToList();
    }
}
