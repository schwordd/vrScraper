using Microsoft.EntityFrameworkCore;
using vrScraper.DB;
using vrScraper.DB.Models;
using vrScraper.Normalization.Interfaces;
using vrScraper.Services;
using vrScraper.Services.Interfaces;

namespace vrScraper.Scrapers
{
  /// <summary>
  /// Eporner features based on the official API v2: discovery of new videos, status sync (removed videos)
  /// and a fast metadata refresh. Page scraping is still used for soft tags and stream sources.
  /// </summary>
  public partial class EpornerScraper
  {
    private const string ApiFields = "categories,pornstars,quality";
    private const string ApiCursorKey = "Site:eporner.com:ApiLastNewScanUtc";
    private const int ApiDefaultDaysBack = 30;
    private const string Quality4K = "4K (2160p)";

    private EpornerApiClient? _api;

    /// <summary>Videos that got their details in the last API scrape (new + resumed) - for follow-up steps.</summary>
    public IReadOnlyList<long> LastProcessedVideoIds { get; private set; } = [];
    private EpornerApiClient Api => _api ??= new EpornerApiClient(logger);

    // ------------------------------------------------------------------ runner

    private bool StartExclusive(string name, Func<CancellationToken, Task> work)
    {
      if (_scrapingInprogress)
      {
        logger.LogWarning("{Name}: another operation is running, ignoring request", name);
        return false;
      }

      _scrapingInprogress = true;
      InitializeNewScraping();
      var token = _cancellationTokenSource!.Token;
      _scrapingStatus = $"{name}: starting...";

      Task.Run(async () =>
      {
        try
        {
          await work(token);
        }
        catch (OperationCanceledException)
        {
          logger.LogInformation("{Name} cancelled", name);
        }
        catch (ScrapeBlockedException ex)
        {
          logger.LogError("{Name} aborted: {Message}", name, ex.Message);
          _scrapingStatus = $"⚠ {name} aborted: {ex.Message}";
          await Task.Delay(8000, CancellationToken.None);
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "{Name} failed", name);
          _scrapingStatus = $"⚠ {name} failed: {ex.Message}";
          await Task.Delay(8000, CancellationToken.None);
        }
        finally
        {
          _scrapingInprogress = false;
          _scrapingStatus = string.Empty;
          _pipelineStep = string.Empty;
          _currentVideoThumbnail = null;
          _currentVideoTitle = null;
          await vs.ReloadVideos();
          logger.LogInformation("{Name} finished", name);
        }
      });
      return true;
    }

    public void StartApiScrapeNew(int daysBack) => _ = StartExclusive("API scrape", ct => RunApiScrapeNewWithLog(daysBack, ct));
    public void StartApiStatusSync() => _ = StartExclusive("API status sync", SyncStatusViaApi);
    public void StartApiRescrape() => _ = StartExclusive("API reScrape", RescrapeViaApi);

    // ------------------------------------------------------------------ 1. new videos

    private async Task RunApiScrapeNewWithLog(int daysBack, CancellationToken ct, bool triggerHashing = true)
    {
      var scrapeLogService = serviceProvider.GetRequiredService<IScrapeLogService>();
      DbScrapeLog? log = null;
      try
      {
        log = await scrapeLogService.StartLog(SiteName, IsScheduledScraping ? "Scheduled (API)" : "Manual (API)");
      }
      catch (Exception ex)
      {
        logger.LogError(ex, "Could not create scrape log");
      }

      var status = "Error";
      ScrapeResult? result = null;
      try
      {
        result = await ScrapeNewViaApi(daysBack, ct);
        status = "Completed";
        if (triggerHashing)
          StartHashingOfNewVideos();
      }
      catch (OperationCanceledException)
      {
        status = "Cancelled";
        throw;
      }
      catch (ScrapeBlockedException)
      {
        status = "Blocked";
        throw;
      }
      finally
      {
        if (log != null)
        {
          try
          {
            await scrapeLogService.FinishLog(log.Id, result?.Pages ?? 0, result?.NewVideos ?? 0, result?.Duplicates ?? 0, result?.Errors ?? 0, status);
          }
          catch (Exception ex)
          {
            logger.LogError(ex, "Could not finish scrape log {Id}", log.Id);
          }
        }
      }
    }

