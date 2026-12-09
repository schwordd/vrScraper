# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Common Development Commands

### Building and Running
```bash
# Build the project
dotnet build

# Run in development mode
dotnet run --project vrScraper

# Publish a single-file executable for Windows
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o release
```

### Docker
```bash
docker-compose up -d        # Start containerized
docker-compose down          # Stop
```

### Database Management
```bash
# Add a new Entity Framework migration
dotnet ef migrations add [MIGRATION_NAME] -o ./DB/Migrations

# Apply migrations to database
dotnet ef database update
```

### Testing
No test projects exist in this solution.

## Architecture Overview

VrScraper is an ASP.NET Core (.NET 10) / Blazor Server application that scrapes VR video metadata and serves it via API endpoints compatible with VR players (DeoVR, HereSphere). Uses SQLite via EF Core, Serilog for logging, HtmlAgilityPack + RestSharp for scraping.

### Project Structure (single project: `vrScraper/`)

- **Controllers/** — API endpoints for VR players and video proxying
  - `VrScraperBaseController` — base with common `BaseUrl` helper
  - `DeoVrController` (`GET /deovr`, `GET /deovr/detail/{id}`) — DeoVR JSON format
  - `HeresphereController` (`POST /heresphere`, `GET /heresphere/{id}`) — HereSphere JSON format
  - `VideoProxyController` (`GET /api/videoproxy/{videoId}`) — video streaming with range requests
- **Services/** — business logic, all registered as **singletons** in `Program.cs`
  - `VideoService` — in-memory cache of all videos (loaded once at startup), playback tracking, likes/dislikes
  - `ScheduledScrapingService` — BackgroundService for the nightly run (Eporner: scrape pipeline; skipped while another operation runs)
  - `DuplicateService` / `DuplicateMerger` — thumbnail perceptual hashes (frames 4/8/12), duplicate suggestions (sure/unsure tiers), merge/unmerge/split; videos with personal data are never deleted (`HasPersonalDataAsync`)
  - `PerformerDirectoryService` — actress directory import, title matching, review and suggestions
  - `ResilientHttp` — shared HTTP client with one central per-host request gap (setting `Site:eporner.com:RequestIntervalMs`, default 500 ms)
  - `RatingScore` — central vote-weighted (Bayesian) site rating used by sorting, tabs, HereSphere stars and leaderboard
  - `SettingService` — in-memory cache of DB settings (key-value)
  - `TabService` — CRUD for configurable content tabs
- **Scrapers/** — site scrapers (`ScraperRegistry`); `EpornerScraper` is split into partials: `.cs` (page parsing, enrichment), `.Api.cs` (Eporner API v2: new videos, status sync, revive), `.Pipeline.cs` (scrape pipeline and resumable full refresh, state in Settings `Site:eporner.com:FullRefresh*`)
- **Normalization/** — title normalization (leet/confusables decoding), soft-tag filtering
- **DB/** — EF Core with SQLite
  - `VrScraperContext` — DbContext with DbSets: VideoItems, Stars, Tags, VideoStars, VideoTags, Tabs, Settings, ScrapeLogs, PlaybackEvents, VideoEngagements, DailySnapshots, VideoFrameHashes, DuplicateIgnores, KnownPerformers
  - `Models/` — `DbVideoItem`, `DbStar`, `DbTag`, `DbVrTab`, `DbSetting` (many-to-many between videos↔stars and videos↔tags)
  - `Migrations/` — EF Core migrations (applied automatically at startup); strip the BOM from generated migration files
  - `Seed/DbDefaults.cs` — seeds default tabs and settings on startup
- **Pages/** — Blazor pages: Index (home: stats + compact scrape status), Videos, Tabs, Statistics, Graph, Live, Settings, Login, and the **Library** area (one nav entry, `LibraryTabs` tab bar, routes `/library/*`): Scraping, Duplicates, Actresses, Tags, Enrichment ("Titles"), Hidden. Old routes `/duplicates`, `/tags`, `/enrichment` still work.
- **Release version:** the GitHub workflow bumps the patch version on every push to master; put e.g. `1.3.0` into `.github/next-version` to raise major/minor (used only while that tag does not exist yet; the file can stay or be deleted later)
- **Components/** — ScrapingTools (Scrape / Full refresh / Advanced single steps, progress via timer poll), ActressDetection, ActressLeaderboard, VideoCard, VideoPlayer, TagOverview, ActorOverview and charts

### Key Design Decisions

- **All-in-Memory Architecture**: All videos loaded into memory at startup for fast VR API responses. Services are singletons.
- **Global Tag Blacklist**: JSON array in Settings DB, applied across both VR APIs and the UI.
- **Auto-Migration**: Database migrations run automatically on startup in `Program.cs`.
- **CORS AllowAll**: Required for VR headset browsers to reach the API.
- **Browser Auto-Launch**: Application opens the browser on startup (platform-aware).

### Configuration

- Port: `appsettings.json` → `"Port"` (default: 5001)
- Database: SQLite connection string in `appsettings.json`
  - Dev: `d:\data\vrscraper\vrscraper.db` (from `appsettings.Development.json`)
- Version: embedded `VERSION` file in project, read at runtime

## Code Style

- **CSS Isolation**: Each Razor component gets its own `.razor.css` file for scoped styles — no inline styles except for truly dynamic values
- **Commit messages**: nur Einzeiler (single-line only)
