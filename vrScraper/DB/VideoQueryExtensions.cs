using vrScraper.DB.Models;

namespace vrScraper.DB
{
  /// <summary>
  /// Shared filters for direct database queries on videos. UI lists do NOT use these - they read
  /// IVideoService.GetVideoItems(), which already contains only visible videos.
  /// "Is this video known?" checks in the scrapers must stay unfiltered, otherwise hidden or merged
  /// videos would be added again by the next scrape.
  /// </summary>
  public static class VideoQueryExtensions
  {
    /// <summary>
    /// Videos worth sending requests to the site for (rescrape, thumbnail check): not hidden by the user and
    /// not removed online. Merged copies are included - their tags feed the combined video.
    /// </summary>
    public static IQueryable<DbVideoItem> WorthScraping(this IQueryable<DbVideoItem> videos) =>
      videos.Where(v => v.HiddenUtc == null && v.RemovedOnlineUtc == null);

    /// <summary>
    /// Videos whose online status should still be checked: everything except tombstones already known to be
    /// removed. Hidden videos are included so they are cleaned up once they disappear online.
    /// </summary>
    public static IQueryable<DbVideoItem> NotRemovedOnline(this IQueryable<DbVideoItem> videos) =>
      videos.Where(v => v.RemovedOnlineUtc == null);
  }
}
