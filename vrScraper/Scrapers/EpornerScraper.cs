using HtmlAgilityPack;
using Newtonsoft.Json;
using RestSharp;
using vrScraper.DB;
using vrScraper.DB.Models;
using vrScraper.Services;
using vrScraper.Services.Interfaces;
using vrScraper.Scrapers.Interfaces;
using vrScraper.Scrapers.ParsingModels;
using vrScraper.Normalization.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using System.Globalization;
using System.Threading;

namespace vrScraper.Scrapers
{
  public partial class EpornerScraper(ILogger<EpornerScraper> logger, IServiceProvider serviceProvider, IVideoService vs, ITagNormalizationService tagNorm) : IEpornerScraper
  {
    public string SiteName => "eporner.com";
    public string DisplayName => "Eporner";
    public bool IsExperimental => false;

    public Dictionary<string, string> GetProxyHeaders() => new()
    {
      { "Referer", "https://www.eporner.com/" },
      { "Origin", "https://www.eporner.com" }
    };

    public bool ScrapingInProgress => this._scrapingInprogress;

    public string ScrapingStatus => this._scrapingStatus;

    // Current video being processed (for UI feedback)
    public string? CurrentVideoThumbnail => this._currentVideoThumbnail;
    public string? CurrentVideoTitle => this._currentVideoTitle;

    // Scraping Options
    public bool IsScheduledScraping { get; set; } = false;

    public bool SupportsRescrape => true;
    public bool SupportsDeadThumbnailCheck => true;
    public bool SupportsDeleteErrors => true;
    public Task StartRescrape() { StartReparseInformations(); return Task.CompletedTask; }
    public Task StartDeadThumbnailCheck() { StartRemoveByDeadPicture(); return Task.CompletedTask; }
    public Task StartDeleteErrors() { StartDeleteErrorItems(); return Task.CompletedTask; }

    private bool _scrapingInprogress = false;
    private string _scrapingStatus = string.Empty;
    private string? _currentVideoThumbnail = null;
    private string? _currentVideoTitleValue = null;

    /// <summary>
    /// Title of the video in work. Setting it (always right after the thumbnail) also records the video for the
    /// progress strip - the UI polls every 2 s and would otherwise skip most videos at high speed.
    /// </summary>
    private string? _currentVideoTitle
    {
      get => _currentVideoTitleValue;
      set
      {
        _currentVideoTitleValue = value;
        if (value == null || string.IsNullOrEmpty(_currentVideoThumbnail)) return;
        lock (_recentVideos)
        {
          _recentVideos.Enqueue(new RecentVideo(_currentVideoThumbnail, value));
          while (_recentVideos.Count > RecentVideosMax) _recentVideos.Dequeue();
        }
      }
    }

    private const int RecentVideosMax = 8;
    private readonly Queue<RecentVideo> _recentVideos = new();

    /// <summary>Last processed videos, newest last (for the progress strip on the home page).</summary>
    public IReadOnlyList<RecentVideo> RecentVideos
    {
      get { lock (_recentVideos) return _recentVideos.ToList(); }
    }
    private static readonly string[] separator = ["\r\n", "\r", "\n"];
    private CancellationTokenSource? _cancellationTokenSource;

    public void Initialize()
    {
      logger.LogInformation("EpornerScraper initialized.");
    }

    public void StopScraping()
    {
      if (_cancellationTokenSource != null)
      {
        logger.LogInformation("Stopping scraping process...");
        _cancellationTokenSource.Cancel();
        _scrapingStatus = "Stopping...";
      }
    }

    private void InitializeNewScraping()
    {
      if (_cancellationTokenSource != null)
      {
        _cancellationTokenSource.Dispose();
      }
      _cancellationTokenSource = new CancellationTokenSource();
      lock (_recentVideos) _recentVideos.Clear();
    }

    public void StartScraping(int start, int count)
    {
      logger.LogInformation("StartScraping called with start={Start}, count={Count}", start, count);

      if (this._scrapingInprogress)
      {
        logger.LogWarning("Scraping already in progress, ignoring request");
        return;
      }

      this._scrapingInprogress = true;
      InitializeNewScraping();
      logger.LogInformation("Starting scraping process");

      Task.Run(async () =>
      {
        var scrapeLogService = serviceProvider.GetRequiredService<IScrapeLogService>();
        DbScrapeLog? log = null;
        ScrapeResult? result = null;

        async Task FinishLog(string status)
        {
          if (log == null) return;
          try
          {
            await scrapeLogService.FinishLog(log.Id, result?.Pages ?? 0, result?.NewVideos ?? 0, result?.Duplicates ?? 0, result?.Errors ?? 0, status);
          }
          catch (Exception ex)
          {
            logger.LogError(ex, "Could not finish scrape log {Id}", log.Id);
          }
        }

        try
        {
          log = await scrapeLogService.StartLog(SiteName, IsScheduledScraping ? "Scheduled" : "Manual");
          logger.LogInformation("Starting ScrapeEporner task");
          result = await this.ScrapeEporner("https://www.eporner.com/cat/vr-porn", start, count, _cancellationTokenSource!.Token);
          logger.LogInformation("ScrapeEporner task completed");
          await FinishLog("Completed");
        }
        catch (OperationCanceledException)
        {
          logger.LogInformation("Scraping process was cancelled");
          await FinishLog("Cancelled");
        }
        catch (ScrapeBlockedException ex)
        {
          logger.LogError("Scraping aborted, site seems to block or rate-limit us: {Message}", ex.Message);
          await FinishLog("Blocked");
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "Error during scraping process");
          await FinishLog("Error");
        }
        finally
        {
          this._scrapingInprogress = false;
          this._scrapingStatus = string.Empty;
          this._currentVideoThumbnail = null;
          this._currentVideoTitle = null;

          // Reload VideoService cache after scraping
          await vs.ReloadVideos();

          logger.LogInformation("Scraping process finished");
          StartHashingOfNewVideos();
        }
      });
    }

