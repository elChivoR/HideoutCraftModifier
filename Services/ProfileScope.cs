using System.Collections.Concurrent;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Hideout;

namespace HideoutCraftModifier.Services;

/// <summary>
/// What one profile sees instead of SPT's own data. Never changed once published: an edit
/// builds a new view and swaps it in, so requests in flight keep a consistent one.
/// </summary>
public sealed record ProfileView(
    List<HideoutProduction> Recipes,
    IReadOnlyDictionary<MongoId, Dictionary<string, List<Reward>>> QuestRewards,
    IReadOnlyDictionary<string, string> QuestProblems);

/// <summary>
/// Knows which profile the server is working for right now, and that profile's view.
/// Set by ProfileScopePatches when SPT starts handling a profile; flows through async calls.
/// Static because Harmony patch methods are static.
/// </summary>
public static class ProfileScope
{
    private static readonly AsyncLocal<ProfileView?> CurrentView = new();

    /// <summary>Views by profile. A profile without changes has none and sees SPT's own data.</summary>
    public static readonly ConcurrentDictionary<MongoId, ProfileView> Views = new();

    public static ProfileView? Current => CurrentView.Value;

    /// <summary>Switches to a profile and returns the previous view, to hand back to <see cref="Set"/>.</summary>
    public static ProfileView? Enter(MongoId profileId)
    {
        var previous = CurrentView.Value;
        CurrentView.Value = Views.GetValueOrDefault(profileId);
        return previous;
    }

    public static void Set(ProfileView? view) => CurrentView.Value = view;

    /// <summary>Runs something with a given view, or with SPT's own data when null.</summary>
    public static T With<T>(ProfileView? view, Func<T> action)
    {
        var previous = CurrentView.Value;
        CurrentView.Value = view;
        try { return action(); }
        finally { CurrentView.Value = previous; }
    }
}
