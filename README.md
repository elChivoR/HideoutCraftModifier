# HideoutCraftModifier (HCM)

SPT 5.0.0 server mod that lets you manage hideout crafting recipes through a web UI integrated into SPT's built-in Blazor server.

**[SP-Mod page](https://sp-mod.com/mod/2915/hideout-craft-modifier-hcm)**

## Features

- **Recipes per profile** — each profile has its own changes; copy, move or migrate them to other profiles, with undo
- **View all recipes** — filterable by station and searchable by item name, station, or ID
- **Edit existing recipes** — production time, output count, limit, requirements, and flags (locked, continuous, etc.)
- **Add new recipes** — pick a station and output item, then configure requirements inline
- **Remove recipes** — with confirmation dialog
- **Live changes** — no server restart needed; a player who is already in the game has to restart it to see them
- **Persistent config** — all changes are saved to `config.json` and reapplied on server start
- **Item search** — autocomplete search by item name when editing requirements
- **Item icons** — cached in-memory from [tarkov.dev](https://tarkov.dev) CDN (one request per item, served locally after)
- **English item names** — resolved from SPT's locale database

## Requirements

- SPT 5.0.0 (on SPT 4.1, stay on [v1.10.0](https://github.com/elChivoR/HideoutCraftModifier/releases/tag/v1.10.0))
- .NET 10.0 SDK

## Building

```bash
dotnet build HideoutCraftModifier.csproj
```

A ready-to-distribute zip is generated automatically at `bin/{Configuration}/HideoutCraftModifier.zip` with the correct folder structure for SPT.

## Installation

Extract the release zip into your SPT root directory:

```
SPT_Runtime/
  user/
    mods/
      HideoutCraftModifier/
        HideoutCraftModifier.dll
        wwwroot/
          css/
            hcm.css
```

`config.json` is generated automatically on first run — it stores your recipe changes and is preserved across updates.

### Upgrading from SPT 4.1

You don't need to reset your config. Before starting SPT 5.0 **for the first time with your old profile**:

1. Install HCM 2.0.0 in your SPT 5.0 folder
2. Copy `config.json` from `SPT_Runtime/user/mods/HideoutCraftModifier/` in your 4.1 install to the same folder in the 5.0 one

The order matters: if one of your custom recipes is mid-craft in that profile, SPT needs to find it on startup.

On the first start, HCM migrates the config once:

- **Copied to every profile:** changes used to be shared by all profiles. Now each existing profile gets its own copy. If there are none yet, the first profile that starts the game gets them
- **Dropped:** saved edits and removals on 11 recipes that kept their ID but craft a different product in 5.0 (e.g. the UZI PRO recipe now crafts an AK-308). Your original file is first copied to `config.pre-5.0.json`
- **Kept:** custom recipes and all other edits, with their 4.1 values even where 5.0 rebalanced the recipe. Use *Restore original* on a recipe to load its 5.0 values

## Usage

1. Start the SPT server
2. Open the SPT web dashboard in your browser
3. Click on "HideoutCraftModifier" in the mods list, or navigate to `/hcm`
4. Pick the profile to edit at the top of the page (you need to be an SPT administrator)
5. Use the left panel to browse/search recipes, click one to edit it in the right panel
6. Click "Save Changes" to apply and persist modifications

## Project Structure

```
HideoutCraftModifier/
├── HideoutCraftModifier.cs    # Entry point (IOnLoad) — initializes the service after SPT loads
├── ModMetadata.cs             # Mod identity + Blazor web registration (IModBlazorMetadata)
├── config.json                # Persisted user changes, by profile
├── Models/
│   ├── ModConfig.cs           # Config serialization models for persistence
│   └── RecipeViewModel.cs     # View models for the Blazor UI
├── Services/
│   ├── RecipeService.cs       # Core service — recipe changes of each profile + config persistence
│   ├── RecipeService.Transfer.cs  # Copy, move, migrate and undo between profiles
│   ├── ProfileScope.cs        # Which profile SPT is working for, and what it sees
│   ├── ConfigMigration.cs     # One-time migrations of config.json
│   └── IconCacheService.cs    # In-memory icon cache (downloads from tarkov.dev CDN once per item)
├── Patches/
│   ├── ProfileScopePatches.cs # Gives each profile its own recipes
│   └── AmmoBoxCraftRewardPatch.cs  # Crafted ammo boxes come out full
├── Web/
│   ├── _imports.razor         # Blazor using directives
│   ├── Layouts/
│   │   └── HcmLayout.razor    # Page layout with header
│   ├── Controllers/
│   │   └── IconController.cs  # API endpoint serving cached item icons (/hcm/api/icon/{id})
│   └── Pages/
│       ├── Home.razor         # Main split-panel UI (recipe list + inline editor)
│       ├── CopyToProfilesDialog.razor  # Copy or move changes to other profiles
│       ├── MigrateProfileDialog.razor  # Replace all of a profile's changes
│       ├── AddRecipeDialog.razor   # Minimal dialog for new recipe (station + output item)
│       └── ConfirmDialog.razor     # Generic confirmation dialog
└── wwwroot/
    └── css/
        └── hcm.css            # Custom styles for the split-panel layout
```

## How It Works

### Live In-Memory Modification

SPT loads all hideout recipes into `HideoutTable.Production.Recipes` at startup. HCM leaves that list as it is and builds a separate one for each profile that has changes. Harmony patches note which profile SPT is working for (a request, the background hideout update, or the startup profile check) and hand it that profile's list. Quest craft unlocks work the same way. HCM checks this on every start; if it doesn't work, it logs an error, shows it on the page, and every profile gets the original recipes.

### Config Persistence

User changes are stored in `config.json` under **`profiles`**, by profile ID, in three categories:

- **`modifications`** — edits to existing recipes (partial updates, only changed fields are stored)
- **`additions`** — completely new recipes created by the user
- **`removals`** — IDs of original SPT recipes that were deleted

Each profile can also hold **`previous`**, the changes it had before the last copy, move or migration, used by *Undo*.

**`configVersion`** records which migrations have already run, so each one is applied only once. Leave it as is: a missing value means the config predates SPT 5.0.

Each profile's list is built in this order: removals → modifications → additions.

A new profile is added when it first starts the game, or on the next server start, with the original recipes. Changes of a deleted profile are kept so they can be copied, until you pick it and click *Delete saved changes*; if it had none, its entry is removed on the next start.

### Requirement Types

Each recipe requirement has a `type` that determines its behavior:

| Type | Fields Used | Description |
|------|-------------|-------------|
| `Item` | `templateId`, `count` | Consumes X items from stash |
| `Tool` | `templateId`, `isFunctional` | Requires tool in stash (not consumed) |
| `Area` | `areaType`, `requiredLevel` | Requires hideout area at minimum level |
| `QuestComplete` | `questId` | Requires quest completion |
| `Resource` | `templateId`, `resource` | Consumes resource amount (e.g., water, fuel) |

### Item Icons

Icons are fetched from the tarkov.dev CDN on first request and cached in-memory by `IconCacheService`. Subsequent requests are served locally via `/hcm/api/icon/{templateId}` without hitting the CDN again.

### NuGet Packages

| Package | Purpose |
|---------|---------|
| `SPTarkov.Common` | Shared types (logging, etc.) |
| `SPTarkov.DI` | Dependency injection (`[Injectable]` attribute) |
| `SPTarkov.Server.Core` | Game models, services, and tables |
| `SPTarkov.Server.Web` | Blazor integration (`IModBlazorMetadata`) |
| `MudBlazor` | UI component library (dark theme) |

## Network Activity

This mod makes two types of outbound requests:

| Destination | When | Data sent | Purpose |
|-------------|------|-----------|---------|
| `assets.tarkov.dev` | On first display of an item icon | Item template ID (in URL) | Fetch item icon images |
| `api.github.com` | Once at startup, then at most every 6 hours | None (unauthenticated GET) | Check for a newer release |

Icons are cached in-memory for the server's lifetime — each item is fetched at most once per session. The update check is fully fail-safe and only logs at Debug level; no data is collected or transmitted beyond the request itself.

## License

MIT
