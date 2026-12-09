using Microsoft.EntityFrameworkCore;
using vrScraper.DB.Models;
using vrScraper.DB;
using vrScraper.Services.Interfaces;

namespace vrScraper.Scrapers
{
  /// <summary>
  /// Maintenance pipelines: "Scrape" (new videos, fully enriched - also used nightly) and "Full refresh"
  /// (everything again for all existing videos). Steps run one after another; Stop cancels the current step,
  /// the next run continues where it makes sense (unhashed videos, oldest refresh first).
  /// </summary>
  public partial class EpornerScraper
  {
    /// <summary>Seconds per request to www.eporner.com: the configured gap plus a little processing.</summary>
    public static double SecondsPerRequest => vrScraper.Services.ResilientHttp.GetMinInterval("www.eporner.com").TotalSeconds + 0.2;

    /// <summary>
    /// Seconds per video of the full refresh (API + page request through the host gate). Measured Dec 2026:
    /// ~59 videos/min at 0.5 s gap = ~1.0 s per video, i.e. about 1.5x <see cref="SecondsPerRequest"/>.
    /// </summary>
    public static double FullRefreshSecondsPerVideo => 1.5 * SecondsPerRequest;

    private static string DuplicateSummary(int autoMerged, int toReview) =>
      (autoMerged > 0 ? $"{autoMerged} duplicate group(s) merged automatically, " : "")
      + $"{toReview} duplicate suggestion(s) to review in Library → Duplicates";

    private string _pipelineStep = string.Empty;
    public string PipelineStep => _pipelineStep;

    public void StartScrapePipeline() => _ = StartExclusive("Scrape", RunScrapePipeline);

    /// <summary>Setting: the nightly scrape asks the status API for every video instead of using the removed-videos list.</summary>
    public const string NightlyFullStatusSyncKey = "Site:eporner.com:NightlyFullStatusSync";

    // ------------------------------------------------------------------ Scrape (incremental, nightly)

    private async Task RunScrapePipeline(CancellationToken ct)
    {
      const int steps = 5;
      var scheduled = IsScheduledScraping;
      var directory = serviceProvider.GetRequiredService<IPerformerDirectoryService>();
      var duplicates = serviceProvider.GetRequiredService<IDuplicateService>();

      // 1. Neue Videos: API-Discovery (inkl. FPS) + Seiten-Details (Tags, Soft-Tags, Darstellerinnen, Aufloesung, Bitrate)
      SetStep(1, steps, "New videos");
      await RunApiScrapeNewWithLog(0, ct, triggerHashing: false);

      // 2. Darstellerinnen: Verzeichnis woechentlich auffrischen + neue Titel abgleichen
      SetStep(2, steps, "Actress detection");
      await Mirror(() => directory.Status, directory.ImportIfDueAsync(force: false, ct));
      await directory.MatchVideosAsync(LastProcessedVideoIds, ct);

      // 3. Thumbnails der neuen Videos hashen (Dubletten-Erkennung)
      SetStep(3, steps, "Thumbnail fingerprints");
      await Mirror(() => duplicates.HashingStatus, duplicates.RunHashingAsync(ct));

      // 4. Online verschwundene Videos aufraeumen
      // Standard: Delta ueber die Liste entfernter Videos (1 Anfrage). Komplett nur nachts, wenn in den Settings gewuenscht.
      var fullStatus = scheduled && serviceProvider.GetRequiredService<ISettingService>().GetSettingValue(NightlyFullStatusSyncKey) == "true";
      SetStep(4, steps, fullStatus ? "Status sync (full)" : "Status sync");
      try
      {
        await SyncStatusViaApi(fullStatus, ct);
      }
      catch (Exception ex) when (!fullStatus && ex is not OperationCanceledException)
      {
        // Liste nicht ladbar (Netz, Format) - einmal den vollstaendigen Weg ueber die Status-API gehen
        logger.LogWarning("Status sync via removed-videos list failed ({Message}) - falling back to the full API check", ex.GetBaseException().Message);
        await SyncStatusViaApi(true, ct);
      }

      // 5. Dubletten: sichere automatisch zusammenfuehren (Setting, Standard an), den Rest zur Pruefung zaehlen
      SetStep(5, steps, "Duplicates");
      var (autoMerged, groups) = await duplicates.AutoMergeAndCount(ct);

      _pipelineStep = string.Empty;
      _scrapingStatus = $"✓ Scrape finished - {LastProcessedVideoIds.Count} new/updated videos, {DuplicateSummary(autoMerged, groups)}";
      logger.LogInformation("Scrape pipeline finished: {New} new videos, {Merged} duplicate groups auto-merged, {Groups} to review",
        LastProcessedVideoIds.Count, autoMerged, groups);
      await Task.Delay(8000, CancellationToken.None);
    }