    public void StartRemoveByDeadPicture()
    {
      if (this._scrapingInprogress) return;

      this._scrapingInprogress = true;
      InitializeNewScraping();
      logger.LogInformation("Starting dead thumbnail check");

      Task.Run(async () =>
      {
        try
        {
          logger.LogInformation("Starting RemoveDeadByPicture task");
          await this.RemoveDeadByPicture(_cancellationTokenSource!.Token);
          logger.LogInformation("RemoveDeadByPicture task completed");
        }
        catch (OperationCanceledException)
        {
          logger.LogInformation("Dead thumbnail check was cancelled");
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "Error during dead thumbnail check");
        }
        finally
        {
          this._scrapingInprogress = false;
          this._scrapingStatus = string.Empty;
          this._currentVideoThumbnail = null;
          this._currentVideoTitle = null;
          
          // Reload VideoService cache after removing dead thumbnails
          await vs.ReloadVideos();
          
          logger.LogInformation("Dead thumbnail check finished");
        }
      });
    }

    public void StartDeleteErrorItems()
    {
      if (this._scrapingInprogress) return;

      this._scrapingInprogress = true;
      InitializeNewScraping();
      logger.LogInformation("Starting error items deletion");

      Task.Run(async () =>
      {
        try
        {
          logger.LogInformation("Starting DeleteErrorItems task");
          await this.DeleteErrorItems(_cancellationTokenSource!.Token);
          logger.LogInformation("DeleteErrorItems task completed");
        }
        catch (OperationCanceledException)
        {
          logger.LogInformation("Error items deletion was cancelled");
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "Error during error items deletion");
        }
        finally
        {
          this._scrapingInprogress = false;
          this._scrapingStatus = string.Empty;
          this._currentVideoThumbnail = null;
          this._currentVideoTitle = null;
          
          // Reload VideoService cache after deleting error items
          await vs.ReloadVideos();
          
          logger.LogInformation("Error items deletion finished");
        }
      });
    }

    public void StartReparseInformations()
    {
      logger.LogInformation("StartReparseInformations called");

      if (this._scrapingInprogress)
      {
        logger.LogWarning("Reparse already in progress, ignoring request");
        return;
      }

      this._scrapingInprogress = true;
      InitializeNewScraping();
      logger.LogInformation("Starting reparse process");

      Task.Run(async () =>
      {
        try
        {
          logger.LogInformation("Starting ReparseInformations task");
          await this.ReparseInformations(_cancellationTokenSource!.Token);
          logger.LogInformation("ReparseInformations task completed");
        }
        catch (OperationCanceledException)
        {
          logger.LogInformation("Reparse process was cancelled");
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "Error during reparse process");
        }
        finally
        {
          this._scrapingInprogress = false;
          this._scrapingStatus = string.Empty;
          this._currentVideoThumbnail = null;
          this._currentVideoTitle = null;
          
          // Reload VideoService cache after reparsing
          await vs.ReloadVideos();
          
          logger.LogInformation("Reparse process finished");
        }
      });
    }

    private async Task<ScrapeResult> ScrapeEporner(string url, int startIndex, int pages = 10, CancellationToken cancellationToken = default)
    {
      logger.LogInformation("ScrapeEporner started with url={Url}, startIndex={StartIndex}, pages={Pages}", url, startIndex, pages);

      var totalList = new List<VideoItem>();
      var newInsertions = new List<DbVideoItem>();

      var rnd = new Random();
      var index = startIndex;

      while (!cancellationToken.IsCancellationRequested)
      {
        this._scrapingStatus = $"Total items found : {totalList.Count} -  Processing page {index} ...";
        logger.LogInformation(this._scrapingStatus);

        // Erste Seite muss Treffer liefern - sonst sind wir gesperrt oder das Layout hat sich geaendert
        var foundPageItems = await ScrapeSinglePage($"{url}/{index}/", isFirstPage: index == startIndex, cancellationToken);

        if (foundPageItems.Count > 0)
        {
          totalList.AddRange(foundPageItems);
          totalList = totalList.DistinctBy(a => a.VideoId).ToList();
          index++;
        }
        else
        {
          logger.LogInformation($"NO more results on page {index}. Giving up");
          break;
        }

        if (pages != -1 && index >= startIndex + pages)
        {
          logger.LogInformation($"Limit of pages ({pages}) reached. Stopping.");
          break;
        }

        await Task.Delay(rnd.Next(500, 1000), cancellationToken);
      }

      cancellationToken.ThrowIfCancellationRequested();

      totalList = totalList.Where(v => v.IsVr == true && v.Quality.Contains("4K")).ToList();

      // Filter by per-site minimum duration setting
      var settingService = serviceProvider.GetRequiredService<ISettingService>();
      var minDurationSetting = await settingService.GetSetting($"Site:{SiteName}:MinDuration");
      var minDurationSeconds = 0;
      if (minDurationSetting != null && int.TryParse(minDurationSetting.Value, out int parsedMin))
      {
        minDurationSeconds = parsedMin;
      }
      if (minDurationSeconds > 0)
      {
        totalList = totalList.Where(v => v.Duration == null || v.Duration.Value.TotalSeconds >= minDurationSeconds).ToList();
        logger.LogInformation($"After min-duration filter ({minDurationSeconds}s): {totalList.Count} videos remain.");
      }

      var errorCount = 0;

      try
      {
        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var site = "eporner.com";

        totalList = totalList.DistinctBy(a => a.VideoId).ToList();

        foreach (var item in totalList)
        {
          cancellationToken.ThrowIfCancellationRequested();

          var existingVideo = context.VideoItems.FirstOrDefault(a => a.Site == site && a.SiteVideoId == item.VideoId);
          if (existingVideo != null)
          {
            continue;
          }

          var dbVideoItem = new DB.Models.DbVideoItem()
          {
            //ID --> GENERATED
            Site = "eporner.com",
            SiteVideoId = item.VideoId,
            DataVp = item.DataVp,
            Duration = item.Duration ?? TimeSpan.FromSeconds(0),
            IsVr = item.IsVr,
            Link = item.Link,
            Quality = item.Quality,
            SiteRating = item.Rating,
            Thumbnail = item.Thumbnail,
            Title = item.Title ?? string.Empty,
            Uploader = item.Uploader,
            Views = item.Views,
            ParsedDetails = false,
            AddedUTC = DateTime.UtcNow
          };

          context.VideoItems.Add(dbVideoItem);
          newInsertions.Add(dbVideoItem);
        }

        await context.SaveChangesAsync(cancellationToken);

        logger.LogInformation($"{newInsertions.Count} new videos found and added to database");

        // Check if auto-enrich is enabled for this site
        var autoEnrichSetting = await settingService.GetSetting($"Site:{SiteName}:AutoEnrichEnabled");
        var autoEnrich = autoEnrichSetting == null || autoEnrichSetting.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
        ITitleNormalizationService? titleNormService = autoEnrich
          ? serviceProvider.GetRequiredService<ITitleNormalizationService>()
          : null;

        logger.LogInformation($"Parsing details (tags and artists) of {newInsertions.Count} new videos...this will take a while");

        // Etwas zuegiger als der Rescrape (neue Videos sind meist nur eine Handvoll), aber mit Backoff
        var throttle = new AdaptiveThrottle(logger, errorBackoffOnly: true);

        for (var i = 0; i < newInsertions.Count; i++)
        {
          cancellationToken.ThrowIfCancellationRequested();
          this._scrapingStatus = $"Parse Details: {i + 1} / {newInsertions.Count}";
          this._currentVideoThumbnail = newInsertions[i].Thumbnail;
          this._currentVideoTitle = newInsertions[i].Title;
          logger.LogInformation(this._scrapingStatus);

          try
          {
            // Eigener Context pro Video: ein Fehlschlag hinterlaesst keinen inkonsistenten Tracker-Zustand
            using var itemScope = serviceProvider.CreateScope();
            var itemContext = itemScope.ServiceProvider.GetRequiredService<VrScraperContext>();
            var itemVideo = await itemContext.VideoItems.FindAsync([newInsertions[i].Id], cancellationToken)
                            ?? throw new InvalidOperationException($"Video {newInsertions[i].Id} vanished");
            await ParseDetails(itemVideo, itemContext, cancellationToken);
            throttle.RegisterSuccess();

            // Auto-enrich: normalize title + detect stars/tags
            if (titleNormService != null)
              await titleNormService.EnrichSingleVideo(newInsertions[i].Id, cancellationToken);
          }
          catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
          {
            throw;
          }
          catch (Exception ex)
          {
            errorCount++;
            if (ex is VideoNotFoundException)
              logger.LogWarning("Video {Id} '{Title}' is already gone (404 or removal notice)", newInsertions[i].Id, newInsertions[i].Title);
            else
            {
              logger.LogError(ex, "Error parsing details for VideoItem {Id}: {Title}. Skipping this video.",
                newInsertions[i].Id, newInsertions[i].Title);
              throttle.RegisterError();
            }

            // Increase error count for this video in DB and memory (not for blocks/rate limits)
            if (ex is not ScrapeBlockedException)
              await vs.UpdateVideoErrorCount(newInsertions[i].Id);

            if (throttle.ConsecutiveErrors >= MaxConsecutiveErrors)
              throw new ScrapeBlockedException($"{throttle.ConsecutiveErrors} consecutive errors while parsing details - aborting");
          }

          if (i < newInsertions.Count - 1)
            await throttle.WaitAsync(cancellationToken);
        }

        logger.LogInformation($"Scraping complete! Hf");
      }
      catch (Exception ex)
      {
        logger.LogError(ex, "Error while scraping.");
        throw;
      }

      var pagesScraped = index - startIndex;
      var duplicates = totalList.Count - newInsertions.Count;
      return new ScrapeResult(pagesScraped, newInsertions.Count, duplicates, errorCount);
    }

    private const int MaxConsecutiveErrors = 8;

    private static readonly HttpClient PageClient = CreatePageClient();

    private static HttpClient CreatePageClient()
    {
      var client = new HttpClient(ResilientHttp.CreateHandler())
      {
        Timeout = TimeSpan.FromSeconds(30)
      };
      client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
      client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
      client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.5");
      return client;
    }

    /// <summary>
    /// Loads a page and classifies the response: 404/410 -> VideoNotFoundException,
    /// any other non-success status or network error -> ScrapeBlockedException.
    /// </summary>
    private static async Task<HtmlDocument> LoadPageAsync(string url, CancellationToken cancellationToken)
    {
      HttpResponseMessage response;
      try
      {
        response = await PageClient.GetAsync(url, cancellationToken);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
      {
        throw new ScrapeBlockedException($"Request failed for {url}: {ex.GetBaseException().Message}");
      }

      using (response)
      {
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
          throw new VideoNotFoundException(url, (int)response.StatusCode);

        if (!response.IsSuccessStatusCode)
          throw new ScrapeBlockedException($"HTTP {(int)response.StatusCode} for {url}");

        var html = await response.Content.ReadAsStringAsync(cancellationToken);

        // Geloeschte Videos (z. B. Copyright) liefern HTTP 200 mit Hinweis statt Player:
        // <div id="movieplayer-left" class="hdpnotfound"> ... "Video has been deleted"
        if (html.Contains("class=\"hdpnotfound\"", StringComparison.Ordinal))
          throw new VideoNotFoundException(url, 200); // 200 = Hinweisseite statt 404

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc;
      }
    }

    private async Task<List<VideoItem>> ScrapeSinglePage(string url, bool isFirstPage, CancellationToken cancellationToken)
    {
      HtmlDocument doc;
      try
      {
        doc = await LoadPageAsync(url, cancellationToken);
      }
      catch (VideoNotFoundException) when (!isFirstPage)
      {
        // Hinter der letzten Seite liefert Eporner 404 - regulaeres Ende
        return [];
      }
      catch (VideoNotFoundException ex)
      {
        throw new ScrapeBlockedException($"First listing page returned HTTP {ex.StatusCode}: {url}");
      }

      var nodes = doc.DocumentNode.SelectNodes("//div[@class='mb hdy']");
      if (nodes == null && isFirstPage)
        throw new ScrapeBlockedException($"First listing page contains no videos (blocked or layout changed): {url}");

      return ParseVideoItems(nodes, "https://www.eporner.com");
    }

    public async Task<(VideoPlayerSettings PlayerSettings, List<string> CategoryTags, List<string> SoftTags, List<string> Stars, AdditionalVideoDetails VideoDetails)> GetDetails(DbVideoItem item, CancellationToken cancellationToken = default)
    {
      if (string.IsNullOrEmpty(item.Link))
        throw new ScrapeBlockedException($"Video {item.Id} has no link");

      var doc = await LoadPageAsync(item.Link, cancellationToken);

      // Nur eine echte Videoseite darf weiterverarbeitet werden - sonst wuerden Sperr-/Challenge-Seiten
      // als "Video ohne Tags/Stars" interpretiert und vorhandene Daten ueberschrieben
      if (!doc.ParsedText.Contains("EP.video.player.") && !doc.ParsedText.Contains("VideoObject"))
        throw new ScrapeBlockedException($"Unexpected page content for video {item.Id} (no player data): {item.Link}");

      var lines = doc.ParsedText.Split(separator, StringSplitOptions.None).ToList(); ;
      var videoInfos = lines.Where(a => a.StartsWith("EP.video.player.")).ToList();
      var settings = ParseVideoPlayerSettings(videoInfos);

      var categories = doc.DocumentNode.SelectNodes("//li[contains(@class, 'vit-category')]");
      var vitTag = doc.DocumentNode.SelectNodes("//li[contains(@class, 'vit-tag')]");
      var jsonNodes = doc.DocumentNode.SelectNodes("//script[@type='application/ld+json']");

      var videoDetails = new AdditionalVideoDetails();

      if (jsonNodes != null)
      {
        foreach (var node in jsonNodes)
        {
          try
          {
            // JSON parsen
            // Manche Seiten haben rohe Zeilenumbrueche/Tabs in Strings (z. B. Beschreibung) - in JSON ungueltig,
            // als Leerzeichen ist es ausserhalb wie innerhalb von Strings unschaedlich
            var json = node.InnerText.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            var jsonObject = JsonDocument.Parse(json);

            // Prüfen, ob @type = "VideoObject" existiert
            if (jsonObject.RootElement.TryGetProperty("@type", out var typeProperty) && typeProperty.GetString() == "VideoObject")
            {
              jsonObject.RootElement.TryGetProperty("name", out var nameCandidate);
              videoDetails.Name = nameCandidate.GetString();

              jsonObject.RootElement.TryGetProperty("bitrate", out var bitrateCandidate);
              videoDetails.Bitrate = bitrateCandidate.GetString();

              jsonObject.RootElement.TryGetProperty("width", out var widthCandidate);
              videoDetails.Width = Convert.ToUInt16(widthCandidate.GetString());

              jsonObject.RootElement.TryGetProperty("height", out var heightCandidate);
              videoDetails.Height = Convert.ToUInt16(heightCandidate.GetString());

              jsonObject.RootElement.TryGetProperty("description", out var descriptionCandidate);
              videoDetails.Description = descriptionCandidate.GetString();

              jsonObject.RootElement.TryGetProperty("uploadDate", out var uploadDateCandidate);

              if (uploadDateCandidate.GetString() != null)
                videoDetails.UploadDate = DateTime.ParseExact(uploadDateCandidate.GetString()!, "yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

              // Extract views from interactionStatistic
              if (jsonObject.RootElement.TryGetProperty("interactionStatistic", out var interactionProp)
                  && interactionProp.TryGetProperty("userInteractionCount", out var viewCount))
              {
                if (long.TryParse(viewCount.ToString(), out var views))
                  videoDetails.Views = views;
              }

              // Extract rating from aggregateRating, normalized to 0-1
              if (jsonObject.RootElement.TryGetProperty("aggregateRating", out var ratingProp)
                  && ratingProp.TryGetProperty("ratingValue", out var ratingVal))
              {
                if (double.TryParse(ratingVal.ToString(), out var rating))
                {
                  double bestRating = 100;
                  if (ratingProp.TryGetProperty("bestRating", out var bestRatingVal)
                      && double.TryParse(bestRatingVal.ToString(), out var best) && best > 0)
                  {
                    bestRating = best;
                  }
                  videoDetails.Rating = rating / bestRating;
                }
                if (ratingProp.TryGetProperty("ratingCount", out var countVal)
                    && int.TryParse(countVal.ToString(), out var ratingCount) && ratingCount >= 0)
                {
                  videoDetails.RatingCount = ratingCount;
                  if (ratingCount == 0)
                    videoDetails.Rating = null; // ohne Stimmen ist "0 %" keine Bewertung
                }
              }

              // Extract actors from JSON-LD (most reliable source for stars)
              if (jsonObject.RootElement.TryGetProperty("actor", out var actorProp) && actorProp.ValueKind == System.Text.Json.JsonValueKind.Array)
              {
                foreach (var actor in actorProp.EnumerateArray())
                {
                  if (actor.TryGetProperty("name", out var actorName) && actorName.GetString() is string name && !string.IsNullOrWhiteSpace(name))
                  {
                    videoDetails.Actors.Add(name);
                  }
                }
              }
            }
          }
          catch (System.Text.Json.JsonException ex)
          {
            logger.LogWarning(ex, "Failed to parse JSON-LD node for video {VideoId}", item.SiteVideoId);
            continue;
          }
        }
      }

      // Uploader: <li class="vit-uploader"><a href="/profile/jumm9/" title="Uploader">jumm9</a></li>
      var uploaderNode = doc.DocumentNode.SelectSingleNode("//li[contains(@class,'vit-uploader')]/a");
      var uploaderName = HtmlEntity.DeEntitize(uploaderNode?.InnerText ?? string.Empty).Trim();
      if (uploaderName.Length > 0)
        videoDetails.Uploader = uploaderName;

      var stars = new List<string>();
      var categoryTags = new List<string>();
      var softTags = new List<string>();

      // Stars: prefer JSON-LD actor array, fallback to /pornstar/ links in HTML
      if (videoDetails.Actors.Count > 0)
      {
        stars.AddRange(videoDetails.Actors);
      }
      else
      {
        // Fallback: /pornstar/ links inside video info area only
        var pornstarLinks = doc.DocumentNode.SelectNodes(
          "//a[starts-with(@href, '/pornstar/') and not(starts-with(@href, '/pornstar-list'))]");
        if (pornstarLinks != null)
        {
          foreach (var link in pornstarLinks)
          {
            var name = link.InnerText?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length <= 2) continue;

            // Skip nav menu entries: they are inside #listcatsmallstars or are generic labels
            var parent = link.ParentNode;
            var isNavMenu = false;
            while (parent != null)
            {
              var id = parent.GetAttributeValue("id", "");
              if (id.Contains("listcat") || id.Contains("nav") || id == "header" || id == "footer")
              {
                isNavMenu = true;
                break;
              }
              parent = parent.ParentNode;
            }
            if (!isNavMenu)
              stars.Add(name);
          }
        }
      }

      if (categories != null)
      {
        foreach (var t in categories)
        {
          categoryTags.Add(t.InnerText);
        }
      }

      if (vitTag != null)
      {
        foreach (var t in vitTag)
        {
          softTags.Add(t.InnerText);
        }
      }

      return (settings, categoryTags, softTags, stars, videoDetails);
    }

    public async Task<Quality?> GetBestVideoQuality(DbVideoItem item, VideoPlayerSettings settings)
    {
      if (settings == null || settings.Hash == null) return null;

      var b36Hash = ConvertToBase36(settings.Hash);
      var vidId = settings.Vid;

      var url = $"https://www.eporner.com/xhr/video/{Uri.EscapeDataString(vidId ?? "")}?hash={Uri.EscapeDataString(b36Hash)}&domain=www.eporner.com";
      using var request = new HttpRequestMessage(HttpMethod.Get, url);
      request.Headers.Accept.Clear();
      request.Headers.Accept.ParseAdd("application/json, text/javascript, */*; q=0.01");
      using var response = await PageClient.SendAsync(request);
      var content = response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync() : null;
      if (!string.IsNullOrEmpty(content))
      {
        var videoResponse = JsonConvert.DeserializeObject<VideoItemDetails>(content);

        if (videoResponse == null)
          return null;

        return videoResponse.Sources.Mp4.HighestQuality;
      }
      else
      {
        return null;
      }
    }

    public async Task<VideoSource?> GetSource(DbVideoItem video, VrScraperContext context)
    {
      Quality? quality;
      try
      {
        var (PlayerSettings, _, _, _, _) = await this.GetDetails(video);
        quality = await this.GetBestVideoQuality(video, PlayerSettings);
      }
      catch (VideoNotFoundException)
      {
        // Video ist weg - zaehlt als Fehler (s. u.)
        quality = null;
      }
      catch (ScrapeBlockedException ex)
      {
        // Temporaer/unklar - Video nicht als fehlerhaft markieren
        logger.LogWarning("Could not resolve source for video {Id}: {Message}", video.Id, ex.Message);
        return null;
      }

      if (quality == null)
      {
        var dbItem = await context.VideoItems.Where(v => v.Id == video.Id).FirstAsync();

        if (dbItem.ErrorCount == null)
        {
          dbItem.ErrorCount = 1;
        }
        else
        {
          dbItem.ErrorCount++;
        }

        await context.SaveChangesAsync();
        video.ErrorCount = dbItem.ErrorCount;

        return null;
      }

      var source = new VideoSource
      {
        Default = quality.Default,
        Resolution = quality.Resolution,
        Src = quality.Src,
        LabelShort = quality.LabelShort,
        Type = quality.Type
      };

      await context.SaveChangesAsync();

      return source;
    }

    public async Task ParseDetails(DbVideoItem video, VrScraperContext context, CancellationToken cancellationToken = default)
    {
      // Seite zuerst laden und pruefen: wirft bei 404/Sperre, BEVOR irgendetwas geloescht wird
      var (PlayerSettings, CategoryTags, SoftTags, Stars, VideoDetails) = await this.GetDetails(video, cancellationToken);

      // Loeschen + Neuanlage atomar: schlaegt etwas fehl, bleiben die alten Verknuepfungen erhalten
      await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
      try
      {
        await ApplyDetails(video, context, CategoryTags, SoftTags, Stars, VideoDetails, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
      }
      catch
      {
        await transaction.RollbackAsync(CancellationToken.None);
        DiscardPendingChanges(context);
        throw;
      }
    }

    // Verwirft nicht gespeicherte Aenderungen, damit ein geteilter Context (Scrape-Lauf)
    // halb angelegte Stars/Tags nicht beim naechsten Video mitspeichert.
    private static void DiscardPendingChanges(VrScraperContext context)
    {
      foreach (var entry in context.ChangeTracker.Entries().ToList())
      {
        switch (entry.State)
        {
          case EntityState.Added:
            entry.State = EntityState.Detached;
            break;
          case EntityState.Modified:
          case EntityState.Deleted:
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
            break;
        }
      }
    }

    private async Task ApplyDetails(DbVideoItem video, VrScraperContext context, List<string> CategoryTags, List<string> SoftTags,
      List<string> Stars, AdditionalVideoDetails VideoDetails, CancellationToken cancellationToken)
    {
      // Clean slate: remove all existing star/tag links for this video
      var existingStarLinks = await context.VideoStars.Where(vs => vs.VideoId == video.Id).ToListAsync(cancellationToken);
      context.VideoStars.RemoveRange(existingStarLinks);
      var existingTagLinks = await context.VideoTags.Where(vt => vt.VideoId == video.Id).ToListAsync(cancellationToken);
      context.VideoTags.RemoveRange(existingTagLinks);
      video.NormalizedTitle = null;

      // Save the deletes first so new junction entries don't conflict
      await context.SaveChangesAsync(cancellationToken);

      // Re-add stars from source (use navigation property to avoid extra saves for new stars)
      var linkedStars = new HashSet<DbStar>(ReferenceEqualityComparer.Instance);
      // Andere Schreibweisen (Aliase) auf die bekannte Darstellerin abbilden
      foreach (var starParsed in Stars.Where(s => !string.IsNullOrWhiteSpace(s)).Select(StarAliases.Resolve).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
      {
        var star = await context.Stars.Where(s => s.Name == starParsed).FirstOrDefaultAsync(cancellationToken);
        if (star == null)
        {
          star = new DbStar() { Name = starParsed };
          context.Stars.Add(star);
        }

        if (!linkedStars.Add(star))
          continue;

        context.VideoStars.Add(new DbVideoStar { Video = video, Star = star, IsAutoDetected = false });
        logger.LogInformation("Star {s} added for video {v}", star.Name, video.Id);
      }

      // Tags werden ERST normalisiert und DANN dedupliziert - zwei Roh-Tags, die auf denselben Tag
      // abbilden (Synonym, Gross-/Kleinschreibung), duerfen nur eine Verknuepfung erzeugen.
      var tagCache = new Dictionary<string, DbTag>(StringComparer.OrdinalIgnoreCase);
      var linkedTags = new HashSet<DbTag>(ReferenceEqualityComparer.Instance);

      async Task<DbTag?> FindTag(string name)
      {
        if (tagCache.TryGetValue(name, out var cached))
          return cached;
        var found = await context.Tags.Where(s => s.Name.ToLower() == name.ToLower()).FirstOrDefaultAsync(cancellationToken);
        if (found != null)
          tagCache[name] = found;
        return found;
      }

      DbTag CreateTag(DbTag tag)
      {
        context.Tags.Add(tag);
        tagCache[tag.Name] = tag;
        return tag;
      }

      // Re-add category tags from source
      var categoryNames = CategoryTags
        .Select(t => tagNorm.NormalizeTag(t))
        .Where(t => !string.IsNullOrWhiteSpace(t))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

      foreach (var tagParsed in categoryNames)
      {
        var tag = await FindTag(tagParsed) ?? CreateTag(new DbTag() { Name = tagParsed });

        if (!linkedTags.Add(tag))
          continue;

        context.VideoTags.Add(new DbVideoTag { Video = video, Tag = tag, IsAutoDetected = false });
        logger.LogInformation("Tag {s} added for video {v}", tag.Name, video.Id);
      }

      // Process soft tags (vit-tag from Eporner)
      var addedTagNames = categoryNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
      var knownStars = await context.Stars.ToListAsync(cancellationToken);

      // First pass: filter individual soft tags
      var validSoftTags = new List<string>();
      foreach (var softTagParsed in SoftTags
        .Select(t => tagNorm.NormalizeTag(t))
        .Where(t => !string.IsNullOrWhiteSpace(t))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList())
      {
        if (addedTagNames.Contains(softTagParsed))
          continue;
        if (!Normalization.SoftTagFilter.IsValid(softTagParsed, knownStars))
        {
          logger.LogDebug("Soft tag '{Tag}' filtered out for video {VideoId}", softTagParsed, video.Id);
          continue;
        }
        validSoftTags.Add(softTagParsed);
      }

      // Second pass: detect star-name pairs among valid single-word tags
      var singleWordTags = validSoftTags.Where(t => !t.Contains(' ')).ToList();
      var starNamePairs = Normalization.SoftTagFilter.FindStarNamePairs(singleWordTags, knownStars);
      if (starNamePairs.Count > 0)
        logger.LogDebug("Star name pairs detected for video {VideoId}: {Pairs}", video.Id, string.Join(", ", starNamePairs));

      // Insert valid soft tags
      foreach (var softTagParsed in validSoftTags)
      {
        if (starNamePairs.Contains(softTagParsed))
        {
          logger.LogDebug("Soft tag '{Tag}' is star name fragment, skipping for video {VideoId}", softTagParsed, video.Id);
          continue;
        }

        var tag = await FindTag(softTagParsed);
        if (tag != null && tag.ApprovalStatus == TagApprovalStatus.Denied)
        {
          logger.LogDebug("Soft tag '{Tag}' is denied, skipping for video {VideoId}", softTagParsed, video.Id);
          continue;
        }

        if (tag == null)
        {
          tag = CreateTag(new DbTag() { Name = softTagParsed, IsSoftTag = true, ApprovalStatus = TagApprovalStatus.Pending });
          logger.LogInformation("New soft tag '{Tag}' created (pending approval)", softTagParsed);
        }

        if (!linkedTags.Add(tag))
          continue;

        context.VideoTags.Add(new DbVideoTag { Video = video, Tag = tag, IsAutoDetected = false });
        logger.LogInformation("Soft tag {s} added for video {v}", tag.Name, video.Id);
      }

      // Update views and rating from structured data
      if (VideoDetails.Views.HasValue)
        video.Views = VideoDetails.Views.Value;
      if (VideoDetails.Rating.HasValue)
        video.SiteRating = VideoDetails.Rating.Value;
      if (VideoDetails.RatingCount.HasValue)
        video.RatingCount = VideoDetails.RatingCount.Value;
      if (VideoDetails.UploadDate.HasValue)
        video.UploadedUtc = DateTime.SpecifyKind(VideoDetails.UploadDate.Value, DateTimeKind.Utc);
      if (!string.IsNullOrEmpty(VideoDetails.Uploader))
        video.Uploader = VideoDetails.Uploader;
      if (ParseBitrateKbps(VideoDetails.Bitrate) is { } bitrateKbps)
        video.BitrateKbps = bitrateKbps;
      if (VideoDetails.Width > 0 && VideoDetails.Height > 0)
      {
        video.Width = VideoDetails.Width;
        video.Height = VideoDetails.Height;
      }

      // Update title from structured data
      if (string.IsNullOrWhiteSpace(VideoDetails.Name) == false && VideoDetails.Name != video.Title)
      {
        var old = video.Title;
        video.Title = VideoDetails.Name;

        logger.LogInformation("Title set to {v}. Previous title was {o}", video.Title, old);
      }

      video.ParsedDetails = true;
      video.LastScrapedUtc = DateTime.UtcNow;
      await context.SaveChangesAsync(cancellationToken);
    }

    public async Task ReparseInformations(CancellationToken cancellationToken = default)
    {
      // Check if auto-enrich is enabled for this site
      var settingService = serviceProvider.GetRequiredService<ISettingService>();
      var autoEnrichSetting = await settingService.GetSetting($"Site:{SiteName}:AutoEnrichEnabled");
      var autoEnrich = autoEnrichSetting == null || autoEnrichSetting.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
      ITitleNormalizationService? titleNormService = autoEnrich
        ? serviceProvider.GetRequiredService<ITitleNormalizationService>()
        : null;

      // Load only IDs (lightweight, no navigation properties)
      List<long> videoIds;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        videoIds = await context.VideoItems
            .WorthScraping()
            .Where(a => a.Site == SiteName)
            .OrderBy(a => a.LastScrapedUtc)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);
      }

      var estimatedTime = TimeSpan.FromSeconds(videoIds.Count * 2.5);
      logger.LogInformation("Rescrape started for {Site}: {Count} videos, estimated ~{Est}",
        SiteName, videoIds.Count, FormatDuration(estimatedTime));

      var startTime = DateTime.UtcNow;
      var errorCount = 0;
      var successCount = 0;
      var throttle = new AdaptiveThrottle(logger, errorBackoffOnly: true); // Taktung: zentrale Bremse pro Host

      for (var i = 0; i < videoIds.Count && !cancellationToken.IsCancellationRequested; i++)
      {
        var progress = (double)(i + 1) / videoIds.Count * 100;
        var elapsed = DateTime.UtcNow - startTime;
        var avgTimePerItem = elapsed.TotalSeconds / (i + 1);
        var etaSeconds = (videoIds.Count - (i + 1)) * avgTimePerItem;
        var eta = TimeSpan.FromSeconds(etaSeconds);

        this._scrapingStatus = $"Reparse details: {i + 1} / {videoIds.Count} ({progress:F1}%) - ETA: {FormatDuration(eta)} | Errors: {errorCount}, Success: {successCount}";

        try
        {
          // Fresh scope per video — prevents Change Tracker bloat
          using var itemScope = serviceProvider.CreateScope();
          var itemContext = itemScope.ServiceProvider.GetRequiredService<VrScraperContext>();
          var video = await itemContext.VideoItems.FindAsync([videoIds[i]], cancellationToken);

          if (video != null)
          {
            this._currentVideoThumbnail = video.Thumbnail;
            this._currentVideoTitle = video.Title;
            logger.LogInformation("[{Current}/{Total}] Reparsing {Id} '{Title}'", i + 1, videoIds.Count, video.Id, video.Title);

            await ParseDetails(video, itemContext, cancellationToken);

            // Auto-enrich: normalize title + detect stars/tags
            if (titleNormService != null)
              await titleNormService.EnrichSingleVideo(video.Id, cancellationToken);

            successCount++;
            throttle.RegisterSuccess();
          }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
          break;
        }
        catch (VideoNotFoundException)
        {
          // Video ist weg: als Fehler markieren (fuer "Delete Items With Errors"), aber kein Grund zu bremsen
          logger.LogWarning("[{Current}/{Total}] Video {Id} is gone (404 or removal notice)", i + 1, videoIds.Count, videoIds[i]);
          errorCount++;
          await vs.UpdateVideoErrorCount(videoIds[i]);
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "[{Current}/{Total}] ERROR reparsing video {Id}", i + 1, videoIds.Count, videoIds[i]);
          errorCount++;
          throttle.RegisterError();
          // Sperre/Rate-Limit sagt nichts ueber das Video aus - nur echte Fehler markieren
          if (ex is not ScrapeBlockedException)
            await vs.UpdateVideoErrorCount(videoIds[i]);

          if (throttle.ConsecutiveErrors >= MaxConsecutiveErrors)
          {
            logger.LogError("Rescrape aborted after {Count} consecutive errors - site seems to block us", throttle.ConsecutiveErrors);
            this._scrapingStatus = $"⚠ Rescrape aborted after {throttle.ConsecutiveErrors} consecutive errors (blocked?) at {i + 1} / {videoIds.Count}";
            await Task.Delay(5000, CancellationToken.None);
            break;
          }
        }

        await throttle.WaitAsync(cancellationToken);
      }

      var totalDuration = DateTime.UtcNow - startTime;
      logger.LogInformation("Rescrape finished for {Site}: {Success}/{Total} success, {Errors} errors, duration {Duration}",
        SiteName, successCount, videoIds.Count, errorCount, FormatDuration(totalDuration));
    }

    // "hh:mm:ss" verschluckt ganze Tage (30 h -> "06:00:00") - daher Tage explizit voranstellen
    private static string FormatDuration(TimeSpan duration)
      => duration.TotalDays >= 1
        ? $"{(int)duration.TotalDays}d {duration:hh\\:mm\\:ss}"
        : duration.ToString(@"hh\:mm\:ss");

    public async Task RemoveDeadByPicture(CancellationToken cancellationToken = default)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var items = await context.VideoItems.WorthScraping()
          .OrderByDescending(a => a.Id)
          .ToListAsync(cancellationToken);
      var itemsById = items.ToDictionary(i => i.Id);

      var totalCount = items.Count;
      var processedCount = 0;
      var successCount = 0;
      var deadCount = 0;
      var errorCount = 0;

      // Ergebnisse der Worker - der DbContext wird nur hier im Hauptloop angefasst (nicht thread-safe)
      var deadIds = new System.Collections.Concurrent.ConcurrentQueue<long>();
      var pendingDead = 0;

      // Tempo: 3 parallel, Starts 500 ms versetzt. Bei 429/503 verdoppelt sich der Abstand (max. 30 s),
      // bei Erfolg geht er langsam zurueck. Nach zu vielen Drosselungen in Folge wird abgebrochen.
      const int baseStaggerMs = 500;
      const int maxStaggerMs = 30_000;
      const int maxConsecutiveThrottled = 15;
      var staggerMs = baseStaggerMs;
      var consecutiveThrottled = 0;
      var aborted = false;

      using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      var token = abortCts.Token;

      using var httpClient = new HttpClient(ResilientHttp.CreateHandler(maxRedirects: 2, useCookies: true))
      {
        Timeout = TimeSpan.FromSeconds(10)
      };

      // Browser-ähnliche HTTP-Header
      httpClient.DefaultRequestHeaders.Clear();
      httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
      httpClient.DefaultRequestHeaders.Add("Accept", "image/avif,image/webp,image/apng,*/*;q=0.8");
      httpClient.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.5");

      var semaphore = new SemaphoreSlim(3);
      var runningTasks = new List<Task>();

      async Task FlushDeadAsync(bool force, CancellationToken ct)
      {
        while (deadIds.TryDequeue(out var id))
        {
          if (itemsById.TryGetValue(id, out var deadItem))
          {
            deadItem.ErrorCount = (deadItem.ErrorCount ?? 0) + 1;
            pendingDead++;
          }
        }
        if (pendingDead >= 50 || (force && pendingDead > 0))
        {
          await context.SaveChangesAsync(ct);
          pendingDead = 0;
        }
      }

      try
      {
        foreach (var item in items)
        {
          await semaphore.WaitAsync(token);
          await FlushDeadAsync(false, token);

          var task = Task.Run(async () =>
          {
            try
            {
              var status = await CheckThumbnailAsync(httpClient, item, token);

              switch (status)
              {
                case ThumbnailStatus.Success:
                  Interlocked.Increment(ref successCount);
                  Interlocked.Exchange(ref consecutiveThrottled, 0);
                  // Abstand langsam wieder auf Normalmass
                  Volatile.Write(ref staggerMs, Math.Max(baseStaggerMs, (int)(Volatile.Read(ref staggerMs) * 0.9)));
                  break;
                case ThumbnailStatus.DeadLink:
                  Interlocked.Increment(ref deadCount);
                  Interlocked.Exchange(ref consecutiveThrottled, 0);
                  deadIds.Enqueue(item.Id);
                  break;
                case ThumbnailStatus.Throttled:
                  Interlocked.Increment(ref errorCount);
                  Volatile.Write(ref staggerMs, Math.Min(maxStaggerMs, Volatile.Read(ref staggerMs) * 2));
                  if (Interlocked.Increment(ref consecutiveThrottled) >= maxConsecutiveThrottled)
                  {
                    aborted = true;
                    abortCts.Cancel();
                  }
                  break;
                default:
                  Interlocked.Increment(ref errorCount);
                  break;
              }

              var count = Interlocked.Increment(ref processedCount);
              if (count % 10 == 0 || count == totalCount)
              {
                this._scrapingStatus = $"Checking thumbnails: {count}/{totalCount} ({(count * 100.0 / totalCount):F1}%) - Ok: {successCount}, Dead: {deadCount}, Errors: {errorCount}";
              }
            }
            catch (OperationCanceledException)
            {
              // Expected when cancelled
            }
            catch (Exception ex)
            {
              logger.LogError(ex, "Error checking thumbnail for video {Id}", item.Id);
              Interlocked.Increment(ref errorCount);
            }
            finally
            {
              semaphore.Release();
            }
          }, CancellationToken.None);

          runningTasks.Add(task);

          var currentStagger = Volatile.Read(ref staggerMs);
          if (currentStagger > baseStaggerMs * 2)
            logger.LogWarning("Thumbnail CDN throttling us, delay between requests now {Delay}ms", currentStagger);
          await Task.Delay(currentStagger, token);
        }
      }
      catch (OperationCanceledException)
      {
        logger.LogInformation(aborted ? "Thumbnail check aborted due to throttling" : "Thumbnail check cancelled, stopping new task creation");
      }

      // Laufende Checks auslaufen lassen (die sind bei Abbruch ohnehin gecancelt)
      try
      {
        await Task.WhenAll(runningTasks).WaitAsync(TimeSpan.FromSeconds(30));
      }
      catch (Exception ex)
      {
        logger.LogWarning("Waiting for running thumbnail checks failed: {Message}", ex.Message);
      }

      // Immer speichern - auch bei Abbruch gehen gefundene tote Thumbnails nicht verloren
      await FlushDeadAsync(true, CancellationToken.None);

      var summary = $"Ok: {successCount}, Dead: {deadCount}, Errors: {errorCount}";
      if (aborted)
      {
        logger.LogWarning("Thumbnail check aborted after {Count} throttled requests in a row. Processed {Processed}/{Total}, {Summary}", maxConsecutiveThrottled, processedCount, totalCount, summary);
        this._scrapingStatus = $"⚠ Aborted (CDN rate limit) after {processedCount}/{totalCount} - {summary}";
        await Task.Delay(5000, CancellationToken.None);
      }
      else if (cancellationToken.IsCancellationRequested)
      {
        logger.LogInformation("Thumbnail check cancelled. Processed: {Processed}/{Total}, {Summary}", processedCount, totalCount, summary);
        this._scrapingStatus = $"Thumbnail check stopped. Processed: {processedCount}/{totalCount} - {summary}";
      }
      else
      {
        logger.LogInformation("Finished checking thumbnails. Total: {Total}, {Summary}", totalCount, summary);
        this._scrapingStatus = $"✓ Finished checking {totalCount} thumbnails. {summary}";
      }
    }

    private enum ThumbnailStatus
    {
      Success,
      DeadLink,
      Throttled,  // 429/503: CDN bremst uns - langsamer werden
      Error,
      Timeout
    }

    // Reine Pruefung ohne Seiteneffekte - die Markierung als tot passiert im Hauptloop
    private async Task<ThumbnailStatus> CheckThumbnailAsync(HttpClient httpClient, DbVideoItem item, CancellationToken cancellationToken)
    {
      if (string.IsNullOrEmpty(item.Thumbnail))
        return ThumbnailStatus.Error;

      try
      {
        // HEAD statt GET, um Bandbreite zu sparen
        using var request = new HttpRequestMessage(HttpMethod.Head, item.Thumbnail);
        using var res = await httpClient.SendAsync(request, cancellationToken);

        if (res.IsSuccessStatusCode)
          return ThumbnailStatus.Success;

        switch (res.StatusCode)
        {
          case System.Net.HttpStatusCode.NotFound:
            // Nur 404 zaehlt als eindeutig totes Bild
            logger.LogInformation("Dead thumbnail found for video {Id}: {Title}", item.Id, item.Title);
            return ThumbnailStatus.DeadLink;
          case System.Net.HttpStatusCode.TooManyRequests:
          case System.Net.HttpStatusCode.ServiceUnavailable:
            logger.LogWarning("HTTP {Status} (throttled) for thumbnail of video {Id}", (int)res.StatusCode, item.Id);
            return ThumbnailStatus.Throttled;
          default:
            logger.LogWarning("HTTP {Status} for thumbnail of video {Id}", (int)res.StatusCode, item.Id);
            return ThumbnailStatus.Error;
        }
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (TaskCanceledException)
      {
        // Timeout - kein ErrorCount, koennte temporaer sein
        logger.LogDebug("Timeout checking thumbnail for video {Id}", item.Id);
        return ThumbnailStatus.Timeout;
      }
      catch (HttpRequestException httpEx)
      {
        // Netzwerkfehler - kein ErrorCount, koennte temporaer sein
        logger.LogWarning("Network error for thumbnail of video {Id}: {Message}", item.Id, httpEx.Message);
        return ThumbnailStatus.Timeout;
      }
      catch (Exception ex)
      {
        logger.LogError(ex, "Unexpected error checking thumbnail of video {Id}", item.Id);
        return ThumbnailStatus.Error;
      }
    }

    public async Task DeleteErrorItems(CancellationToken cancellationToken = default)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var registry = serviceProvider.GetRequiredService<IScraperRegistry>();

      var errorItems = await context.VideoItems
          .NotRemovedOnline()
          .Where(v => v.ErrorCount > 0)
          .ToListAsync(cancellationToken);

      var totalCount = errorItems.Count;
      int currentCount = 0, deadCount = 0, aliveCount = 0, unknownCount = 0;
      var aborted = false;
      var promotedAny = false;
      const int maxConsecutiveUnknown = 5;
      var throttle = new AdaptiveThrottle(logger);

      foreach (var item in errorItems)
      {
        if (cancellationToken.IsCancellationRequested)
          break;

        currentCount++;
        this._currentVideoThumbnail = item.Thumbnail;
        this._currentVideoTitle = item.Title;
        this._scrapingStatus = $"Verifying error items: {currentCount}/{totalCount} - Ok: {aliveCount}, Dead: {deadCount}, Errors: {unknownCount}";

        var availability = item.Site.Equals(SiteName, StringComparison.OrdinalIgnoreCase)
          ? await CheckEpornerAvailability(item, cancellationToken)
          : await CheckVideoAvailability(registry, item, cancellationToken);
        switch (availability)
        {
          case VideoAvailability.Dead:
            deadCount++;
            throttle.RegisterSuccess();
            // Ohne Gruppe: loeschen. In einer Gruppe: als "online entfernt" behalten, ggf. rueckt eine Kopie nach
            using (var deleteScope = serviceProvider.CreateScope())
            {
              var deleteContext = deleteScope.ServiceProvider.GetRequiredService<VrScraperContext>();
              if (await DuplicateMerger.HandleRemovedOnlineAsync(deleteContext, item.Id) == DuplicateMerger.RemovedOnlineResult.KeptAsTombstone)
              {
                promotedAny = true;
                logger.LogInformation("Dead video {Id} kept as invisible tombstone (duplicate group or personal data)", item.Id);
              }
            }
            // Im laufenden Context nicht mehr verfolgen - die Zeile wurde separat geloescht/aktualisiert
            context.Entry(item).State = EntityState.Detached;
            break;
          case VideoAvailability.Alive:
            // Video funktioniert wieder - Fehlerzaehler zuruecksetzen statt loeschen
            aliveCount++;
            throttle.RegisterSuccess();
            item.ErrorCount = 0;
            break;
          default:
            // Nicht eindeutig (Timeout, 403/429/5xx, Exception) - behalten und langsamer werden
            unknownCount++;
            throttle.RegisterError();
            break;
        }

        if (throttle.ConsecutiveErrors >= maxConsecutiveUnknown)
        {
          // Vermutlich Rate-Limit/Sperre oder Netzproblem - lieber abbrechen als weiter raten
          logger.LogWarning("Aborting error item verification after {Count} consecutive inconclusive checks", throttle.ConsecutiveErrors);
          aborted = true;
          break;
        }

        if (currentCount % 20 == 0)
          await context.SaveChangesAsync(cancellationToken);

        if (currentCount < totalCount)
          await throttle.WaitAsync(cancellationToken);
      }

      // Auch bei Stop die bisherigen Ergebnisse speichern
      await context.SaveChangesAsync(CancellationToken.None);
      if (promotedAny)
        await serviceProvider.GetRequiredService<ITabService>().Initialize();
      logger.LogInformation("Error item verification finished: {Checked}/{Total} checked, {Dead} deleted, {Alive} reset, {Unknown} kept (inconclusive){Aborted}",
        currentCount, totalCount, deadCount, aliveCount, unknownCount, aborted ? ", ABORTED" : "");
      cancellationToken.ThrowIfCancellationRequested();

      this._scrapingStatus = aborted
        ? $"⚠ Aborted after {maxConsecutiveUnknown} inconclusive checks (rate limit?) - Ok: {aliveCount}, Dead: {deadCount}, Errors: {unknownCount}"
        : $"✓ Finished verifying {totalCount} error items - Ok: {aliveCount}, Dead: {deadCount}, Errors: {unknownCount}";
      await Task.Delay(5000, cancellationToken);
    }

    private enum VideoAvailability
    {
      Alive,
      Dead,
      Unknown
    }

    // Eporner: Videoseite laden + Stream aufloesen (2 Requests).
    // Nur 404/410 gilt als tot - alles andere (Sperre, Challenge, xhr-Fehler) ist unklar und wird behalten.
    private async Task<VideoAvailability> CheckEpornerAvailability(DbVideoItem item, CancellationToken cancellationToken)
    {
      try
      {
        var (settings, _, _, _, _) = await GetDetails(item, cancellationToken);
        var quality = await GetBestVideoQuality(item, settings);
        if (quality != null && !string.IsNullOrEmpty(quality.Src))
          return VideoAvailability.Alive;

        logger.LogWarning("Verify {Id}: page exists but no stream could be resolved -> inconclusive, keeping", item.Id);
        return VideoAvailability.Unknown;
      }
      catch (VideoNotFoundException ex)
      {
        logger.LogInformation("Verify {Id}: page returned {Status} -> dead", item.Id, ex.StatusCode);
        return VideoAvailability.Dead;
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning("Verify {Id}: {Message} -> inconclusive, keeping", item.Id, ex.Message);
        return VideoAvailability.Unknown;
      }
    }

    // Andere Sites, zweistufig:
    // 1. Videoseite per HTTP abrufen: 404/410 = eindeutig tot, andere Fehler = unklar.
    // 2. Seite erreichbar: ueber den Scraper der jeweiligen Site eine Quelle aufloesen.
    //    Quelle gefunden = lebt, keine Quelle = tot, Exception = unklar.
    private async Task<VideoAvailability> CheckVideoAvailability(IScraperRegistry registry, DbVideoItem item, CancellationToken cancellationToken)
    {
      if (string.IsNullOrEmpty(item.Link))
        return VideoAvailability.Unknown;

      var scraper = registry.GetScraperForSite(item.Site);
      if (scraper == null)
        return VideoAvailability.Unknown;

      try
      {
        using var response = await PageClient.GetAsync(item.Link, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
        {
          logger.LogInformation("Verify {Id}: page returned {Status} -> dead", item.Id, (int)response.StatusCode);
          return VideoAvailability.Dead;
        }
        if (!response.IsSuccessStatusCode)
        {
          logger.LogWarning("Verify {Id}: page returned {Status} -> inconclusive, keeping", item.Id, (int)response.StatusCode);
          return VideoAvailability.Unknown;
        }
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning("Verify {Id}: page request failed ({Message}) -> inconclusive, keeping", item.Id, ex.Message);
        return VideoAvailability.Unknown;
      }

      try
      {
        // Eigener Scope: GetSource schreibt teils selbst in die DB (ErrorCount)
        using var checkScope = serviceProvider.CreateScope();
        var checkContext = checkScope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var source = await scraper.GetSource(item, checkContext);
        if (source != null && !string.IsNullOrEmpty(source.Src))
          return VideoAvailability.Alive;

        logger.LogInformation("Verify {Id}: page reachable but no video source -> dead", item.Id);
        return VideoAvailability.Dead;
      }
      catch (Exception ex)
      {
        logger.LogWarning("Verify {Id}: source lookup failed ({Message}) -> inconclusive, keeping", item.Id, ex.Message);
        return VideoAvailability.Unknown;
      }
    }

    private List<VideoItem> ParseVideoItems(HtmlNodeCollection? nodes, string baseUrl)
    {
      var items = new List<VideoItem>();

      if (nodes == null)
        return items;

      foreach (var node in nodes)
      {
        var titleNode = node.SelectSingleNode(".//p[@class='mbtit']/a");
        var durationNode = node.SelectSingleNode(".//span[@class='mbtim']");
        var ratingNode = node.SelectSingleNode(".//span[@class='mbrate']");
        var viewsNode = node.SelectSingleNode(".//span[@class='mbvie']");
        var uploaderNode = node.SelectSingleNode(".//span[@class='mb-uploader']/a");
        var linkNode = node.SelectSingleNode(".//div[@class='mbimg']/div[@class='mbcontent']/a");
        var thumbnailNode = node.SelectSingleNode(".//div[@class='mbimg']//img");
        var qualityNode = node.SelectSingleNode(".//div[@class='mvhdico']/span[2]");
        var videoIdNode = node.GetAttributeValue("data-id", string.Empty);
        var vrLogoNode = node.SelectSingleNode(".//span[@class='vrico']");
        var dataVp = node.GetAttributeValue("data-vp", string.Empty);

        var duration = ParseDuration(durationNode?.InnerText.Trim());
        var rating = ParseRating(ratingNode?.InnerText.Trim()) ?? 0;
        var views = ParseViews(viewsNode?.InnerText.Trim()) ?? 0;

        if (thumbnailNode == null)
        {
          logger.LogWarning("Skipping video item with missing thumbnail node, videoId: {VideoId}", videoIdNode);
          continue;
        }

        var videoItem = new VideoItem
        {
          Title = titleNode?.InnerText.Trim(),
          Duration = duration,
          Rating = rating,
          Views = views,
          Uploader = uploaderNode?.InnerText.Trim(),
          Link = linkNode != null ? new Uri(new Uri(baseUrl), linkNode.GetAttributeValue("href", string.Empty)).ToString() : string.Empty,
          Thumbnail = thumbnailNode.GetAttributeValue("src", string.Empty),
          Quality = qualityNode == null ? string.Empty : qualityNode.InnerText.Trim(),
          VideoId = !string.IsNullOrEmpty(videoIdNode) ? videoIdNode : string.Empty,
          IsVr = vrLogoNode != null,
          DataVp = !string.IsNullOrEmpty(dataVp) ? dataVp : null
        };

        var thumbSrc = thumbnailNode.GetAttributeValue("src", string.Empty);
        var thumbDataSrc = thumbnailNode.GetAttributeValue("data-src", string.Empty);

        videoItem.Thumbnail = thumbSrc == "data:image/gif;base64,R0lGODlhAQABAIAAAP///wAAACH5BAEAAAAALAAAAAABAAEAAAICRAEAOw==" ? thumbDataSrc : thumbSrc;

        items.Add(videoItem);
      }

      return items;
    }

    private static VideoPlayerSettings ParseVideoPlayerSettings(List<string> lines)
    {
      var settings = new VideoPlayerSettings();
      foreach (var line in lines)
      {
        var parts = line.Split(new[] { "=", ";" }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToArray();
        if (parts.Length < 2) continue;

        var propertyName = parts[0].Replace("EP.video.player.", "");
        var value = parts[1];

        switch (propertyName)
        {
          case "autoplay":
            settings.Autoplay = bool.Parse(value);
            break;
          case "disable":
            settings.Disable = bool.Parse(value);
            break;
          case "responsive":
            settings.Responsive = bool.Parse(value);
            break;
          case "enableCover":
            settings.EnableCover = bool.Parse(value);
            break;
          case "embed":
            settings.Embed = bool.Parse(value);
            break;
          case "muted":
            settings.Muted = bool.Parse(value);
            break;
          case "ar169":
            settings.Ar169 = bool.Parse(value);
            break;
          case "playbackRates":
            settings.PlaybackRates = value.Trim('[', ']').Split(',').Select(double.Parse).ToList();
            break;
          case "poster":
            settings.Poster = value.Trim('\'');
            break;
          case "vid":
            settings.Vid = value.Trim('\'');
            break;
          case "hash":
            settings.Hash = value.Trim('\'');
            break;
          case "url":
            settings.Url = value.Trim('\'');
            break;
          case "VR":
            settings.VR = bool.Parse(value);
            break;
          case "VRplugin":
            settings.VRplugin = value.Trim('\'');
            break;
          case "VRtype":
            settings.VRtype = value.Trim('\'');
            break;
          case "vjs":
            settings.Vjs = bool.Parse(value);
            break;
          case "initExtraFunc":
            settings.InitExtraFunc = bool.Parse(value);
            break;
        }
      }

      return settings;
    }

    private static TimeSpan? ParseDuration(string? durationText)
    {
      if (string.IsNullOrEmpty(durationText))
      {
        return null;
      }

      var parts = durationText.Split(':');
      if (parts.Length == 2)
      {
        // Format: mm:ss
        if (int.TryParse(parts[0], out int minutes) && int.TryParse(parts[1], out int seconds))
        {
          return TimeSpan.FromSeconds(minutes * 60 + seconds);
        }
      }
      else if (parts.Length == 3)
      {
        // Format: hh:mm:ss
        if (int.TryParse(parts[0], out int hours) && int.TryParse(parts[1], out int minutes) && int.TryParse(parts[2], out int seconds))
        {
          return TimeSpan.FromSeconds(hours * 3600 + minutes * 60 + seconds);
        }
      }

      return null;
    }

    private static double? ParseRating(string? ratingText)
    {
      if (double.TryParse(ratingText?.TrimEnd('%'), out var rating))
      {
        return rating / 100;
      }
      return null;
    }

    private static long? ParseViews(string? viewsText)
    {
      if (viewsText == null)
      {
        return null;
      }

      viewsText = viewsText.Replace(",", "").Replace(" views", "");
      if (long.TryParse(viewsText, out var views))
      {
        return views;
      }
      return null;
    }

    private static string Base36Encode(long value)
    {
      const string chars = "0123456789abcdefghijklmnopqrstuvwxyz";
      string result = string.Empty;
      while (value > 0)
      {
        result = chars[(int)(value % 36)] + result;
        value /= 36;
      }
      return string.IsNullOrEmpty(result) ? "0" : result;
    }

    private static string ConvertToBase36(string a)
    {
      if (a.Length != 32)
      {
        throw new ArgumentException("Input string must be 32 characters long.");
      }

      string part1 = Base36Encode(Convert.ToInt64(a.Substring(0, 8), 16));
      string part2 = Base36Encode(Convert.ToInt64(a.Substring(8, 8), 16));
      string part3 = Base36Encode(Convert.ToInt64(a.Substring(16, 8), 16));
      string part4 = Base36Encode(Convert.ToInt64(a.Substring(24, 8), 16));

      return part1 + part2 + part3 + part4;
    }
  }
}
