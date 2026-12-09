# Original Language Metadata for Jellyfin

This pilot adds a movie metadata provider for Jellyfin 12.4. Jellyfin identifies the movie through TMDb. The provider then uses its original language for the display title, overview, and tagline, and prefers the original names supplied for cast members. Cast entries retain their TMDb person IDs. If the localized lookup is empty, the provider uses the library's metadata as a fallback.

Jellyfin saves the result and writes `movie.nfo` when the library enables the NFO saver. On Jellyfin 12.4 the accompanying credits provider stores cast links before the first NFO write, so the cast is present in the first sidecar. Explicit item metadata language settings and manual Identify requests use the requested language.

## Build and enable

1. Build with the .NET 10 SDK and set `JellyfinServerDir` to the directory containing the Jellyfin 12.4 server assemblies. The official Jellyfin 12.4 container keeps them under `/jellyfin`.

   ```sh
   dotnet build Plugin/Jellyfin.Plugin.OriginalLanguage.csproj -c Release -p:JellyfinServerDir=/path/to/jellyfin
   ```

2. Copy the resulting `Jellyfin.Plugin.OriginalLanguage.dll` and `Plugin/meta.json` into an `OriginalLanguage_1.0.0.0` directory under the server's plugin directory. Restart Jellyfin and verify that **Original Language Metadata** is active.
3. In the test movie library, select **TMDb (Original Language)** as the movie metadata downloader and enable the **Nfo** saver. Select only this TMDb movie metadata provider to prevent another provider from filling the metadata in a different language. Keep the library's existing preferred language as the fallback.
4. Add a movie named with its TMDb ID, such as `Parasite (2019) [tmdbid-496243]`, and scan. Compare the overview and the first credited actor on the detail page and in the generated NFO.

## Enable first imports in an existing library

Keep the `original-language-backfill/backfill-only` file as a fallback. Place `new-movies.json` alongside it with the movie library's absolute container paths in `libraryRoots` and the full paths of all already indexed movies in `existingPaths`. Use the optional `pilotPath` to allow only one new movie before enabling all new imports. Set the library's Movie metadata downloader to **TMDb (Original Language)** and keep the **Nfo** saver enabled. Confirm the setting before importing the pilot file. No full-library scan is required.

First-import mode also checks Jellyfin's last refresh timestamp. Explicit item language settings retain their existing behavior. Supplied NFOs can be localized through the first-import option below. Remove `pilotPath` to allow first imports throughout the configured movie roots, or move `new-movies.json` aside to return the provider to backfill-only operation.

On the first import of a reliably matched movie or series, the plugin fills a blank **Preferred download language** with the original language. Jellyfin uses this preference for future metadata requests and for artwork when an image fetcher such as **TheMovieDb** is enabled. Seasons and episodes can inherit the series preference. The plugin records automatic preferences by Jellyfin item ID under `original-language-backfill/preferred-languages`, including the TMDb ID used to determine the value.

## TV, Anime, and Concerts

For first imports outside the Movies library, put `new-library-video.json` beside `new-movies.json`. Set `libraries.television` and `libraries.concerts` to the corresponding absolute container roots. Under `existingPaths`, list already indexed paths by Jellyfin item type (`Series`, `Season`, `Episode`, and `MusicVideo`). The provider also checks the existing item’s last refresh time.

Select **TMDb (Original Language)** for Series, Season, and Episode in the TV libraries, and for MusicVideo in Concerts. TV and Anime follow the original language of the series for newly imported seasons and episodes. Concerts can be matched with an explicit TMDb or IMDb ID, or an exact title and year for a TMDb entry categorized as Music. First imports write sidecars for matched items through Jellyfin’s native NFO saver, independently of the library-wide saver setting.

## Localize a supplied NFO on first import

Create a `rewrite-incoming-nfo` marker beside the first-import settings. The plugin atomically replaces the supplied file before Jellyfin reads it for the first time. Only unlocked files with a verifiable match are changed. The plugin uses IDs from the sidecar or the media item, and checks series, season, and episode identifiers before using TV metadata. A supplied `<language>` preference is preserved when other metadata is localized. If the original-language source lacks a field, the supplied value remains. Existing media, shared or ambiguous sidecars, and unmatched files retain their normal behavior.

## Backfill existing movies

Both tasks in **Dashboard → Scheduled Tasks → Original Language Metadata** are manual. To install the plugin for backfill only, create an empty `original-language-backfill/backfill-only` file under Jellyfin's data directory (typically `/config/data` in Docker) before restarting. This leaves the normal movie metadata providers in charge of new imports.

1. Run **Preview Original Language Backfill**. Open `original-language-backfill/preview.json` in the server's data directory. Each row shows the current and proposed title, overview, original title, and original language. Rows can be ready, unchanged, skipped, or errors. The preview leaves the library and NFOs as they are.
2. Write `selection.json` beside the preview with the preview's `id` as `previewId` and one to five ready row IDs as `movieIds`. Run **Apply Selected Original Language Backfill**. The task checks the live database record and the NFO hash against the preview before writing.
3. Check the detail page and the NFO. Each run keeps the selected IDs, the original sidecars and the original field values under `original-language-backfill/runs/`. The task preserves existing cast links, provider IDs, collection membership, and unrelated NFO elements. Locked movies, explicit per-movie languages, missing or incompatible NFOs, and shared NFOs are skipped.

```json
{"previewId":"00000000-0000-0000-0000-000000000001","movieIds":["00000000-0000-0000-0000-000000000002"]}
```