    // ------------------------------------------------------------------ Full refresh (everything, resumable)

    private const string FrStartedKey = "Site:eporner.com:FullRefreshStartedUtc";
    private const string FrStepKey = "Site:eporner.com:FullRefreshStep";
    private const string CatalogPageKey = "Site:eporner.com:CatalogScanPage";
    private const string FrFinishedKey = "Site:eporner.com:FullRefreshFinishedUtc";
    private const int FullRefreshSteps = 7;
    /// <summary>Catalog pages are scanned until this many pages in a row contain no VR 4K video (older catalog).</summary>
    private const int CatalogEmptyPagesToStop = 100;

    public async Task<FullRefreshState> GetFullRefreshState()
    {
      var settings = serviceProvider.GetRequiredService<ISettingService>();
      DateTime? started = DateTime.TryParse(settings.GetSettingValue(FrStartedKey), null, System.Globalization.DateTimeStyles.RoundtripKind, out var s) ? s : null;
      var step = int.TryParse(settings.GetSettingValue(FrStepKey), out var st) ? st : 1;
      var catalogPage = int.TryParse(settings.GetSettingValue(CatalogPageKey), out var cp) ? cp : 0;

      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var all = context.VideoItems.WorthScraping().Where(v => v.Site == SiteName);
      var total = await all.CountAsync();
      var remaining = started == null ? total : await all.CountAsync(v => v.LastScrapedUtc == null || v.LastScrapedUtc < started);
      var unparsed = await all.CountAsync(v => !v.ParsedDetails);
      var withoutUpload = await all.CountAsync(v => v.UploadedUtc == null);
      DateTime? finished = DateTime.TryParse(settings.GetSettingValue(FrFinishedKey), null, System.Globalization.DateTimeStyles.RoundtripKind, out var f) ? f : null;
      return new FullRefreshState(started, started == null ? 0 : step, total, remaining, catalogPage, unparsed, finished, withoutUpload);
    }

    public void StartFullRefresh(bool startOver, double? stopAfterHours)
    {
      // Nur wenn dieser Start wirklich lief - sonst wuerde die Zeitgrenze einen anderen laufenden Vorgang stoppen
      if (!StartExclusive("Full refresh", ct => RunFullRefresh(startOver, ct)))
        return;
      // "Eine Weile laufen lassen": stoppt wie der Stop-Knopf, der naechste Start macht dort weiter
      if (stopAfterHours is > 0)
        _cancellationTokenSource?.CancelAfter(TimeSpan.FromHours(stopAfterHours.Value));
    }