    /// <summary>
    /// Finds new VR 4K videos via the API (complete, unlike the listing which is not sorted by date),
    /// inserts them and loads their details from the video page (soft tags) - falling back to the
    /// API data (categories, actresses) if the page cannot be loaded.
    /// </summary>
    public async Task<ScrapeResult> ScrapeNewViaApi(int daysBack, CancellationToken ct)
    {
      var settingService = serviceProvider.GetRequiredService<ISettingService>();
      var runStartUtc = DateTime.UtcNow;

      DateTime sinceUtc;
      if (daysBack > 0)
        sinceUtc = runStartUtc.AddDays(-daysBack);
      else if (DateTime.TryParse(settingService.GetSettingValue(ApiCursorKey), null, System.Globalization.DateTimeStyles.RoundtripKind, out var cursor))
        sinceUtc = cursor;
      else
        sinceUtc = runStartUtc.AddDays(-ApiDefaultDaysBack);

      logger.LogInformation("API scrape: looking for new VR 4K videos added since {Since:u}", sinceUtc);

      // --- Phase 1: scan the API listing
      var candidates = new Dictionary<string, ApiVideo>();
      int page = 1, totalPages = 1, scanned = 0;
      while (page <= totalPages)
      {
        ct.ThrowIfCancellationRequested();
        var result = await Api.SearchAsync("all", page, 1000, "latest", sinceUtc, ApiFields, ct);
        totalPages = result.TotalPages;
        scanned += result.Videos.Count;
        foreach (var v in result.Videos.Where(v => v.IsVr4K))
          candidates[v.Id] = v;
        _scrapingStatus = $"API scan: page {page}/{Math.Max(totalPages, 1)} - {scanned} videos checked, {candidates.Count} VR 4K";
        page++;
      }

      var minDurationSeconds = int.TryParse(settingService.GetSettingValue($"Site:{SiteName}:MinDuration"), out var md) ? md : 0;
      if (minDurationSeconds > 0)
        candidates = candidates.Where(c => c.Value.LengthSec >= minDurationSeconds).ToDictionary(c => c.Key, c => c.Value);

      // --- Phase 2: insert the ones we do not know yet
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var known = await context.VideoItems.Where(v => v.Site == SiteName)
        .Select(v => new { v.Id, v.SiteVideoId, v.Link, v.ParsedDetails, v.Thumbnail, v.Title }).ToListAsync(ct);
      var knownNumeric = known.Select(k => k.SiteVideoId).ToHashSet();
      var knownHash = known.Select(k => EpornerApiClient.ExtractVideoId(k.Link)).Where(h => h != null).ToHashSet();
      var unparsedByNumeric = known.Where(k => !k.ParsedDetails).ToDictionary(k => k.SiteVideoId);

      var newVideos = new List<(DbVideoItem Db, ApiVideo? Api)>();
      // Bereits angelegt, aber ohne Details (z. B. abgebrochener Lauf) - werden in Phase 3 mit abgearbeitet
      var resumeVideos = new List<(DbVideoItem Db, ApiVideo? Api)>();
      var skipped = 0;
      foreach (var api in candidates.Values)
      {
        var numericId = EpornerApiClient.ExtractNumericId(api.DefaultThumb?.Src);
        if (numericId == null)
        {
          logger.LogWarning("API scrape: no numeric id in thumbnail of {Id} ({Thumb}) - skipped", api.Id, api.DefaultThumb?.Src);
          skipped++;
          continue;
        }
        if (knownNumeric.Contains(numericId) || knownHash.Contains(api.Id))
        {
          if (unparsedByNumeric.TryGetValue(numericId, out var unparsed))
            resumeVideos.Add((new DbVideoItem { Id = unparsed.Id, Thumbnail = unparsed.Thumbnail, Title = unparsed.Title }, api));
          continue;
        }

        var db = new DbVideoItem
        {
          Site = SiteName,
          SiteVideoId = numericId,
          Duration = TimeSpan.FromSeconds(api.LengthSec),
          IsVr = true,
          Link = api.Url,
          Quality = Quality4K,
          SiteRating = api.RatingNormalized,
          Thumbnail = api.DefaultThumb?.Src,
          Title = api.Title ?? string.Empty,
          Views = api.Views,
          Fps = api.Quality?.Fps > 0 ? api.Quality.Fps : null,
          UploadedUtc = api.AddedUtc,
          ParsedDetails = false,
          AddedUTC = DateTime.UtcNow
        };
        context.VideoItems.Add(db);
        newVideos.Add((db, api));
        knownNumeric.Add(numericId);
      }
      // Auch unbearbeitete Videos ausserhalb des Zeitfensters mitnehmen (nur Seite, ohne API-Fallback)
      var resumedIds = resumeVideos.Select(r => r.Db.Id).ToHashSet();
      foreach (var u in unparsedByNumeric.Values.Where(u => !resumedIds.Contains(u.Id)))
        resumeVideos.Add((new DbVideoItem { Id = u.Id, Thumbnail = u.Thumbnail, Title = u.Title }, null));

      await context.SaveChangesAsync(ct);
      logger.LogInformation("API scrape: {Candidates} VR 4K candidates, {New} new videos added, {Resume} known without details",
        candidates.Count, newVideos.Count, resumeVideos.Count);

      var toProcess = newVideos.Concat(resumeVideos).ToList();
      LastProcessedVideoIds = toProcess.Select(v => v.Db.Id).ToList();

      // --- Phase 3: details (page for soft tags, API as fallback)
      var titleNormService = await GetTitleNormServiceIfEnabled();
      var throttle = new AdaptiveThrottle(logger, errorBackoffOnly: true);
      var pageFetchEnabled = true;
      var errorCount = 0;

      for (var i = 0; i < toProcess.Count; i++)
      {
        ct.ThrowIfCancellationRequested();
        var (video, api) = toProcess[i];
        _currentVideoThumbnail = video.Thumbnail;
        _currentVideoTitle = video.Title;
        _scrapingStatus = $"API scrape - details: {i + 1}/{toProcess.Count}" + (pageFetchEnabled ? "" : " (API data only)");

        // Eigener Context pro Video: schlaegt etwas fehl, bleibt kein inkonsistenter Tracker-Zustand fuer
        // den Fallback oder das naechste Video zurueck
        var usedPage = false;
        if (pageFetchEnabled)
        {
          try
          {
            using var pageScope = serviceProvider.CreateScope();
            var pageContext = pageScope.ServiceProvider.GetRequiredService<VrScraperContext>();
            var pageVideo = await pageContext.VideoItems.FindAsync([video.Id], ct)
                            ?? throw new InvalidOperationException($"Video {video.Id} vanished");
            await ParseDetails(pageVideo, pageContext, ct);
            throttle.RegisterSuccess();
            usedPage = true;
          }
          catch (OperationCanceledException) when (ct.IsCancellationRequested)
          {
            throw;
          }
          catch (VideoNotFoundException)
          {
            logger.LogWarning("API scrape: video {Id} page is already gone (404 or removal notice)", video.Id);
            errorCount++;
            await vs.UpdateVideoErrorCount(video.Id);
            continue;
          }
          catch (Exception ex)
          {
            logger.LogWarning("API scrape: page details for {Id} failed ({Message}) - using API data", video.Id, ex.Message);
            throttle.RegisterError();
            if (throttle.ConsecutiveErrors >= MaxConsecutiveErrors)
            {
              // Seite blockt: fuer den Rest nur noch API-Daten (Soft-Tags kommen spaeter per reScrape)
              logger.LogWarning("API scrape: {Count} page errors in a row - continuing with API data only", throttle.ConsecutiveErrors);
              pageFetchEnabled = false;
            }
          }
        }

        if (!usedPage && api != null)
        {
          try
          {
            using var apiScope = serviceProvider.CreateScope();
            var apiContext = apiScope.ServiceProvider.GetRequiredService<VrScraperContext>();
            await ApplyApiDetails(video.Id, apiContext, api, ct);
          }
          catch (Exception ex) when (ex is not OperationCanceledException)
          {
            logger.LogError(ex, "API scrape: could not apply API details for {Id}", video.Id);
            errorCount++;
          }
        }

        if (titleNormService != null)
        {
          try
          {
            await titleNormService.EnrichSingleVideo(video.Id, ct);
          }
          catch (Exception ex) when (ex is not OperationCanceledException)
          {
            logger.LogError(ex, "API scrape: enrichment failed for {Id}", video.Id);
          }
        }

        if (usedPage && i < toProcess.Count - 1)
          await throttle.WaitAsync(ct);
      }

      // Cursor fuer den naechsten Lauf (1 Tag Ueberlappung: API-Cache bis 2 h, Zeitzonen)
      if (daysBack <= 0 || sinceUtc <= runStartUtc.AddDays(-1))
        await settingService.SaveSetting(ApiCursorKey, runStartUtc.AddDays(-1).ToString("O"));

      _scrapingStatus = $"✓ API scrape finished - {newVideos.Count} new videos ({candidates.Count} VR 4K since {sinceUtc:yyyy-MM-dd})";
      logger.LogInformation("API scrape finished: {New} new, {Errors} errors, {Skipped} skipped", newVideos.Count, errorCount, skipped);
      // Folgeschritte (Darstellerinnen-Abgleich, Dubletten) lesen den Speicher-Cache - neue Videos muessen drin sein
      if (newVideos.Count > 0)
        await vs.ReloadVideos();
      await Task.Delay(3000, ct);

      return new ScrapeResult(page - 1, newVideos.Count, candidates.Count - newVideos.Count - skipped, errorCount);
    }

