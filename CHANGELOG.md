# Changelog

## [Unreleased]

### Added

- Set the preferred download language on reliably matched new movies and series when the item has no explicit language. Record automatic values so reviewed backfills can distinguish them from user preferences. Jellyfin can use the preference to choose artwork.

- Backfill original-language performer names using verified movie, series, or episode credits. Batches can require an existing NFO and report skipped performers while preserving other credits and metadata.

- Apply reviewed original-language metadata to selected existing concerts, with support for correcting confirmed TMDb IDs in Jellyfin and their NFOs.

- Apply reviewed original-language titles and descriptions to existing TV and Anime series, seasons, and episodes. The manual task validates the selected items and sidecars before applying the changes and updates series and season names shown on related episode cards.

- New, reliably matched imports can localize a supplied NFO before Jellyfin reads it. The import updates the supplied file in place while preserving locks, IDs, collection membership, and unrelated NFO fields.

- Extend first-import original-language metadata and NFO writing to TV Shows, Anime, and matched concerts while protecting existing library items and local sidecars.

- A first-import mode for a selected movie library, with an optional single-film pilot. Existing movies are excluded from first-import rules.

- A Jellyfin movie metadata provider that fetches a matched movie in its original language and prefers original cast names when available.
- An isolated Jellyfin and Meilisearch test setup for original, English, and Chinese title search.
- Manual preview and selected-movie backfill tasks for original-language movie metadata, with NFO backups and collection ID checks.
- A manual actor backfill task to apply verified original or birth names across existing credits and their NFO files without refreshing movie metadata.
- A manual, TMDb-verified repair task for stale movie collection IDs in Jellyfin and existing NFO files.

### Fixed

- Preserve the explicit download language already stored in a supplied NFO during first import.

- Relink a verified role across selected series, season, and episode entries when two performers share a name. Preserve their other roles and record the corrected TMDb person ID in the selected NFO credit.

- Repair a confirmed incorrect TMDb actor match on the selected film without moving unrelated credits. Actor backfill can also update related TV credits while keeping existing NFO settings.

- Preserve complete cast and crew when an actor backfill updates an incomplete NFO, so a later Jellyfin refresh retains existing credits. Actor run backups can restore missing credits without replacing movie metadata.