    private async Task RunFullRefresh(bool startOver, CancellationToken ct)
    {
      var settings = serviceProvider.GetRequiredService<ISettingService>();
      var directory = serviceProvider.GetRequiredService<IPerformerDirectoryService>();
      var duplicates = serviceProvider.GetRequiredService<IDuplicateService>();

      var state = await GetFullRefreshState();
      DateTime startedUtc;
      int step;
      if (startOver || state.PausedStartedUtc == null)
      {
        startedUtc = DateTime.UtcNow;
        step = 1;
        await settings.SaveSetting(FrStartedKey, startedUtc.ToString("O"));
        await settings.SaveSetting(FrStepKey, "1");
        await settings.SaveSetting(CatalogPageKey, "0");
        logger.LogInformation("Full refresh: new run started");
      }
      else
      {
        startedUtc = state.PausedStartedUtc.Value;
        step = Math.Max(1, state.PausedStep);
        logger.LogInformation("Full refresh: continuing run from {Started:u} at step {Step}", startedUtc, step);
      }

      async Task Done(int finished)
      {
        // Schritte, die bei Stop still zurueckkehren (Hashing, Verzeichnis), duerfen nicht als fertig gelten
        ct.ThrowIfCancellationRequested();
        step = finished + 1;
        await settings.SaveSetting(FrStepKey, step.ToString());
      }

      // 1. Zuerst Tote aufraeumen - spart danach Anfragen
      if (step == 1)
      {
        SetStep(1, FullRefreshSteps, "Status sync");
        await SyncStatusViaApi(ct);
        await Done(1);
      }

      // 2. Kompletten VR-4K-Katalog abgleichen: fehlende Videos anlegen (Details folgen in Schritt 3)
      if (step == 2)
      {
        SetStep(2, FullRefreshSteps, "Catalog comparison");
        await ScanCatalog(ct);
        await Done(2);
      }

      // 3. Details aller Videos ohne Details (neu angelegte + frueher abgebrochene)
      if (step == 3)
      {
        SetStep(3, FullRefreshSteps, "Details of missing videos");
        await RunApiScrapeNewWithLog(0, ct, triggerHashing: false);
        await Done(3);
      }

      // 4. Verzeichnis neu importieren (einmal pro Lauf) + alle Titel abgleichen
      if (step == 4)
      {
        SetStep(4, FullRefreshSteps, "Actress directory");
        var (_, lastImport) = await directory.GetDirectoryInfo();
        await Mirror(() => directory.Status, directory.ImportIfDueAsync(force: lastImport == null || lastImport < startedUtc, ct));
        await Done(4);
      }

      // 5. Jedes Bestandsvideo komplett neu einlesen (lang!) - schon in diesem Lauf erneuerte werden uebersprungen
      if (step == 5)
      {
        SetStep(5, FullRefreshSteps, "Refresh all videos");
        await RefreshAllVideos(startedUtc, ct);
        await Done(5);
      }

      // 6. Fehlende Thumbnail-Fingerprints nachholen
      if (step == 6)
      {
        SetStep(6, FullRefreshSteps, "Thumbnail fingerprints");
        await Mirror(() => duplicates.HashingStatus, duplicates.RunHashingAsync(ct));
        await Done(6);
      }

      // 7. Dubletten: sichere automatisch zusammenfuehren (Setting), den Rest zaehlen
      SetStep(7, FullRefreshSteps, "Duplicates");
      var (autoMerged, groups) = await duplicates.AutoMergeAndCount(ct);

      await settings.SaveSetting(FrStartedKey, string.Empty);
      await settings.SaveSetting(FrStepKey, "1");
      await settings.SaveSetting(CatalogPageKey, "0");
      await settings.SaveSetting(FrFinishedKey, DateTime.UtcNow.ToString("O"));

      _pipelineStep = string.Empty;
      _scrapingStatus = $"✓ Full refresh finished - {DuplicateSummary(autoMerged, groups)}";
      logger.LogInformation("Full refresh finished (started {Started:u}), {Merged} duplicate groups auto-merged, {Groups} to review", startedUtc, autoMerged, groups);
      await Task.Delay(8000, CancellationToken.None);
    }

    /// <summary>
    /// Walks the whole API catalog (newest first, 1000 per page) and inserts every VR 4K video that is not in the DB yet
    /// (without details). The page is saved after each page, so a stopped scan continues there. Stops when
    /// <see cref="CatalogEmptyPagesToStop"/> pages in a row contain no VR 4K (older than VR 4K exists).
    /// </summary>
    private async Task ScanCatalog(CancellationToken ct)
    {
      var settings = serviceProvider.GetRequiredService<ISettingService>();
      var minDurationSeconds = int.TryParse(settings.GetSettingValue($"Site:{SiteName}:MinDuration"), out var md) ? md : 0;
      var savedPage = int.TryParse(settings.GetSettingValue(CatalogPageKey), out var sp) ? sp : 0;
      // Neue Uploads schieben den Katalog nach hinten - 2 Seiten Ueberlappung, Doppelte erkennt der Abgleich
      var page = Math.Max(1, savedPage - 1);

      HashSet<string> knownNumeric, knownHash;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        // Alle Videos inkl. ausgeblendeter/entfernter/gemergter: was es gibt, wird nie doppelt angelegt
        var known = await context.VideoItems.AsNoTracking().Where(v => v.Site == SiteName)
          .Select(v => new { v.SiteVideoId, v.Link }).ToListAsync(ct);
        knownNumeric = known.Select(k => k.SiteVideoId).ToHashSet();
        knownHash = known.Select(k => EpornerApiClient.ExtractVideoId(k.Link)).Where(h => h != null).Select(h => h!).ToHashSet();
      }