    private async Task<ITitleNormalizationService?> GetTitleNormServiceIfEnabled()
    {
      var settingService = serviceProvider.GetRequiredService<ISettingService>();
      var autoEnrichSetting = await settingService.GetSetting($"Site:{SiteName}:AutoEnrichEnabled");
      var autoEnrich = autoEnrichSetting == null || autoEnrichSetting.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
      return autoEnrich ? serviceProvider.GetRequiredService<ITitleNormalizationService>() : null;
    }

    // ------------------------------------------------------------------ 2. status sync

    /// <summary>Extra pause between status batches (on top of the central request gap).</summary>
    private static readonly TimeSpan StatusBatchGap = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Checks every Eporner video via the API status endpoint (100 per request).
    /// Deletes a video only when the API says removed/unknown AND its page answers 404.
    /// </summary>
    public Task SyncStatusViaApi(CancellationToken ct) => SyncStatusViaApi(full: true, ct);

    /// <summary>
    /// <paramref name="full"/>: ask the status API for every video (~500 heavy requests, ~16 min). Otherwise (delta):
    /// one download of the site's removed-videos list, only listed videos get their page checked.
    /// </summary>
    public async Task SyncStatusViaApi(bool full, CancellationToken ct)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      // Auch "online entfernte" Videos: kommen sie zurueck, werden sie wiederbelebt
      var videos = await context.VideoItems.AsNoTracking()
        .Where(v => v.Site == SiteName)
        .Select(v => new { v.Id, v.Link, v.ErrorCount, v.Title, v.Thumbnail, Removed = v.RemovedOnlineUtc != null })
        .ToListAsync(ct);

