using vrScraper.DB;
using vrScraper.DB.Models;

namespace vrScraper.Scrapers.Interfaces
{
  public interface IVideoScraper
  {
    string SiteName { get; }
    string DisplayName { get; }
    bool IsExperimental { get; }
    void Initialize();
    Task<VideoSource?> GetSource(DbVideoItem item, VrScraperContext context);
    Dictionary<string, string> GetProxyHeaders();
    void StartScraping(int start, int count);
    void StopScraping();
    bool ScrapingInProgress { get; }
    string ScrapingStatus { get; }
    string? CurrentVideoThumbnail { get; }
    string? CurrentVideoTitle { get; }
    /// <summary>Last processed videos, newest last. Scrapers without history show only the current video.</summary>
    IReadOnlyList<RecentVideo> RecentVideos =>
      string.IsNullOrEmpty(CurrentVideoThumbnail) || string.IsNullOrEmpty(CurrentVideoTitle)
        ? [] : [new RecentVideo(CurrentVideoThumbnail!, CurrentVideoTitle!)];
    bool IsScheduledScraping { get; set; }

    bool SupportsRescrape { get; }
    bool SupportsDeadThumbnailCheck { get; }
    bool SupportsDeleteErrors { get; }
    Task StartRescrape();
    Task StartDeadThumbnailCheck();
    Task StartDeleteErrors();
  }

  /// <summary>A processed video for the progress strip.</summary>
  public record RecentVideo(string Thumbnail, string Title);
}