      int totalPages = int.MaxValue, emptyPagesInRow = 0, vr4k = 0, added = 0;
      var startTime = DateTime.UtcNow;
      var startPage = page;
      while (page <= totalPages && emptyPagesInRow < CatalogEmptyPagesToStop)
      {
        ct.ThrowIfCancellationRequested();
        var result = await Api.SearchAsync("all", page, 1000, "latest", null, ApiFields, ct);
        totalPages = result.TotalPages;

        var pageVr = result.Videos.Where(v => v.IsVr4K && (minDurationSeconds <= 0 || v.LengthSec >= minDurationSeconds)).ToList();
        emptyPagesInRow = pageVr.Count == 0 ? emptyPagesInRow + 1 : 0;
        vr4k += pageVr.Count;

        var newOnPage = new List<DbVideoItem>();
        foreach (var api in pageVr)
        {
          var numericId = EpornerApiClient.ExtractNumericId(api.DefaultThumb?.Src);
          if (numericId == null || knownNumeric.Contains(numericId) || knownHash.Contains(api.Id))
            continue;
          newOnPage.Add(new DbVideoItem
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
          });
          knownNumeric.Add(numericId);
          knownHash.Add(api.Id);
        }

        if (newOnPage.Count > 0)
        {
          using var scope = serviceProvider.CreateScope();
          var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
          context.VideoItems.AddRange(newOnPage);
          await context.SaveChangesAsync(ct);
          added += newOnPage.Count;
        }
        await settings.SaveSetting(CatalogPageKey, page.ToString());

        var done = page - startPage + 1;
        var perPage = (DateTime.UtcNow - startTime).TotalSeconds / done;
        _scrapingStatus = $"Catalog: page {page:N0} of max. {Math.Min(totalPages, 4000):N0} - {vr4k:N0} VR 4K seen, {added:N0} missing added" +
                          $" (~{FormatDuration(TimeSpan.FromSeconds(perPage * Math.Max(0, CatalogEmptyPagesToStop - emptyPagesInRow)))} until the end once no VR 4K appears)";
        page++;
      }

