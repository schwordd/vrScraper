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
  public class EpornerScraper(ILogger<EpornerScraper> logger, IServiceProvider serviceProvider, IVideoService vs, ITagNormalizationService tagNorm) : IEpornerScraper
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
    private string? _currentVideoTitle = null;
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
        var log = await scrapeLogService.StartLog(SiteName, IsScheduledScraping ? "Scheduled" : "Manual");
        ScrapeResult? result = null;
        try
        {
          logger.LogInformation("Starting ScrapeEporner task");
          result = await this.ScrapeEporner("https://www.eporner.com/cat/vr-porn", start, count, _cancellationTokenSource!.Token);
          logger.LogInformation("ScrapeEporner task completed");
          await scrapeLogService.FinishLog(log.Id, result.Pages, result.NewVideos, result.Duplicates, result.Errors, "Completed");
        }
        catch (OperationCanceledException)
        {
          logger.LogInformation("Scraping process was cancelled");
          await scrapeLogService.FinishLog(log.Id, result?.Pages ?? 0, result?.NewVideos ?? 0, result?.Duplicates ?? 0, result?.Errors ?? 0, "Cancelled");
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "Error during scraping process");
          await scrapeLogService.FinishLog(log.Id, result?.Pages ?? 0, result?.NewVideos ?? 0, result?.Duplicates ?? 0, result?.Errors ?? 0, "Error");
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

        var foundPageItems = await ScrapeSinglePage($"{url}/{index}/");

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

        if (pages != -1 && index > pages)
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

        for (var i = 0; i < newInsertions.Count; i++)
        {
          cancellationToken.ThrowIfCancellationRequested();
          this._scrapingStatus = $"Parse Details: {i + 1} / {newInsertions.Count}";
          logger.LogInformation(this._scrapingStatus);

          try
          {
            await ParseDetails(newInsertions[i], context);

            // Auto-enrich: normalize title + detect stars/tags
            if (titleNormService != null)
              await titleNormService.EnrichSingleVideo(newInsertions[i].Id, cancellationToken);
          }
          catch (Exception ex)
          {
            errorCount++;
            logger.LogError(ex, "Error parsing details for VideoItem {Id}: {Title}. Skipping this video.",
              newInsertions[i].Id, newInsertions[i].Title);

            // Increase error count for this video in DB and memory
            await vs.UpdateVideoErrorCount(newInsertions[i].Id);
          }

          await Task.Delay(100, cancellationToken);
        }

        await vs.Initialize();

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

    private async Task<List<VideoItem>> ScrapeSinglePage(string url)
    {
      var web = new HtmlWeb();
      var doc = await web.LoadFromWebAsync(url);

      var nodes = doc.DocumentNode.SelectNodes("//div[@class='mb hdy']");
      var videoItems = ParseVideoItems(nodes, "https://www.eporner.com");

      return videoItems;
    }

    public async Task<(VideoPlayerSettings PlayerSettings, List<string> CategoryTags, List<string> SoftTags, List<string> Stars, AdditionalVideoDetails VideoDetails)> GetDetails(DbVideoItem item)
    {
      var web = new HtmlWeb();
      if (string.IsNullOrEmpty(item.Link))
        return (new VideoPlayerSettings(), [], [], [], new AdditionalVideoDetails());

      var doc = await web.LoadFromWebAsync(item.Link);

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
            var jsonObject = JsonDocument.Parse(node.InnerText);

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

      var client = new RestClient($"https://www.eporner.com");
      var request = new RestRequest($"xhr/video/{vidId}", Method.Get);
      request.AddParameter("hash", b36Hash);
      request.AddParameter("domain", "www.eporner.com");

      var response = await client.ExecuteAsync(request);
      if (response.IsSuccessful && response.Content != null)
      {
        var videoResponse = JsonConvert.DeserializeObject<VideoItemDetails>(response.Content);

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
      var (PlayerSettings, CategoryTags, SoftTags, Stars, VideoDetails) = await this.GetDetails(video);
      var quality = await this.GetBestVideoQuality(video, PlayerSettings);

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

    public async Task ParseDetails(DbVideoItem video, VrScraperContext context)
    {
      var (PlayerSettings, CategoryTags, SoftTags, Stars, VideoDetails) = await this.GetDetails(video);

      // Clean slate: remove all existing star/tag links for this video
      var existingStarLinks = await context.VideoStars.Where(vs => vs.VideoId == video.Id).ToListAsync();
      context.VideoStars.RemoveRange(existingStarLinks);
      var existingTagLinks = await context.VideoTags.Where(vt => vt.VideoId == video.Id).ToListAsync();
      context.VideoTags.RemoveRange(existingTagLinks);
      video.NormalizedTitle = null;

      // Save the deletes first so new junction entries don't conflict
      await context.SaveChangesAsync();

      // Re-add stars from source (use navigation property to avoid extra saves for new stars)
      foreach (var starParsed in Stars.Distinct().ToList())
      {
        var star = await context.Stars.Where(s => s.Name == starParsed).FirstOrDefaultAsync();
        if (star == null)
        {
          star = new DbStar() { Name = starParsed };
          context.Stars.Add(star);
        }

        context.VideoStars.Add(new DbVideoStar { Video = video, Star = star, IsAutoDetected = false });
        logger.LogInformation("Star {s} added for video {v}", star.Name, video.Id);
      }

      // Re-add category tags from source
      foreach (var tagRaw in CategoryTags.Distinct().ToList())
      {
        var tagParsed = tagNorm.NormalizeTag(tagRaw);
        var tag = await context.Tags.Where(s => s.Name.ToLower() == tagParsed.ToLower()).FirstOrDefaultAsync();
        if (tag == null)
        {
          tag = new DbTag() { Name = tagParsed };
          context.Tags.Add(tag);
        }

        context.VideoTags.Add(new DbVideoTag { Video = video, Tag = tag, IsAutoDetected = false });
        logger.LogInformation("Tag {s} added for video {v}", tag.Name, video.Id);
      }

      // Process soft tags (vit-tag from Eporner)
      var addedTagNames = CategoryTags.Select(t => tagNorm.NormalizeTag(t)).ToHashSet(StringComparer.OrdinalIgnoreCase);
      var knownStars = await context.Stars.ToListAsync();

      // First pass: filter individual soft tags
      var validSoftTags = new List<string>();
      foreach (var softTagRaw in SoftTags.Distinct().ToList())
      {
        var softTagParsed = tagNorm.NormalizeTag(softTagRaw);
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

        var tag = await context.Tags.Where(s => s.Name.ToLower() == softTagParsed.ToLower()).FirstOrDefaultAsync();
        if (tag != null && tag.ApprovalStatus == TagApprovalStatus.Denied)
        {
          logger.LogDebug("Soft tag '{Tag}' is denied, skipping for video {VideoId}", softTagParsed, video.Id);
          continue;
        }

        if (tag == null)
        {
          tag = new DbTag() { Name = softTagParsed, IsSoftTag = true, ApprovalStatus = TagApprovalStatus.Pending };
          context.Tags.Add(tag);
          logger.LogInformation("New soft tag '{Tag}' created (pending approval)", softTagParsed);
        }

        context.VideoTags.Add(new DbVideoTag { Video = video, Tag = tag, IsAutoDetected = false });
        logger.LogInformation("Soft tag {s} added for video {v}", tag.Name, video.Id);
      }

      // Update views and rating from structured data
      if (VideoDetails.Views.HasValue)
        video.Views = VideoDetails.Views.Value;
      if (VideoDetails.Rating.HasValue)
        video.SiteRating = VideoDetails.Rating.Value;

      // Update title from structured data
      if (string.IsNullOrWhiteSpace(VideoDetails.Name) == false && VideoDetails.Name != video.Title)
      {
        var old = video.Title;
        video.Title = VideoDetails.Name;

        logger.LogInformation("Title set to {v}. Previous title was {o}", video.Title, old);
      }

      video.ParsedDetails = true;
      video.LastScrapedUtc = DateTime.UtcNow;
      await context.SaveChangesAsync();
    }

    public async Task ParseMissingInformations()
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var unscrapedItems = await context.VideoItems.Where(a => a.ParsedDetails == false).ToListAsync();
      for (var i = 0; i < unscrapedItems.Count; i++)
      {
        var videoItem = unscrapedItems[i];
        logger.LogInformation(message: $"Parse missing details: {i + 1} / {unscrapedItems.Count}");
        try
        {
          await ParseDetails(unscrapedItems[i], context);
        }
        catch (Exception ex)
        {
          logger.LogWarning($"Error scraping VideoItem {videoItem.Id}");
          logger.LogError(ex.ToString());
        }
      }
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
            .Where(a => a.Site == SiteName)
            .OrderBy(a => a.LastScrapedUtc)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);
      }

      var estimatedTime = TimeSpan.FromSeconds(videoIds.Count * 2.5);
      logger.LogInformation("Rescrape started for {Site}: {Count} videos, estimated ~{Est}",
        SiteName, videoIds.Count, estimatedTime.ToString(@"hh\:mm\:ss"));

      var startTime = DateTime.UtcNow;
      var errorCount = 0;
      var successCount = 0;
      var consecutiveErrors = 0;

      for (var i = 0; i < videoIds.Count && !cancellationToken.IsCancellationRequested; i++)
      {
        var progress = (double)(i + 1) / videoIds.Count * 100;
        var elapsed = DateTime.UtcNow - startTime;
        var avgTimePerItem = elapsed.TotalSeconds / (i + 1);
        var etaSeconds = (videoIds.Count - (i + 1)) * avgTimePerItem;
        var eta = TimeSpan.FromSeconds(etaSeconds);

        this._scrapingStatus = $"Reparse details: {i + 1} / {videoIds.Count} ({progress:F1}%) - ETA: {eta:hh\\:mm\\:ss} | Errors: {errorCount}, Success: {successCount}";

        var success = false;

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

            await ParseDetails(video, itemContext);

            // Auto-enrich: normalize title + detect stars/tags
            if (titleNormService != null)
              await titleNormService.EnrichSingleVideo(video.Id, cancellationToken);

            success = true;
            successCount++;
            consecutiveErrors = 0;
          }
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "[{Current}/{Total}] ERROR reparsing video {Id}", i + 1, videoIds.Count, videoIds[i]);
          errorCount++;
          consecutiveErrors++;
          await vs.UpdateVideoErrorCount(videoIds[i]);
        }

        var delay = CalculateAdaptiveDelay(i, consecutiveErrors, success, DateTime.UtcNow.Hour);
        await Task.Delay(delay, cancellationToken);
      }

      var totalDuration = DateTime.UtcNow - startTime;
      logger.LogInformation("Rescrape finished for {Site}: {Success}/{Total} success, {Errors} errors, duration {Duration}",
        SiteName, successCount, videoIds.Count, errorCount, totalDuration.ToString(@"hh\:mm\:ss"));
    }

    /// <summary>
    /// Calculates adaptive delay with defensive rate limiting to prevent blocks
    /// </summary>
    private int CalculateAdaptiveDelay(int itemIndex, int consecutiveErrors, bool lastSuccess, int currentHour)
    {
      // Base delay: 3-7 seconds (much more defensive than 100ms)
      // Time-based base delay to avoid rate limiting
      int baseDelay;
      if (currentHour >= 22 || currentHour < 6)
        baseDelay = 2000;   // Night: 2s — less site traffic
      else if (currentHour >= 9 && currentHour <= 17)
        baseDelay = 5000;   // Peak: 5s — most defensive
      else
        baseDelay = 3000;   // Transition: 3s

      // Exponential backoff on consecutive errors (rate-limit detection)
      if (consecutiveErrors > 0)
      {
        var errorMultiplier = Math.Pow(2, Math.Min(consecutiveErrors, 6));
        baseDelay = (int)(baseDelay * errorMultiplier);
        logger.LogWarning("Consecutive errors: {Count}, delay increased to {Delay}ms", consecutiveErrors, baseDelay);
      }

      // Progressive slowdown every 200 items (+5%)
      var progressiveMultiplier = 1.0 + (itemIndex / 200) * 0.05;
      baseDelay = (int)(baseDelay * progressiveMultiplier);

      // Random jitter ±25% for human-like behavior
      var jitter = Random.Shared.Next(-25, 26) / 100.0;
      var finalDelay = (int)(baseDelay * (1 + jitter));

      // Bounds: min 1.5s, max 5min
      return Math.Max(1500, Math.Min(finalDelay, 300000));
    }

    public async Task RemoveDeadByPicture(CancellationToken cancellationToken = default)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var items = await context.VideoItems
          .OrderByDescending(a => a.Id)
          .ToListAsync(cancellationToken);

      var totalCount = items.Count;
      var processedCount = 0;
      var successCount = 0;
      var deadCount = 0;
      var errorCount = 0;

      // Optimierte HttpClient-Konfiguration mit längerem Timeout
      using var httpClient = new HttpClient(new HttpClientHandler
      {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 2,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
        UseCookies = true
      })
      {
        Timeout = TimeSpan.FromSeconds(5) // Moderater Timeout
      };

      // Browser-ähnliche HTTP-Header
      httpClient.DefaultRequestHeaders.Clear();
      httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
      httpClient.DefaultRequestHeaders.Add("Accept", "image/avif,image/webp,image/apng,*/*;q=0.8");
      httpClient.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.5");
      httpClient.DefaultRequestHeaders.Add("Connection", "keep-alive");

      // Moderately defensive: 3 parallel connections
      var semaphore = new SemaphoreSlim(3);
      var runningTasks = new List<Task>();

      foreach (var item in items)
      {
        // Check for cancellation before starting new tasks
        if (cancellationToken.IsCancellationRequested) 
        {
          logger.LogInformation("Thumbnail check cancelled, stopping new task creation");
          break;
        }

        try
        {
          await semaphore.WaitAsync(cancellationToken);

          // Starte die Prüfung als Task und behalte Referenz
          var task = Task.Run(async () =>
          {
            try
            {
              // Check cancellation at start of task
              if (cancellationToken.IsCancellationRequested) return;
              
              var status = await CheckThumbnailAsync(httpClient, item, cancellationToken);

              if (status == ThumbnailStatus.Success)
                Interlocked.Increment(ref successCount);
              else if (status == ThumbnailStatus.DeadLink)
                Interlocked.Increment(ref deadCount);
              else if (status == ThumbnailStatus.Timeout)
                Interlocked.Increment(ref errorCount); // Zähle als Error in Statistik, aber kein ErrorCount am Video
              else
                Interlocked.Increment(ref errorCount);

              var count = Interlocked.Increment(ref processedCount);

              // Aktualisiere den Status alle 10 Elemente
              if (count % 10 == 0 || count == totalCount)
              {
                this._scrapingStatus = $"Checking thumbnails: {count}/{totalCount} ({(count * 100.0 / totalCount):F1}%) - Ok: {successCount}, Dead: {deadCount}, Errors: {errorCount}";
              }

              // Speichere die Änderungen alle 50 Elemente
              if (count % 50 == 0 || count == totalCount)
              {
                if (!cancellationToken.IsCancellationRequested)
                {
                  await context.SaveChangesAsync(cancellationToken);
                  logger.LogInformation($"Progress: {count}/{totalCount} items checked - Ok: {successCount}, Dead: {deadCount}, Errors: {errorCount}");
                }
              }
            }
            catch (OperationCanceledException)
            {
              // Expected when cancelled, don't log as error
              logger.LogDebug($"Thumbnail check cancelled for video {item.Id}");
            }
            catch (Exception ex)
            {
              if (!cancellationToken.IsCancellationRequested)
              {
                logger.LogError(ex, $"Error checking thumbnail for video {item.Id}");
                Interlocked.Increment(ref errorCount);
              }
            }
            finally
            {
              semaphore.Release();
            }
          }, cancellationToken);

          runningTasks.Add(task);

          // Moderate Verzögerung zwischen Task-Starts (500ms)
          await Task.Delay(500, cancellationToken);
        }
        catch (OperationCanceledException)
        {
          semaphore.Release();
          logger.LogInformation("Thumbnail check cancelled during task creation");
          break;
        }
        catch (Exception ex)
        {
          semaphore.Release();
          logger.LogError(ex, "Error starting thumbnail check task");
        }
      }

      // Warte auf alle laufenden Tasks oder bis Cancellation
      try
      {
        // Gib den Tasks maximal 10 Sekunden nach Cancellation zum Beenden
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
          cts.CancelAfter(TimeSpan.FromSeconds(10));
          await Task.WhenAll(runningTasks).ConfigureAwait(false);
        }
      }
      catch (OperationCanceledException)
      {
        logger.LogInformation("Waiting for running thumbnail checks to complete after cancellation");
      }
      catch (Exception ex)
      {
        logger.LogError(ex, "Error waiting for thumbnail check tasks");
      }

      // Abschließende Speicherung nur wenn nicht cancelled
      if (!cancellationToken.IsCancellationRequested)
      {
        await context.SaveChangesAsync(cancellationToken);
        logger.LogInformation($"Finished checking thumbnails. Summary: Total: {totalCount}, Ok: {successCount}, Dead: {deadCount}, Errors: {errorCount}");
        this._scrapingStatus = $"✓ Finished checking {totalCount} thumbnails. Ok: {successCount}, Dead: {deadCount}, Errors: {errorCount}";
      }
      else
      {
        logger.LogInformation($"Thumbnail check cancelled. Processed: {processedCount}/{totalCount}, Ok: {successCount}, Dead: {deadCount}, Errors: {errorCount}");
        this._scrapingStatus = $"Thumbnail check stopped. Processed: {processedCount}/{totalCount}";
      }
    }

    private enum ThumbnailStatus
    {
      Success,
      DeadLink,
      Error,
      Timeout  // Neuer Status für Timeouts
    }

    private async Task<ThumbnailStatus> CheckThumbnailAsync(HttpClient httpClient, DbVideoItem item, CancellationToken cancellationToken)
    {
      try
      {
        // Verwende HEAD-Anfrage statt GET, um Bandbreite zu sparen
        var request = new HttpRequestMessage(HttpMethod.Head, item.Thumbnail);
        var res = await httpClient.SendAsync(request, cancellationToken);

        if (!res.IsSuccessStatusCode)
        {
          if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
          {
            // Nur bei 404 den ErrorCount erhöhen (eindeutig totes Bild)
            item.ErrorCount = (item.ErrorCount ?? 0) + 1;
            logger.LogInformation($"Dead thumbnail found for video {item.Id}: {item.Title}");
            return ThumbnailStatus.DeadLink;
          }
          else
          {
            logger.LogWarning($"HTTP {(int)res.StatusCode} for video {item.Id}: {res.StatusCode}");
            return ThumbnailStatus.Error;
          }
        }
        else
        {
          return ThumbnailStatus.Success;
        }
      }
      catch (TaskCanceledException)
      {
        // Timeout - KEINEN ErrorCount erhöhen, könnte temporär sein
        logger.LogDebug($"Timeout checking thumbnail for video {item.Id}: {item.Title} - No error count increase");
        return ThumbnailStatus.Timeout;
      }
      catch (HttpRequestException httpEx)
      {
        // Netzwerkfehler - KEINEN ErrorCount erhöhen, könnte temporär sein
        logger.LogWarning($"Network error for video {item.Id}: {httpEx.Message} - No error count increase");
        return ThumbnailStatus.Timeout;
      }
      catch (Exception ex)
      {
        // Unerwarteter Fehler
        logger.LogError(ex, $"Unexpected error checking video {item.Id}");
        return ThumbnailStatus.Error;
      }
    }

    public async Task DeleteErrorItems(CancellationToken cancellationToken = default)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var registry = serviceProvider.GetRequiredService<IScraperRegistry>();

      var errorItems = await context.VideoItems
          .Where(v => v.ErrorCount > 0)
          .ToListAsync(cancellationToken);

      var totalCount = errorItems.Count;
      int currentCount = 0, deadCount = 0, aliveCount = 0, unknownCount = 0, consecutiveUnknown = 0;
      var aborted = false;

      using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
      httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");

      foreach (var item in errorItems)
      {
        if (cancellationToken.IsCancellationRequested)
          break;

        currentCount++;
        this._currentVideoThumbnail = item.Thumbnail;
        this._currentVideoTitle = item.Title;
        this._scrapingStatus = $"Verifying error items: {currentCount}/{totalCount} - Ok: {aliveCount}, Dead: {deadCount}, Errors: {unknownCount}";

        var availability = await CheckVideoAvailability(httpClient, registry, item, cancellationToken);
        switch (availability)
        {
          case VideoAvailability.Dead:
            deadCount++;
            consecutiveUnknown = 0;
            context.VideoItems.Remove(item);
            break;
          case VideoAvailability.Alive:
            // Video funktioniert wieder - Fehlerzaehler zuruecksetzen statt loeschen
            aliveCount++;
            consecutiveUnknown = 0;
            item.ErrorCount = 0;
            break;
          default:
            // Nicht eindeutig (Timeout, 403/429/5xx, Exception) - behalten
            unknownCount++;
            consecutiveUnknown++;
            break;
        }

        if (consecutiveUnknown >= 5)
        {
          // Vermutlich Rate-Limit/Sperre oder Netzproblem - lieber abbrechen als weiter raten
          logger.LogWarning("Aborting error item verification after {Count} consecutive inconclusive checks", consecutiveUnknown);
          aborted = true;
          break;
        }

        if (currentCount % 20 == 0)
          await context.SaveChangesAsync(cancellationToken);

        await Task.Delay(1500, cancellationToken);
      }

      cancellationToken.ThrowIfCancellationRequested();
      await context.SaveChangesAsync(cancellationToken);
      logger.LogInformation("Error item verification finished: {Checked}/{Total} checked, {Dead} deleted, {Alive} reset, {Unknown} kept (inconclusive){Aborted}",
        currentCount, totalCount, deadCount, aliveCount, unknownCount, aborted ? ", ABORTED" : "");

      this._scrapingStatus = aborted
        ? $"⚠ Aborted after {consecutiveUnknown} inconclusive checks (rate limit?) - Ok: {aliveCount}, Dead: {deadCount}, Errors: {unknownCount}"
        : $"✓ Finished verifying {totalCount} error items - Ok: {aliveCount}, Dead: {deadCount}, Errors: {unknownCount}";
      await Task.Delay(5000, cancellationToken);
    }

    private enum VideoAvailability
    {
      Alive,
      Dead,
      Unknown
    }

    // Zweistufige Pruefung vor dem Loeschen:
    // 1. Videoseite per HTTP abrufen: 404/410 = eindeutig tot, andere Fehler = unklar.
    // 2. Seite erreichbar: ueber den Scraper der jeweiligen Site eine Quelle aufloesen.
    //    Quelle gefunden = lebt, keine Quelle = tot, Exception = unklar.
    private async Task<VideoAvailability> CheckVideoAvailability(HttpClient httpClient, IScraperRegistry registry, DbVideoItem item, CancellationToken cancellationToken)
    {
      if (string.IsNullOrEmpty(item.Link))
        return VideoAvailability.Unknown;

      var scraper = registry.GetScraperForSite(item.Site);
      if (scraper == null)
        return VideoAvailability.Unknown;

      try
      {
        using var response = await httpClient.GetAsync(item.Link, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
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
