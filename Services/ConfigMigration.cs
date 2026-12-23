using HideoutCraftModifier.Models;
using SPTarkov.Server.Core.Models.Common;

namespace HideoutCraftModifier.Services;

/// <summary>
/// One-time migrations of config.json, tracked by <see cref="ModConfig.ConfigVersion"/>.
/// </summary>
public static class ConfigMigration
{
    public const int CurrentVersion = 2;

    /// <summary>Entry that receives old shared changes when there is no profile to give them to.</summary>
    public const string LegacyKey = "legacy";

    /// <summary>
    /// Recipes that kept their ID in SPT 5.0 but craft a different product, so edits and
    /// removals saved on 4.1 would hit the wrong item.
    /// </summary>
    private static readonly HashSet<string> ReusedIds =
    [
        "5dceb6964a98801ba2075d27", // M61 -> M80A1
        "5e0755b97f8ea74cc332bf78", // UZI PRO -> AK-308
        "5e0758f99694354c4d2bfd47", // SR-3M -> AS VAL MOD.4
        "5e0759e73c392e0367260488", // Velociraptor -> TKPD
        "5eda07acb6c564225571536c", // Splav Tarzan -> BlackHawk Commando
        "61b9da10695bdc188002db3a", // SJ1 -> Trimadol
        "61b9da6a66f37641c8240014", // Meldonin -> eTG-change
        "61b9da93e7304721fe66ab53", // Trimadol -> SJ6
        "6589756f5c4f0642a502d54d", // G28 -> NL545
        "658975e25c4f0642a502d54e", // Desert Eagle -> Marlin MXLR
        "658976555aa97f488d096ca7", // Plate Carrier V2 -> Defense mod.2
    ];

    /// <summary>
    /// Migrates the config in place and returns how many entries were dropped.
    /// Version 1 drops changes on reused recipe IDs; version 2 gives every existing profile its
    /// own copy of the changes, which until then were shared by all of them.
    /// </summary>
    public static int Migrate(ModConfig config, IReadOnlyCollection<string> profileIds, Func<RecipeChanges, RecipeChanges> clone)
    {
        if (config.ConfigVersion >= CurrentVersion) return 0;

        var shared = new RecipeChanges
        {
            Modifications = config.LegacyModifications ?? [],
            Additions = config.LegacyAdditions ?? [],
            Removals = config.LegacyRemovals ?? []
        };

        var dropped = 0;
        if (config.ConfigVersion < 1)
            dropped = shared.Modifications.RemoveAll(m => ReusedIds.Contains(m.RecipeId))
                    + shared.Removals.RemoveAll(ReusedIds.Contains);

        // Before cloning, so a recipe has the same ID in every profile
        foreach (var addition in shared.Additions.Where(a => string.IsNullOrEmpty(a.Id)))
            addition.Id = (string)new MongoId();

        if (shared.Count > 0)
        {
            foreach (var id in profileIds.DefaultIfEmpty(LegacyKey))
            {
                var copy = clone(shared);
                config.Profiles[id] = new ProfileChanges
                {
                    Modifications = copy.Modifications,
                    Additions = copy.Additions,
                    Removals = copy.Removals
                };
            }
        }

        config.LegacyModifications = null;
        config.LegacyAdditions = null;
        config.LegacyRemovals = null;
        config.ConfigVersion = CurrentVersion;
        return dropped;
    }
}