      logger.LogInformation("Catalog comparison finished at page {Page}: {Vr} VR 4K seen, {Added} missing videos added", page - 1, vr4k, added);
      if (added > 0)
        await vs.ReloadVideos();
    }

    /// <summary>
    /// Per video: API (fps, gone-check) + video page (categories, soft tags, actresses, views, rating, title,
    /// resolution, bitrate) + title enrichment. Oldest refresh first, so a stopped run continues where it ended.
    /// </summary>
    /// <summary>
    /// Fehlgeschlagenes Video ans Ende der Reihenfolge schieben (knapp vor den Laufstart): es wird beim Fortsetzen
    /// erneut versucht, aber erst nach allen anderen - sonst blockieren immer dieselben kaputten Videos jeden Neustart.
    /// </summary>
    private async Task DeferFailedVideo(long id, DateTime runStartedUtc)
    {
      try
      {
        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var deferred = runStartedUtc.AddSeconds(-1);
        await context.VideoItems.Where(v => v.Id == id).ExecuteUpdateAsync(s => s.SetProperty(v => v.LastScrapedUtc, deferred));
      }
      catch (Exception ex)
      {
        logger.LogDebug(ex, "Could not defer video {Id}", id);
      }
    }

    private async Task RefreshAllVideos(DateTime runStartedUtc, CancellationToken ct)
    {
      List<(long Id, string? Link)> videos;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        videos = (await context.VideoItems.AsNoTracking().WorthScraping()
            .Where(v => v.Site == SiteName && v.ParsedDetails)
            .Where(v => v.LastScrapedUtc == null || v.LastScrapedUtc < runStartedUtc)
            .OrderBy(v => v.LastScrapedUtc)
            .Select(v => new { v.Id, v.Link })
            .ToListAsync(ct))
          .Select(v => (v.Id, v.Link)).ToList();
      }

      var titleNormService = await GetTitleNormServiceIfEnabled();
      var startTime = DateTime.UtcNow;
      int success = 0, gone = 0, errors = 0, consecutiveErrors = 0;

      for (var i = 0; i < videos.Count; i++)
      {
        ct.ThrowIfCancellationRequested();
        var (id, link) = videos[i];
        var elapsed = DateTime.UtcNow - startTime;
        var eta = TimeSpan.FromSeconds((videos.Count - (i + 1)) * (elapsed.TotalSeconds / (i + 1)));
        _scrapingStatus = $"Refreshing: {i + 1} / {videos.Count} ({(i + 1) * 100.0 / videos.Count:F1}%) - ETA: {FormatDuration(eta)} | Errors: {errors}, Gone: {gone}, Success: {success}";

        try
        {
          var hash = EpornerApiClient.ExtractVideoId(link);
          var api = hash != null ? await Api.GetVideoAsync(hash, "quality", ct) : null;
          if (hash != null && api == null)
          {
            // Laut API weg - der naechste Status-Sync prueft gegen und raeumt auf
            gone++;
            await vs.UpdateVideoErrorCount(id);
            continue;
          }

          using var itemScope = serviceProvider.CreateScope();
          var itemContext = itemScope.ServiceProvider.GetRequiredService<VrScraperContext>();
          var video = await itemContext.VideoItems.FindAsync([id], ct);
          if (video == null) continue;

          _currentVideoThumbnail = video.Thumbnail;
          _currentVideoTitle = video.Title;
          if (api?.Quality?.Fps > 0)
            video.Fps = api.Quality.Fps;
          if (api?.AddedUtc is { } uploaded)
            video.UploadedUtc = uploaded; // die Seite liefert es ebenfalls (JSON-LD), API als Absicherung

          await ParseDetails(video, itemContext, ct); // speichert auch FPS (gleicher Context)
          if (titleNormService != null)
            await titleNormService.EnrichSingleVideo(id, ct);

          success++;
          consecutiveErrors = 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (VideoNotFoundException)
        {
          gone++;
          await vs.UpdateVideoErrorCount(id);
        }
        catch (Exception ex)
        {
          errors++;
          consecutiveErrors++;
          logger.LogWarning("Full refresh: video {Id} failed ({Message})", id, ex.GetBaseException().Message);
          await DeferFailedVideo(id, runStartedUtc);
          if (consecutiveErrors >= MaxConsecutiveErrors)
            throw new ScrapeBlockedException($"{consecutiveErrors} errors in a row (blocked?) - stopped at {i + 1}/{videos.Count}, start again later to continue");
          // Bei Fehlern zusaetzlich bremsen - die normale Taktung macht die zentrale Bremse pro Host
          await Task.Delay(TimeSpan.FromSeconds(Math.Min(120, 5 * Math.Pow(2, consecutiveErrors))), ct);
        }
      }

      logger.LogInformation("Full refresh of videos finished: {Success} ok, {Gone} gone, {Errors} errors, duration {Duration}",
        success, gone, errors, FormatDuration(DateTime.UtcNow - startTime));
      await vs.ReloadVideos();
    }

    // ------------------------------------------------------------------ helpers

    private void SetStep(int step, int total, string name)
    {
      _pipelineStep = $"Step {step}/{total}: {name}";
      _scrapingStatus = $"{name}...";
      logger.LogInformation("Pipeline {Step}", _pipelineStep);
    }

    /// <summary>Shows the status of a step that runs in another service while awaiting it.</summary>
    private async Task Mirror(Func<string> status, Task work)
    {
      while (!work.IsCompleted)
      {
        var s = status();
        if (!string.IsNullOrEmpty(s)) _scrapingStatus = s;
        await Task.WhenAny(work, Task.Delay(1000));
      }
      await work; // Exceptions weiterreichen
    }
  }

  /// <summary>Progress of the full refresh. PausedStartedUtc is null when no run is open.</summary>
  public record FullRefreshState(DateTime? PausedStartedUtc, int PausedStep, int VideosTotal, int VideosRemaining, int CatalogPage, int UnparsedVideos,
    DateTime? LastFinishedUtc = null, int VideosWithoutUploadDate = 0)
  {
    /// <summary>
    /// Home page recommendation: a paused run, or never completed and the library still lacks the data a full refresh
    /// fills (empty library, or many videos without upload date - e.g. after updating from v1.2.x).
    /// </summary>
    public bool Recommended => PausedStartedUtc != null
      || (LastFinishedUtc == null && (VideosTotal == 0 || VideosWithoutUploadDate > VideosTotal / 10));
  }
}