      var byHash = new Dictionary<string, (long Id, string? Link, int? ErrorCount, string Title, string? Thumbnail, bool Removed)>();
      var noId = 0;
      foreach (var v in videos)
      {
        var hash = EpornerApiClient.ExtractVideoId(v.Link);
        if (hash == null) { noId++; continue; }
        byHash[hash] = (v.Id, v.Link, v.ErrorCount, v.Title, v.Thumbnail, v.Removed);
      }
      if (noId > 0)
        logger.LogWarning("Status sync: {Count} videos without recognizable video id in link - skipped", noId);

      // --- Phase 1: API status in batches of 100
      var hashes = byHash.Keys.ToList();
      var gone = new List<string>();
      var activeWithErrors = new List<long>();
      var reviveCandidates = new List<string>();
      int active = 0, unavailable = 0;

      if (full)
      {
        for (var i = 0; i < hashes.Count; i += 100)
        {
          ct.ThrowIfCancellationRequested();
          var batch = hashes.Skip(i).Take(100).ToList();
          var statuses = await Api.GetStatusAsync(batch, ct);
          foreach (var hash in batch)
          {
            if (!statuses.TryGetValue(hash, out var s))
              continue; // GetStatusAsync guarantees one entry per id
            if (byHash[hash].Removed)
            {
              // Tombstone: nur interessant, wenn die API es wieder als aktiv meldet
              if (s.IsActive)
                reviveCandidates.Add(hash);
              continue;
            }
            if (s.IsActive)
            {
              active++;
              if ((byHash[hash].ErrorCount ?? 0) > 0)
                activeWithErrors.Add(byHash[hash].Id);
            }
            else if (s.IsGone)
              gone.Add(hash);
            else
              unavailable++;
          }
          _scrapingStatus = $"API status: {Math.Min(i + 100, hashes.Count)}/{hashes.Count} - active {active}, gone {gone.Count}, unavailable {unavailable}";
          // Status-Abfragen mit 100 IDs sind schwer: im 0,5-s-Takt wurde die Verbindung nach ~90 s gekappt (Dez 2026).
          // Eigene, groessere Pause nur hier - ~360 Abfragen fuer 36k Videos dauern so ~12 statt ~3 Minuten.
          if (i + 100 < hashes.Count)
            await Task.Delay(StatusBatchGap, ct);
        }
      }
      else
      {
        // Delta: eine Liste ALLER entfernten Videos der Seite (1 Anfrage) statt ~500 schwerer Status-Abfragen.
        // Danach wie gewohnt: jedes Video der Liste wird vor dem Loeschen auf seiner Seite gegengeprueft.
        _scrapingStatus = "Removed-videos list: downloading...";
        var removedIds = await Api.FindRemovedAsync(byHash.Keys.ToHashSet(),
          lines => _scrapingStatus = $"Removed-videos list: {lines / 1_000_000.0:F1} million ids read...", ct);
        foreach (var (hash, info) in byHash)
        {
          var listed = removedIds.Contains(hash);
          if (info.Removed)
          {
            // Tombstone nicht mehr in der Liste: vielleicht wieder online - Seite pruefen
            if (!listed)
              reviveCandidates.Add(hash);
          }
          else if (listed)
            gone.Add(hash);
          else
            active++;
        }

        var tombstones = byHash.Values.Count(v => v.Removed);
        if (tombstones > 50 && reviveCandidates.Count == tombstones)
          logger.LogWarning("Status sync: none of {Count} removed videos is on the removed-videos list - list format changed? Revive checks limited", tombstones);
        // Wiederbelebung ist selten: hoechstens 100 Seitenpruefungen pro Lauf, zufaellig - der Rest kommt spaeter dran
        // (sonst wuerde z. B. ein geaendertes Listenformat jede Nacht tausende Seitenaufrufe ausloesen)
        if (reviveCandidates.Count > 100)
        {
          var random = new Random();
          reviveCandidates = reviveCandidates.OrderBy(_ => random.Next()).Take(100).ToList();
        }
      }

