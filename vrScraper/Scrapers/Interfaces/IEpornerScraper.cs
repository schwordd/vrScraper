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
