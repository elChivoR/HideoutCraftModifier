using HarmonyLib;
using HideoutCraftModifier.Services;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Spt.Servers;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers.Http;
using SPTarkov.Server.Core.Services.Profile;
using SPTarkov.Server.Core.Utils;

namespace HideoutCraftModifier.Patches;

/// <summary>
/// Gives each profile its own recipes. SPT keeps one recipe table for everyone, so these patches
/// note which profile the server is working for and answer reads of the recipe list and of quest
/// rewards (craft unlocks) with that profile's <see cref="ProfileView"/>.
/// The table and the quests themselves are never changed.
/// </summary>
public static class ProfileScopePatches
{
    private static HideoutTable? Hideout;
    private static TemplateTable? Templates;
    private static HttpResponseUtil? Http;
    private static Action<MongoId>? OnGameStart;

    /// <summary>Throws if any target is missing; on failure every patch is taken out again.</summary>
    public static void Apply(HideoutTable hideout, TemplateTable templates, HttpResponseUtil http, Action<MongoId> onGameStart)
    {
        Hideout = hideout;
        Templates = templates;
        Http = http;
        OnGameStart = onGameStart;

        var harmony = new Harmony("com.elchivor.hideoutcraftmodifier.profiles");
        try
        {
            // Where SPT starts working for a profile: requests, the background hideout update,
            // and the startup check that deletes crafts whose recipe it can't find.
            Patch(typeof(SptHttpListener), nameof(SptHttpListener.HandleAsync), nameof(EnterRequest));
            Patch(typeof(GameController), nameof(GameController.GameStart), nameof(RegisterProfile));
            Patch(typeof(HideoutHelper), nameof(HideoutHelper.UpdatePlayerHideout), nameof(EnterProfile), nameof(LeaveProfile));
            Patch(typeof(DisabledModdedContentService), nameof(DisabledModdedContentService.ProcessProfile), nameof(EnterProfile), nameof(LeaveProfile));

            harmony.Patch(AccessTools.PropertyGetter(typeof(HideoutProductionData), nameof(HideoutProductionData.Recipes)),
                prefix: new HarmonyMethod(typeof(ProfileScopePatches), nameof(GetRecipes)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Quest), nameof(Quest.Rewards)),
                prefix: new HarmonyMethod(typeof(ProfileScopePatches), nameof(GetRewards)));
            Patch(typeof(DataCallbacks), nameof(DataCallbacks.GetHideoutProduction), nameof(SendRecipes));
        }
        catch
        {
            harmony.UnpatchSelf();
            throw;
        }

        void Patch(Type type, string method, string prefix, string? finalizer = null) =>
            harmony.Patch(
                AccessTools.Method(type, method) ?? throw new MissingMethodException(type.Name, method),
                prefix: new HarmonyMethod(typeof(ProfileScopePatches), prefix),
                finalizer: finalizer is null ? null : new HarmonyMethod(typeof(ProfileScopePatches), finalizer));
    }

    // The scope ends with the request: async state set here does not leave the request's own flow.
    public static void EnterRequest(MongoId sessionId) => ProfileScope.Enter(sessionId);

    /// <summary>Before SPT checks the profile's hideout. Enters again because it may just have got its recipes.</summary>
    public static void RegisterProfile(MongoId sessionId)
    {
        OnGameStart?.Invoke(sessionId);
        ProfileScope.Enter(sessionId);
    }

    public static void EnterProfile(MongoId sessionId, out ProfileView? __state) => __state = ProfileScope.Enter(sessionId);

    public static void LeaveProfile(ProfileView? __state) => ProfileScope.Set(__state);

    public static bool GetRecipes(HideoutProductionData __instance, ref List<HideoutProduction> __result)
    {
        if (ProfileScope.Current is not { } view || !ReferenceEquals(__instance, Hideout?.Production)) return true;
        __result = view.Recipes;
        return false;
    }

    /// <summary>
    /// Only for the quest in SPT's database: SPT also makes copies of it with rewards it
    /// has already filtered, and those must keep their own.
    /// </summary>
    public static bool GetRewards(Quest __instance, ref Dictionary<string, List<Reward>>? __result)
    {
        if (ProfileScope.Current is not { } view
            || !view.QuestRewards.TryGetValue(__instance.Id, out var rewards)
            || !Templates!.Quests.TryGetValue(__instance.Id, out var quest)
            || !ReferenceEquals(quest, __instance)) return true;
        __result = rewards;
        return false;
    }

    /// <summary>
    /// The recipe list the game downloads. Sent from a copy that holds the profile's list, because
    /// JSON code that ran before the getter was patched keeps reading the shared one.
    /// </summary>
    public static bool SendRecipes(ref ValueTask<StreamedJsonBody> __result)
    {
        if (ProfileScope.Current is not { } view) return true;
        __result = new ValueTask<StreamedJsonBody>(Http!.GetStreamedBody(Hideout!.Production with { Recipes = view.Recipes }));
        return false;
    }
}