      // Videos die laut API abspielbar sind: Fehlermarkierung zuruecksetzen
      if (activeWithErrors.Count > 0)
      {
        foreach (var chunk in activeWithErrors.Chunk(500))
        {
          var ids = chunk.ToList();
          await context.VideoItems.Where(v => ids.Contains(v.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.ErrorCount, 0), ct);
        }
        logger.LogInformation("Status sync: reset error mark of {Count} active videos", activeWithErrors.Count);
      }

      logger.LogInformation("Status sync: {Active} active, {Gone} removed/unknown, {Unavailable} unavailable", active, gone.Count, unavailable);

      // --- Phase 2: second opinion from the video page before anything is deleted
      var throttle = new AdaptiveThrottle(logger, errorBackoffOnly: true);
      int deleted = 0, tombstoned = 0, kept = 0, unclear = 0, liveDespiteApi = 0;
      var promotedAny = false;
      const int maxConsecutiveUnclear = 5;

      for (var i = 0; i < gone.Count; i++)
      {
        ct.ThrowIfCancellationRequested();
        var info = byHash[gone[i]];
        _currentVideoThumbnail = info.Thumbnail;
        _currentVideoTitle = info.Title;
        _scrapingStatus = $"Verifying removed videos: {i + 1}/{gone.Count} - Ok: {kept}, Dead: {deleted}, Errors: {unclear}";

        try
        {
          await LoadPageAsync(info.Link!, ct);
          // Seite ist noch da - API und Seite widersprechen sich: behalten
          kept++;
          liveDespiteApi++;
          throttle.RegisterSuccess();
          logger.LogWarning("Status sync: API reports {Hash} as gone, but the page is still live - keeping", gone[i]);

          // Systematischer Widerspruch? Dann lieber abbrechen als auf eine Seite zu vertrauen
          if (liveDespiteApi >= 20 && deleted == 0)
            throw new ScrapeBlockedException("API and video pages disagree for 20 videos in a row - stopping without deleting");
        }
        catch (VideoNotFoundException)
        {
          // Ohne Gruppe: loeschen. In einer Gruppe: als "online entfernt" behalten (Titel/Tags bleiben im
          // Gesamt-Video), ggf. rueckt eine lebende Kopie nach (inkl. Like, Verlauf, Watchlists)
          using var deleteScope = serviceProvider.CreateScope();
          var deleteContext = deleteScope.ServiceProvider.GetRequiredService<VrScraperContext>();
          var result = await DuplicateMerger.HandleRemovedOnlineAsync(deleteContext, info.Id);
          deleted++;
          if (result == DuplicateMerger.RemovedOnlineResult.KeptAsTombstone)
          {
            tombstoned++;
            promotedAny = true;
            logger.LogInformation("Status sync: video {Id} '{Title}' removed online - kept as invisible tombstone (duplicate group or personal data)", info.Id, info.Title);
          }
          else
          {
            logger.LogInformation("Status sync: deleted video {Id} '{Title}' (API gone + page gone)", info.Id, info.Title);
          }
          throttle.RegisterSuccess();
        }
        catch (ScrapeBlockedException ex) when (!ex.Message.StartsWith("API and video pages"))
        {
          unclear++;
          throttle.RegisterError();
          logger.LogWarning("Status sync: could not verify {Hash} ({Message}) - keeping", gone[i], ex.Message);
          if (throttle.ConsecutiveErrors >= maxConsecutiveUnclear)
            throw new ScrapeBlockedException($"{maxConsecutiveUnclear} page checks in a row failed (rate limit?) - stopped, {deleted} deleted so far");
        }

        if (i < gone.Count - 1)
          await throttle.WaitAsync(ct);
      }

