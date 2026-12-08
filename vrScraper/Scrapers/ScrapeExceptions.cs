namespace vrScraper.Scrapers
{
  /// <summary>
  /// The site answered 404/410 for a video page: the video is gone for good.
  /// </summary>
  public class VideoNotFoundException(string url, int statusCode)
    : Exception(statusCode == 200
        ? $"Video deleted on the site (page shows removal notice): {url}"
        : $"Video page not found (HTTP {statusCode}): {url}")
  {
    public string Url { get; } = url;
    public int StatusCode { get; } = statusCode;
  }

  /// <summary>
  /// The site answered, but not with the expected page (rate limit, block/challenge page,
  /// server error, changed layout). Transient or unclear - must never be treated as "video dead"
  /// and must never lead to data being overwritten.
  /// </summary>
  public class ScrapeBlockedException(string message) : Exception(message);
}
