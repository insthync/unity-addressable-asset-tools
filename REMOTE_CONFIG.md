# Remote config

`AddressableAssetDownloadManager` can read a small JSON file from your server before it starts
Addressables. Use it to change where released apps download content from, without a new app build.

| Field | Use it to | It cannot |
|---|---|---|
| `replaceRuntimeProperties` | Move the patch server, by changing `{...}` variables in the profile's load path | Change a load path that was built as a plain URL |
| `catalogUrls` | Load extra content from another catalog | Replace assets that are already in the main catalog |

To change existing assets, publish a content update of the main catalog
(**Update a Previous Build** in the Addressables Groups window). Neither field is needed for that.

## Setup

Set `Remote Config Url` on the download manager component. An empty URL turns the request off.

```json
{
  "replaceRuntimeProperties": {
    "MyGame.PatchConfig.RemoteUrl": "https://cdn2.example.com"
  },
  "catalogUrls": [
    "https://cdn.example.com/extra/Android/catalog_extra.bin"
  ]
}
```

Both fields are optional. Other fields are ignored, so the file can be shared with other systems.

The request includes these query parameters, so the server can answer differently per app:

| Parameter | Value |
|---|---|
| `platform` | `Application.platform`, such as `Android` or `IPhonePlayer`. This is not always the same as the `[BuildTarget]` name, which is `iOS` for iPhone |
| `version` | `Application.version` |
| `unity_version` | `Application.unityVersion` |
| `time` | A changing number that avoids cached responses |

## Startup order

1. Download the remote config.
2. Apply `replaceRuntimeProperties`.
3. Initialize Addressables, which also loads the newest main catalog.
4. Load each catalog in `catalogUrls`, in order.
5. Check all catalogs for updates.
6. Download every bundle that is not on the device yet, from all catalogs.
7. Load the startup settings and create the initial objects.

Something that initializes Addressables before step 2 makes the replaced values too late.

## replaceRuntimeProperties

Addressables profiles have two kinds of variables:

| Syntax | Replaced | Can the remote config change it? |
|---|---|---|
| `[BuildTarget]` | When the content is built | No |
| `{MyGame.PatchConfig.RemoteUrl}` | When the app runs | Yes |

### 1. Add a default value

The part inside `{...}` is the full name of a public static property or field, including its
namespace. `[Preserve]` keeps it from being stripped, because Addressables only reads it by name.

```csharp
using UnityEngine.Scripting;

namespace MyGame
{
    [Preserve]
    public static class PatchConfig
    {
        [Preserve]
        public static string RemoteUrl => "https://cdn.example.com";
    }
}
```

### 2. Use it in the profile

Set `Remote.LoadPath` in the Addressables profile:

```
{MyGame.PatchConfig.RemoteUrl}/[BuildTarget]/[BundleVersion]
```

`BundleVersion` is an example of a custom profile variable, such as
`[UnityEditor.PlayerSettings.bundleVersion]`. Groups and the remote catalog must use this load path.

### 3. Build and release the app

The variable name is stored in the built app and catalog. Apps built before this change keep their
plain URL, and the property cannot be renamed while released apps still use it.

### 4. Change the URL

1. Copy all remote files to the new server, with the same folders after the base URL.
2. Add the property to `replaceRuntimeProperties`, without a trailing slash in the URL.

The new URL is used the next time a player starts the app. Bundles already on the device are not
downloaded again. Without the property in the config, the app uses the default value from the code.

### Common mistakes

- Using a profile entry name such as `Remote.LoadPath` as the key. It has no effect. The key is the
  name inside `{...}`.
- Different upper and lower case letters. Names must match exactly.
- Using a variable that has no default in the code. When the config has no value either, the
  variable name itself ends up in the URL.

## catalogUrls

Each entry is the full URL of a catalog built with the same platform as the app. Binary catalogs end
in `.bin`. Projects with **Enable Json Catalog** use `.json` instead. `{...}` variables are not
replaced in these URLs.

Put the `.hash` file next to the catalog. The app uses it to keep a cached copy and to find updates.
Without it, the catalog still loads but is downloaded on every start.

Assets are then loaded by address as usual:

```csharp
var handle = Addressables.InstantiateAsync("Assets/Extra/Item.prefab");
```

### Rules for extra catalogs

- **Use new addresses and assets only.** When a key is in several catalogs, loading a single asset
  uses the main catalog. The bundles of the ignored copy are still downloaded.
- **Do not add code.** Scripts used by the content must already be in the released app.
- **Give shared bundles their own names.** Two loaded bundles cannot have the same internal name.
  Catalogs built from the same project fail with
  `can't be loaded because another AssetBundle with the same files is already loaded`.

### Building an extra catalog from the same project

Use separate Addressables settings or a separate branch, so the released app's settings and
`addressables_content_state.bin` are not overwritten. For the extra build:

1. Put the new assets in their own group, and turn off **Include in Build** for all other groups.
2. Set **MonoScript Bundle Naming Prefix** and **Built In Bundle Naming Prefix** to **Custom**, with a
   name that no other catalog uses.
3. Set a different **Player Version Override**, which becomes part of the catalog file name.
4. Set the remote load path to the folder where the extra content will be hosted.
5. Build the content, then upload the bundles, the catalog and its `.hash` file.

Assets from the excluded groups that the new assets depend on are copied into the extra bundles.

## When something fails

| Problem | Result |
|---|---|
| The config request fails, times out (15 seconds by default), or returns invalid JSON | The last valid config saved on the device is used |
| There is no saved config either | The app continues with the default values |
| The patch server set by `replaceRuntimeProperties` cannot be reached | Startup stops at `UpdateCatalogs` until a retry succeeds |
| A catalog in `catalogUrls` cannot be loaded | Startup stops at `UpdateCatalogs` until a retry succeeds |
| A bundle from any catalog cannot be downloaded | Startup stops at `DownloadBundles` until a retry succeeds |

A failed step is repeated automatically (`Automatic Retry Count`), then waits for `Retry()`. Managers
without a retry button, and apps in batch mode, repeat the step every 10 seconds. The config is read
once per start, so a corrected config is used after the app restarts.

**A wrong URL in either field stops players from entering the game.** Test the config with a separate
URL before changing the live one.

## Testing

1. Set the **Play Mode Script** to **Use Existing Build**. **Use Asset Database** loads assets directly
   from the project and never contacts the patch server.
2. Build the content with the remote profile and serve the remote build folder from a local web server.
   For plain `http`, allow it in **Player Settings > Allow downloads over HTTP**.
3. Point `Remote Config Url` to a test config and check which URLs the web server receives.
4. Repeat on a device before release, because code stripping only happens in a player build.