## Backfill existing TV and Anime

**Apply Selected Original Language TV and Anime** is a manual task. It consumes reviewed entries in `original-language-tv-backfill/selection.json`. Prepare each entry from the configured TV roots with its Jellyfin item ID, verified TMDb series and item identities, season and episode numbers, recognized NFO path and SHA-256, and current and proposed text fields. Supply a unique `runId` and up to 600 distinct entries. The task writes per-item and linked-name receipts under `original-language-tv-backfill/runs`. Optional `contextParents` entries let an already-applied parent rename update its linked card labels.

The task changes titles, descriptions, and original-language fields. It checks for locks and changed or shared sidecars before updating the library and the NFO. Credits, playback information, and provider IDs are outside this task.

## Backfill existing concerts

**Apply Selected Original Language Concerts** reads `original-language-concert-backfill/selection.json` from Jellyfin's data directory. Supply a unique `runId` and up to 50 distinct `items` in the configured concert roots. Each entry includes the Jellyfin `id`, media `path`, `before` and `after` fields (`title`, `overview`, `originalTitle`, `originalLanguage`, `tmdbId`), and `sidecars` with a `path` and SHA-256 `hash` for each recognized NFO. Verify the recording and edition before supplying its TMDb ID. The task validates current metadata and file hashes, updates both recognized sidecars for a selected disc when supplied, and records the outcome for each item in `original-language-concert-backfill/runs`.

When two linked versions share the same NFO, include every linked version's `id` and `path` in `alternates`. The task checks the version links and updates both Jellyfin items together with their shared NFO.

## Backfill actors

The **Apply Selected Original Language Actors** task is separate from movie backfill and has no automatic trigger. Prepare a read-only preview of each actor’s live credits before creating `original-language-actors/selection.json` under Jellyfin's data directory. Use standard hyphenated Jellyfin IDs.

Each entry includes `personId`, `tmdbPersonId`, `currentName`, `displayName`, `sourceMovieId`, and `workIds`. Select up to 25 actors and include every work with an existing actor credit under the current name. If the proposed name differs from TMDb’s original credit, include an HTTPS `birthNameSource` that you have independently verified. The task checks the source movie cast and the work IDs before it writes. It skips conflicting identities, locked credits, shared sidecars, and movies with missing NFOs.

Set `sourceWorkId` instead of `sourceMovieId` to use a verified series or episode as the credit source. This also supports episode guest stars. Set `includeTelevision` to update related television credits and `requireNfo` to require an existing NFO for every affected work. Review the run results for any work or identity that blocked an update.

When a movie credit links to the wrong TMDb person, include the current ID as `previousTmdbPersonId` and the verified ID as `tmdbPersonId`. Set `workIds` to the single verified source movie ID. The task relinks that movie and preserves the old person's other credits. Set `includeTelevision` to `true` when a confirmed name change also affects series, seasons, or episodes. Existing TV sidecars are updated along with Jellyfin's credits. Works without TV sidecars are updated only in Jellyfin, and library saver settings stay in place.

To separate two people credited under the same name in a series, set `sourceWorkId` to the series ID and `creditRole` to the role verified against the English TMDb series credits. Include the series and the reviewed season or episode IDs in `workIds`. Enable `includeTelevision` and `requireNfo`. The task relinks the specified role and writes the corrected TMDb person ID to its NFO credit.

The task updates the person linked to each actor credit and preserves roles and credit order. It fills any missing NFO credits from the library so that rereading a sparse NFO retains the existing cast and crew. Other movie fields are preserved. For each run, check `runs/<runId>/results.json` for applied work IDs and skips. The original NFOs and credits are stored alongside the results. To restore missing credits after a run, place a `restore-credits.json` array with `runId`, `personId`, and `workId` beside the selection file and run the same task. Recovery keeps the confirmed actor rename and verifies that the current credits are a subset of the saved credits.

## Repair incorrect movie collection IDs

**Repair Verified Movie Collection Metadata** is a manual task. Each entry in `original-language-collections/selection.json` specifies `movieId`, `tmdbMovieId`, `incorrectCollectionId`, and `incorrectCollectionName`. The nullable `correctCollectionId` must match the current TMDb movie details. The task backs up the movie's collection fields and both recognized NFO files before changing them. Existing curated collection names can be kept by setting `preserveLocalCollectionName` when clearing a retired TMDb ID. Edit collection membership separately in Jellyfin.

## Search pilot

`Lab/compose.yaml` starts a separate Jellyfin and Meilisearch. Supply `LAB_DIR`, `LAB_LAN_IP`, and `LAB_MEILI_KEY` through an environment file outside the project. Only the Jellyfin port is available on the LAN. To reproduce the scripted acceptance run, store `base`, `admin_password`, `viewer_password`, and `meili_key` in `local.json` inside that runtime directory, and provide `JELLYFIN_TMDB_API_KEY` or a protected `tmdb-key` file there.

Install the packaged metadata plugin and Meilisearch plugin 1.12.1.9 in the lab, and use `Lab/verify.py` to bootstrap it and import five synthetic video files. Use the `metadata`, `search-config`, `aliases`, and `search` actions to verify the lab. The `aliases` action provisions the sample translations as Meilisearch synonyms. Reapply it after a full index rebuild. The search check compares IDs from both `/Items` and `/Search/Hints` for each query.

The lab tests movies. TV shows and automatic translation indexing for the full library are outside the search pilot.
