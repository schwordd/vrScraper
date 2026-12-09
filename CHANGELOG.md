# Changelog

## Unreleased

## v1.3.0 (2026-12-09)
**Before updating:** back up `vrscraper.db`. The database is upgraded automatically on first start. Afterwards run **Full refresh** once - Home shows a button with the expected duration (several hours). It runs in the background and can be stopped and continued at any time.

**Duplicates**
- Re-uploads of the same video are found by comparing thumbnail frames - independent of title and tags.
- Certain duplicates are merged automatically after every scrape (can be turned off in Settings). Less certain ones are shown in Library → Duplicates, marked *sure* or *unsure*, with "Merge all sure" and a split option for mixed groups.
- Merging keeps the best copy (resolution, fps, bitrate), hides the others and combines tags, views and rating. Your likes, plays and watchlist entries move to the kept video. Hidden copies stay as playback fallback, and every merge can be undone.

**Scraping**
- One **Scrape** button - and the nightly job - now runs everything: finds all new videos via the site API (no more gaps), loads details, detects actresses, checks for duplicates and removes videos that were deleted online.
- Deleted videos are detected with the site's removed-videos list: the nightly run takes about a minute instead of a quarter of an hour.
- **Full refresh** compares the library with the complete site catalog, adds missing videos and refreshes all details. It is resumable and can stop itself after a set number of hours.
- One adjustable pause between requests (Settings → Speed & rating) with automatic slow-down on errors.

**Your data is safe**
- Videos you liked, played, rated or put on a watchlist are never deleted automatically - if they disappear online, they are kept hidden.
- "Delete" in the grid and in HereSphere now hides a video (restore under Library → Hidden); it never comes back through a scrape.

**Ratings & tabs**
- Ratings are weighted by the number of votes: 100 % from 3 votes no longer beats 95 % from 2,000 votes. Adjustable in Settings.
- Videos without any vote count as unrated instead of 0 %.
- "Latest" sorts by the upload date on the site, not by when the video was scraped.
- New per-video data: upload date, vote count, resolution, fps and bitrate.
- Default tab "Unwatched" removed - it was identical to "Best Unwatched".
- Recommendations use the weighted rating and approved tags only.

**Actresses**
- Many more actresses are detected in titles, using the site's performer directory. New detections can be reviewed, suggestions accepted.
- **Duplicates & aliases:** the same actress under different spellings is found and shown with video thumbnails. Merging keeps one name; the other becomes an alias, so she is never split again.
- **All actresses:** search, rename and remove wrong names.

**Interface**
- New **Library** area with tabs: Scraping, Duplicates, Actresses, Tags, Titles and Hidden. Settings only contains settings now.
- Home shows a compact scrape status with the time of the last and next scrape.
- New **Statistics** page: playback sessions, activity heatmap and calendar.
- Tag and actress filter counts on the Videos page take all active filters into account.

**Fixes**
- Watchlist entries could get lost when saving tab settings while videos were added from the headset.
- The login page could show "Set Password" on the first load after an update.
- Browsers could show the old layout for days after an update.
- Updated dependencies, including two security fixes (SQLite, OpenAPI).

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