      // --- Phase 3: wieder online? Nur wenn auch die Seite wieder einen Player zeigt
      var revived = 0;
      for (var i = 0; i < reviveCandidates.Count; i++)
      {
        ct.ThrowIfCancellationRequested();
        var info = byHash[reviveCandidates[i]];
        _scrapingStatus = $"Checking videos back online: {i + 1}/{reviveCandidates.Count} - revived: {revived}";
        try
        {
          var page = await LoadPageAsync(info.Link!, ct);
          if (!page.ParsedText.Contains("EP.video.player.") && !page.ParsedText.Contains("VideoObject"))
            continue; // unklar - lieber nichts aendern
          await context.VideoItems.Where(v => v.Id == info.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.RemovedOnlineUtc, (DateTime?)null).SetProperty(v => v.ErrorCount, 0), ct);
          revived++;
          promotedAny = true;
          logger.LogInformation("Status sync: video {Id} '{Title}' is back online - revived", info.Id, info.Title);
        }
        catch (VideoNotFoundException)
        {
          // API und Seite widersprechen sich - bleibt entfernt
        }
        catch (ScrapeBlockedException ex)
        {
          logger.LogWarning("Status sync: could not check {Hash} for revival ({Message}) - unchanged", reviveCandidates[i], ex.Message);
        }
      }
      if (reviveCandidates.Count > 0)
        logger.LogInformation("Status sync: {Revived} of {Candidates} removed videos are back online", revived, reviveCandidates.Count);

      if (promotedAny)
        await serviceProvider.GetRequiredService<ITabService>().Initialize();
      // Folgeschritte lesen den Speicher-Cache - geloeschte/wiederbelebte Videos muessen dort stimmen
      if (deleted > 0 || revived > 0)
        await vs.ReloadVideos();

      _scrapingStatus = $"✓ API status sync finished - Ok: {active}, Dead: {deleted} ({deleted - tombstoned} deleted, {tombstoned} kept hidden), Errors: {unclear + kept} (gone per API: {gone.Count}, unavailable: {unavailable})";
      logger.LogInformation("Status sync finished: {Deleted} deleted, {Tombstoned} kept as tombstone, {Kept} kept (page live), {Unclear} unclear", deleted - tombstoned, tombstoned, kept, unclear);
      await Task.Delay(5000, ct);
    }

    /// <summary>
    /// Hashes thumbnails of new videos in the background (seconds via the CDN) so new duplicates show up as
    /// suggestions on the duplicates page. Only unhashed videos are processed; merging always stays manual.
    /// </summary>
    private void StartHashingOfNewVideos()
    {
      try
      {
        serviceProvider.GetRequiredService<IDuplicateService>().StartHashing();
      }
      catch (Exception ex)
      {
        logger.LogWarning("Could not start thumbnail hashing after scrape: {Message}", ex.Message);
      }
    }

    // ------------------------------------------------------------------ quality info (duplicates)

    public async Task<(int? Fps, int? BitrateKbps)> RefreshQualityInfo(long videoId, CancellationToken ct = default)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var video = await context.VideoItems.FindAsync([videoId], ct);
      if (video == null) return (null, null);

      var hash = EpornerApiClient.ExtractVideoId(video.Link);
      if (hash != null)
      {
        try
        {
          var api = await Api.GetVideoAsync(hash, "quality", ct);
          if (api?.Quality?.Fps > 0)
            video.Fps = api.Quality.Fps;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          logger.LogWarning("Quality info: API lookup for {Id} failed: {Message}", videoId, ex.Message);
        }
      }

      try
      {
        var (_, _, _, _, details) = await GetDetails(video, ct);
        var kbps = ParseBitrateKbps(details.Bitrate);
        if (kbps.HasValue)
          video.BitrateKbps = kbps;
        if (details.Width > 0 && details.Height > 0)
        {
          video.Width = details.Width;
          video.Height = details.Height;
        }
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        logger.LogWarning("Quality info: page lookup for {Id} failed: {Message}", videoId, ex.Message);
      }

      await context.SaveChangesAsync(ct);

      // Im Speicher nachziehen, damit die Anzeige ohne Reload stimmt
      var mem = await vs.GetVideoById(videoId);
      if (mem != null)
      {
        mem.Fps = video.Fps;
        mem.BitrateKbps = video.BitrateKbps;
        mem.Width = video.Width;
        mem.Height = video.Height;
      }
      return (video.Fps, video.BitrateKbps);
    }

    /// <summary>"6000k", "6000 kbps", "6.5 Mbps", "6000000" (bps) -> kbit/s.</summary>
    internal static int? ParseBitrateKbps(string? raw)
    {
      if (string.IsNullOrWhiteSpace(raw)) return null;
      var m = System.Text.RegularExpressions.Regex.Match(raw.Trim(), @"^([\d.,]+)\s*([kKmMgG]?)\s*(?:b(?:it)?p?s?|bit/s)?$");
      if (!m.Success) return null;
      if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
        return null;
      var kbps = m.Groups[2].Value.ToLowerInvariant() switch
      {
        "k" => value,
        "m" => value * 1000,
        "g" => value * 1_000_000,
        _ => value >= 100_000 ? value / 1000 : value // ohne Einheit: grosse Zahl = bit/s, sonst kbit/s
      };
      return kbps is > 0 and < 10_000_000 ? (int)Math.Round(kbps) : null;
    }

    // ------------------------------------------------------------------ 3. metadata refresh

    /// <summary>
    /// Refreshes categories, actresses, views, rating, title and duration of all Eporner videos via the API.
    /// Soft tags (only on the video page) are left untouched.
    /// </summary>
    public async Task RescrapeViaApi(CancellationToken ct)
    {
      List<(long Id, string? Link)> videos;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        videos = (await context.VideoItems.AsNoTracking().WorthScraping()
            .Where(v => v.Site == SiteName)
            .OrderBy(v => v.LastScrapedUtc)
            .Select(v => new { v.Id, v.Link })
            .ToListAsync(ct))
          .Select(v => (v.Id, v.Link)).ToList();
      }

      var titleNormService = await GetTitleNormServiceIfEnabled();
      var startTime = DateTime.UtcNow;
      int success = 0, gone = 0, errors = 0;

      for (var i = 0; i < videos.Count; i++)
      {
        ct.ThrowIfCancellationRequested();
        var (id, link) = videos[i];

        var elapsed = DateTime.UtcNow - startTime;
        var eta = TimeSpan.FromSeconds((videos.Count - (i + 1)) * (elapsed.TotalSeconds / (i + 1)));
        _scrapingStatus = $"API reScrape: {i + 1} / {videos.Count} ({(i + 1) * 100.0 / videos.Count:F1}%) - ETA: {FormatDuration(eta)} | Errors: {errors}, Gone: {gone}, Success: {success}";

        var hash = EpornerApiClient.ExtractVideoId(link);
        if (hash == null)
        {
          errors++;
          continue;
        }

        var api = await Api.GetVideoAsync(hash, ApiFields, ct); // ScrapeBlockedException aborts the run
        if (api == null)
        {
          // Laut API weg: nur markieren - geloescht wird im Status-Sync (mit Seiten-Gegenprobe)
          gone++;
          await vs.UpdateVideoErrorCount(id);
          continue;
        }

        try
        {
          using var itemScope = serviceProvider.CreateScope();
          var itemContext = itemScope.ServiceProvider.GetRequiredService<VrScraperContext>();
          _currentVideoThumbnail = api.DefaultThumb?.Src;
          _currentVideoTitle = api.Title;

          var titleChanged = await ApplyApiDetails(id, itemContext, api, ct);
          if (titleChanged && titleNormService != null)
            await titleNormService.EnrichSingleVideo(id, ct);
          success++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          errors++;
          logger.LogError(ex, "API reScrape: could not update video {Id}", id);
        }
      }

      logger.LogInformation("API reScrape finished: {Success} updated, {Gone} gone (marked), {Errors} errors, duration {Duration}",
        success, gone, errors, FormatDuration(DateTime.UtcNow - startTime));
      _scrapingStatus = $"✓ API reScrape finished - {success} updated, {gone} gone (marked as error), {errors} errors";
      await Task.Delay(5000, ct);
    }

    /// <summary>
    /// Applies API data to a video: category tags and actresses are synced (soft tags and auto-detected
    /// links stay), views, rating, title and duration are updated. Returns true if the title changed
    /// (auto-detected links are then removed so enrichment can rebuild them).
    /// </summary>
    private async Task<bool> ApplyApiDetails(long videoId, VrScraperContext context, ApiVideo api, CancellationToken ct)
    {
      var video = await context.VideoItems.FindAsync([videoId], ct)
                  ?? throw new InvalidOperationException($"Video {videoId} not found");

      var tagLinks = await context.VideoTags.Include(vt => vt.Tag).Where(vt => vt.VideoId == videoId).ToListAsync(ct);
      var starLinks = await context.VideoStars.Include(vs => vs.Star).Where(vs => vs.VideoId == videoId).ToListAsync(ct);

      var titleChanged = !string.IsNullOrWhiteSpace(api.Title) && api.Title != video.Title;
      if (titleChanged)
      {
        logger.LogInformation("Title of {Id} changed: '{Old}' -> '{New}'", videoId, video.Title, api.Title);
        video.Title = api.Title;
        video.NormalizedTitle = null;
      }

      // --- Category tags (same normalization as the page scraper)
      var categoryNames = (api.Categories ?? [])
        .Select(c => tagNorm.NormalizeTag(c.Name))
        .Where(n => !string.IsNullOrWhiteSpace(n))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

      var desiredTagIds = new HashSet<long>();
      foreach (var name in categoryNames)
      {
        var tag = await context.Tags.Where(t => t.Name.ToLower() == name.ToLower()).FirstOrDefaultAsync(ct);
        if (tag == null)
        {
          tag = new DbTag { Name = name };
          context.Tags.Add(tag);
          context.VideoTags.Add(new DbVideoTag { Video = video, Tag = tag, IsAutoDetected = false });
          continue;
        }

        if (!desiredTagIds.Add(tag.Id))
          continue;

        var existing = tagLinks.FirstOrDefault(l => l.TagId == tag.Id);
        if (existing == null)
          context.VideoTags.Add(new DbVideoTag { VideoId = videoId, TagId = tag.Id, IsAutoDetected = false });
        else if (existing.IsAutoDetected)
          existing.IsAutoDetected = false; // jetzt echte Kategorie
      }

      foreach (var link in tagLinks.Where(l => !desiredTagIds.Contains(l.TagId)))
      {
        if (link.IsAutoDetected)
        {
          // Automatisch erkannte Verknuepfungen basieren auf dem alten Titel - Enrichment baut sie neu auf
          if (titleChanged)
            context.VideoTags.Remove(link);
        }
        else if (!link.Tag.IsSoftTag)
        {
          // Kategorie, die es laut Site nicht mehr gibt (Soft-Tags bleiben - die liefert die API nicht)
          context.VideoTags.Remove(link);
        }
      }

      // --- Actresses
      var starNames = (api.Pornstars ?? [])
        .Select(p => p.Name?.Trim())
        .Where(n => !string.IsNullOrWhiteSpace(n))
        .Select(n => StarAliases.Resolve(n!))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

      var desiredStarIds = new HashSet<long>();
      foreach (var name in starNames)
      {
        var star = await context.Stars.Where(s => s.Name == name).FirstOrDefaultAsync(ct);
        if (star == null)
        {
          star = new DbStar { Name = name! };
          context.Stars.Add(star);
          context.VideoStars.Add(new DbVideoStar { Video = video, Star = star, IsAutoDetected = false });
          continue;
        }

        if (!desiredStarIds.Add(star.Id))
          continue;

        var existing = starLinks.FirstOrDefault(l => l.StarId == star.Id);
        if (existing == null)
          context.VideoStars.Add(new DbVideoStar { VideoId = videoId, StarId = star.Id, IsAutoDetected = false });
        else if (existing.IsAutoDetected)
          existing.IsAutoDetected = false;
      }

      foreach (var link in starLinks.Where(l => !desiredStarIds.Contains(l.StarId)))
      {
        if (!link.IsAutoDetected || titleChanged)
          context.VideoStars.Remove(link);
      }

      // --- Plain fields
      video.Views = api.Views;
      if (api.RatingNormalized.HasValue)
        video.SiteRating = api.RatingNormalized.Value;
      if (api.LengthSec > 0)
        video.Duration = TimeSpan.FromSeconds(api.LengthSec);
      if (api.Quality?.Fps > 0)
        video.Fps = api.Quality.Fps;
      if (api.AddedUtc.HasValue)
        video.UploadedUtc = api.AddedUtc;
      video.LastScrapedUtc = DateTime.UtcNow;

      await context.SaveChangesAsync(ct);
      return titleChanged;
    }
  }
}
