# Agent instructions

For coding agents working on a local clone of [Scrunchee NFO Manager](https://github.com/migingermohawk/jf-scrunchee-nfo-manager).

## About this repository

Scrunchee NFO Manager (`Jellyfin.Plugin.ScrunchNfoManager`) is a Jellyfin **10.11** plugin (`net9.0`) for keeping library metadata tidy: tagging items by folder, filling missing metadata and artwork from TMDB, shrinking oversized artwork, and inspecting or editing NFO files.  It works with any Jellyfin setup and does not require the [Scrunchee](https://github.com/migingermohawk/scrunchee) app.  See [README.md](README.md) and [docs/details.md](docs/details.md).

- **Issues are open** for bug reports and ideas, with no guarantee they will be answered or acted on.
- **Pull requests are not accepted.**
- **Licence**: GPL-3.0 (`LICENSE`).

## Build and test

Requires the .NET 9.0 SDK.

```sh
dotnet build --configuration Release -warnaserror
dotnet test tests --configuration Release
```

- Built against `Jellyfin.Controller` and `Jellyfin.Model` **10.11.11** (`targetAbi` `10.11.0.0`).  Keep `<PathMap>` in `Jellyfin.Plugin.ScrunchNfoManager.csproj` so build paths are not embedded in the assembly.
- Version numbers (`X.Y.Z.0`) must match across `Jellyfin.Plugin.ScrunchNfoManager.csproj` (`Version` and `AssemblyVersion`), `build.yaml` and `manifest.json`.

## Code layout

| Path | Purpose |
|---|---|
| `Plugin.cs`, `ServiceRegistrator.cs` | Plugin entry point and service registration |
| `Api/` | Admin REST endpoints for mappings, previews, manual runs and the NFO inspector |
| `Services/` | Tagging, TMDB enrichment, artwork download/resize, NFO path resolution, atomic writes and run memory |
| `ScheduledTasks/` | Jellyfin scheduled tasks and new-item watcher |
| `Configuration/` | `PluginConfiguration` model and the Jellyfin dashboard admin page |
| `tests/` | xUnit test suite (`LibraryPathsTests`, `ImageResizeTests`, `EnrichmentOverwriteTests`, …) |

## Conventions and safety

- **Library path containment**: every endpoint accepting a path must verify that it lies inside a configured Jellyfin library folder (`tests/LibraryPathsTests.cs`), and artwork runs only touch movies, series, seasons and episodes (never photo or home-video libraries).
- **Safe media writes**: this plugin modifies files inside media folders.  Write NFOs and images atomically via a temporary file in the same directory, keep NFO edits minimal, and never replace an image with a degraded result if it cannot meet the size target above the minimum width floor.
- **Admin page escaping**: escape every tag name, file name, path and summary before inserting it into `innerHTML`.  The TMDB API key is write-only.
- **No hardcoded addresses or keys**: use `example.com` or `192.0.2.x` in tests and examples.  Use British spelling in user-facing text, and say "server" rather than "household".
