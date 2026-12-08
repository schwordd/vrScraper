using vrScraper.DB;
using vrScraper.DB.Models;
using vrScraper.Scrapers.ParsingModels;

namespace vrScraper.Scrapers.Interfaces
{
    public interface IEpornerScraper : IVideoScraper
  {
    Task<(VideoPlayerSettings PlayerSettings, List<string> CategoryTags, List<string> SoftTags, List<string> Stars, AdditionalVideoDetails VideoDetails)> GetDetails(DbVideoItem item, CancellationToken cancellationToken = default);
    Task<Quality?> GetBestVideoQuality(DbVideoItem item, VideoPlayerSettings settings);
    Task ReparseInformations(CancellationToken cancellationToken = default);
    Task RemoveDeadByPicture(CancellationToken cancellationToken = default);
    Task DeleteErrorItems(CancellationToken cancellationToken = default);
    void StartRemoveByDeadPicture();
    void StartDeleteErrorItems();
    void StartReparseInformations();

    // Maintenance pipelines
    /// <summary>"Scrape": new videos fully enriched (details, actresses, fingerprints) + status sync. Also used nightly.</summary>
    void StartScrapePipeline();
    /// <summary>
    /// "Full refresh": status sync, complete catalog comparison, details of missing videos, actress directory,
    /// every existing video again, fingerprints. Very long; continues an open run unless startOver.
    /// stopAfterHours stops it automatically like the Stop button.
    /// </summary>
    void StartFullRefresh(bool startOver, double? stopAfterHours);
    /// <summary>Open/paused run and counts for the duration warning.</summary>
    Task<FullRefreshState> GetFullRefreshState();
    /// <summary>Current pipeline step ("Step 2/5: Actress detection"), empty when no pipeline runs.</summary>
    string PipelineStep { get; }

    // Official API v2
    void StartApiScrapeNew(int daysBack);
    void StartApiStatusSync();
    void StartApiRescrape();

    /// <summary>
    /// Loads fps (API) and bitrate (video page) of a video and stores them. Values that cannot be
    /// determined (site unreachable, rate limit) stay unchanged.
    /// </summary>
    Task<(int? Fps, int? BitrateKbps)> RefreshQualityInfo(long videoId, CancellationToken ct = default);
  }
}
