# Changelog

## Unreleased
<!-- manual-only -->
**Upgrade note:** back up `vrscraper.db` first - database migrations run automatically on startup. Afterwards run **Library → Scraping → Full refresh…** once (Home recommends it): it fills the new data for existing videos, adds missing videos from the site catalog and prepares duplicate suggestions. It takes several hours and can be stopped and continued at any time.

**Scraping**
- One **Scrape** button (also the nightly job) runs the complete pipeline: new videos via the site API, details, actress detection, thumbnail fingerprints, online status and duplicates
- **Full refresh**: re-checks the whole library against the complete site catalog, resumable, can stop itself after N hours
- Removed videos are found via the site's removed-videos list - the nightly run takes seconds instead of minutes; optional full status check in Settings
- Videos with your likes, plays, ratings or watchlist entries are never deleted automatically; hidden videos stay hidden
- One central, configurable request gap (Settings → Speed & rating), automatic back-off on errors

**Duplicates**
- Finds re-uploads by comparing thumbnail frames; suggestions split into *sure* and *unsure*, mixed groups can be split
- Merging hides the copies, combines tags/views/rating and moves likes, plays and watchlists to the kept video; copies stay as playback fallback and can be unmerged
- Certain duplicates (nearly identical frames, same duration) are merged automatically after every scrape - on by default, can be turned off in Settings

**Actresses**
- Detection from the site's performer directory with review list and suggestions
- "Duplicates & aliases": the same actress under different spellings, with video thumbnails; merging keeps one name and stores the other as an alias
- "All actresses": rename and remove

**Ratings, tabs & recommendations**
- Ratings weighted by vote count (Settings → Speed & rating); videos without votes count as unrated instead of 0 %
- "Latest" sorts by upload date; upload date, vote count, resolution, fps and bitrate stored per video
- Default tab "Unwatched" removed (identical to "Best Unwatched")
- Recommendations and similar videos use the weighted rating and approved tags only

**Interface**
- New **Library** area (Scraping, Duplicates, Actresses, Tags, Titles, Hidden); Home shows a compact scrape status
- Playback statistics page with session analytics, activity heatmap and calendar
- Tag and actress filter counts combine all active filters

**Fixes & maintenance**
- Watchlist entries can no longer be lost when saving tabs or merging duplicates
- Login page could show "Set Password" on first load after an update
- Browser no longer shows a stale layout after an update (versioned CSS/JS)
- Updated dependencies (.NET 10 packages incl. two security fixes, Bootstrap, video.js, SortableJS)

## v1.2.16 (2026-07-13)
- Add watchlist exclude filters, hover video preview with camera pan, mark-as-seen button on cards and auto-refiltering grid

## v1.2.15 (2026-06-19)
- Fix sporadic player load error via proxy/source retries; add mark-seen+next with live button states
- Target csproj in publish step to avoid solution-level output warning

## v1.2.14 (2026-06-11)
- Force Node24 runtime for remaining Node20-bundled actions

## v1.2.13 (2026-06-11)
- Bump GitHub Actions to Node24-compatible versions

## v1.2.12 (2026-06-11)
- Fix max duration slider reset by committing both range bounds atomically

## v1.2.11 (2026-05-12)
- Add Most Site Views sort option and Most Viewed Unwatched default VR tab
- Improve daily trend chart with proper axes, tick marks, custom tooltip and per-line auto-scaling

## v1.2.10 (2026-05-04)
- Add daily trend chart, similar-videos player context, watchlist/page-size persistence with browser-back fix, perf improvements and player layout polish

## v1.2.9 (2026-04-16)
- Fix scheduled scraping timezone handling for Docker and watchlist filter refresh after bulk-remove

## v1.2.8 (2026-04-12)
- Honor X-Forwarded-* headers so reverse proxy deployments build correct DeoVR/HereSphere URLs

## v1.2.7 (2026-04-09)
- Improve soft-tag filtering with suggested denials UI, case-insensitive lookups, star-phrase and stopword detection

## v1.2.6 (2026-04-09)
- Add soft-tag scraping with approval workflow, tag management page, rescrape priority by LastScrapedUtc

## v1.2.5 (2026-04-07)
- Allow VR headset API endpoints through auth guard

## v1.2.4 (2026-04-05)
- Add automated changelog generation and README overhaul
- Fix scrape logging, live page stop, recommendations, filter UI polish, auth guard, player improvements

## v1.2.3 (2026-04-05)
- Restructure project: extract Scrapers/ and Normalization/ from Services/, move interfaces to subfolders, extract CharacterMappings, remove legacy CSS
- Add focus-visible states, mobile responsiveness, reduced-motion support, design token colors, localStorage safety
- Fix JS event listener leaks, remove pill style duplication, standardize JSON lib, add recommendation fallback, fix tab order and Math.Log guard
- Fix thread safety with ReaderWriterLockSlim, eliminate EventServer race conditions, add filtered items cache and static file caching
- Fix critical crash bugs, remove eval(), add rating bounds, dead thumbnail check and DB indexes
- Add graph page, clickable filter links for tags/actresses, fix rating normalization, persist mute state
- Tune recommendation engine and taste profile display

## v1.2.0 (2026-03-30)
- Add units to settings labels: Min Duration (sec), Scrape Time (HH:MM)
- Tracking & recommendation engine overhaul: VideoEngagement table, multi-feature similarity, diversity injection
- Upgrade VR player libs: video.js 8.23.7, @blaineam/videojs-vr 3.1.1 for working 180 mouse interaction
- Extract VideoCard component, improve filter UX with tooltips, empty states, and vr-panel styling

## v1.1.0 (2026-03-30)
- Fix CI: update .NET SDK from 8.0 to 10.0, setup-dotnet v4
- Decoder fixes: 16 new confusable mappings, protect clean titles from false corrections, 4K leet protection
- Auto-enrich per video after scraping/rescrape, possessive star name matching, mobile hamburger fix
- Remove Ollama/LLM integration completely, decoder-only normalization
- Two-pass decoder architecture, gold testset (5547), UI cleanup, progress fix

## v1.0.26 (2025-12-05)
- Bug fixes

## v1.0.25 (2025-11-20)
- Refactor: extract inline styles to CSS isolation files
- Style fixes and download feature

## v1.0.24 (2025-09-08)
- Fix: remove stopAtKnownVideo option

## v1.0.22 (2025-09-08)
- Add scheduled scraping, thumbnail preview during rescrape, and modern settings UI
- PlayCount visualization

## v1.0.15 (2024-12-17)
- Name refactoring (deovrscraper to vrscraper)

## v1.0.14 (2024-12-17)
- HereSphere support

## v1.0.13 (2024-11-30)
- Tab management and multiple fixes

## v1.0.10 (2024-10-08)
- Tab system, favorites, likes, live view, stats

## v1.0.0 (2024-08-30)
- Initial release
