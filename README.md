# Plekt for Jellyfin

A Jellyfin server plugin that sends playback and explicit watched or unwatched events to Plekt.

## Build

The development build targets Jellyfin 12.2 and .NET 10.

```powershell
dotnet build Jellyfin.Plugin.Plekt.csproj --configuration Release
```

To create a distributable plugin archive with [JPRM](https://github.com/oddstr13/jellyfin-plugin-repository-manager), create the output folder first, then run:

```powershell
New-Item -ItemType Directory -Force artifacts | Out-Null
python -m jprm plugin build . --output artifacts --version 0.1.0.4 --dotnet-framework net10.0
python scripts/fix_jellyfin_image_meta.py artifacts/plekt_0.1.0.4.zip
```

The archive includes the full Plekt wordmark on a transparent background. Run the helper after JPRM so the installed archive's `meta.json` uses Jellyfin's `imagePath` field.

Release archives are published on [GitHub Releases](https://github.com/Lasikiewicz/jellyfin-plugin-plekt/releases). To add the Plekt catalog to Jellyfin, use the repository URL `https://raw.githubusercontent.com/Lasikiewicz/jellyfin-plugin-plekt/main/manifest.json`.

## Configure

After installing the plugin and restarting Jellyfin, open **Dashboard > Plugins > Plekt**. Enter:

- **Plekt webhook address**: paste the complete address from **Plekt > Settings > Media Servers > Webhooks**. Jellyfin must be able to reach the host in that address. For example, `localhost` refers to Jellyfin's own network namespace, which may differ from Plekt when they run in separate containers.

To send other people's activity to their own Plekt accounts, first connect each person's Plekt account to their Jellyfin user. Then, under **Additional users** on the plugin settings page, select **Add user**, choose the Jellyfin user from the list, and paste the complete webhook address from that person's Plekt account. Add one row per person. Each additional address receives only its own user's events; the main address keeps its existing behavior. Keep these addresses private: they contain webhook tokens.

The plugin posts directly to the supplied address, including its existing token query. It does not require the Jellyfin Webhook plugin or a new Plekt server endpoint. Existing split URL/secret settings continue to work until a complete webhook address is entered.

Starting with **v0.1.1**, playback and `UserDataSaved` payloads also include an optional versioned `LibraryContext` object (`Version: 1`, `ServerId`, `ItemId`, `LibraryId`, `LibraryIds`, `LibraryName`, `CollectionType`, `ResolutionStatus`) and `ServerId`, resolved from Jellyfin's `ILibraryManager.GetCollectionFolders` API with short-lived caching and cache invalidation on library changes. Library selection stays centralized in Plekt (**Settings > Media Servers**); the plugin does not keep a separate library filter. Older Plekt servers safely ignore the extra fields, and newer Plekt servers fall back to Jellyfin's `/Items/{id}/Ancestors` API for older plugin builds or the third-party Jellyfin Webhook plugin.

Starting with **v0.1.2**, every payload also includes `PluginVersion`, the plugin's own version (for example `0.1.2.0`), so Plekt can tell you when a newer plugin release is available. Older Plekt servers ignore it.

Delivery is best-effort with a short timeout. The plugin does not persist or retry failed events. Plekt's scheduled Jellyfin sync remains the catch-up path.

## License

The plugin is licensed under GPL-3.0-or-later. See [LICENSE](LICENSE).
