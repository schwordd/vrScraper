using System.Collections.Concurrent;
using vrScraper.DB;
using vrScraper.DB.Models;
using vrScraper.Scrapers.Interfaces;

namespace vrScraper.Services
{
  public interface IStreamSourceCache
  {
    /// <summary>
    /// Returns the stream source of a video. A cached source younger than <paramref name="maxAge"/> is reused,
    /// otherwise it is resolved via the scraper (live scrape of the site). Concurrent calls for the same video
    /// share one resolution. <paramref name="forceRefresh"/> skips the cache (e.g. the CDN rejected the cached URL).
    /// </summary>
    Task<VideoSource?> GetAsync(DbVideoItem video, IVideoScraper scraper, VrScraperContext context,
      TimeSpan maxAge, bool forceRefresh = false);

    void Invalidate(long videoId);
  }

  /// <summary>
  /// Caches resolved stream URLs per video. Without it every HTTP range request of the web player / hover preview
  /// triggered a full live scrape (video page + stream lookup) - dozens of requests to the site within seconds.
  /// </summary>
  public class StreamSourceCache(ILogger<StreamSourceCache> logger) : IStreamSourceCache
  {
    private const int CleanupThreshold = 500;
    private static readonly TimeSpan MaxKeep = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<long, (VideoSource Source, DateTime ResolvedUtc)> _cache = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _locks = new();

    public async Task<VideoSource?> GetAsync(DbVideoItem video, IVideoScraper scraper, VrScraperContext context,
      TimeSpan maxAge, bool forceRefresh = false)
    {
      if (!forceRefresh && TryGetFresh(video.Id, maxAge, out var cached))
        return cached;

      var gate = _locks.GetOrAdd(video.Id, _ => new SemaphoreSlim(1, 1));
      await gate.WaitAsync();
      try
      {
        // Waehrend wir gewartet haben, kann eine parallele Anfrage die Quelle schon geholt haben
        if (!forceRefresh && TryGetFresh(video.Id, maxAge, out cached))
          return cached;

        var source = await scraper.GetSource(video, context);
        if (source != null && !string.IsNullOrEmpty(source.Src))
        {
          _cache[video.Id] = (source, DateTime.UtcNow);
          Cleanup();
        }
        else
        {
          _cache.TryRemove(video.Id, out _);
        }

        logger.LogDebug("Stream source for video {Id} resolved ({Result})", video.Id, source == null ? "none" : "ok");
        return source;
      }
      finally
      {
        gate.Release();
      }
    }

    public void Invalidate(long videoId) => _cache.TryRemove(videoId, out _);

    private bool TryGetFresh(long videoId, TimeSpan maxAge, out VideoSource? source)
    {
      if (_cache.TryGetValue(videoId, out var entry) && DateTime.UtcNow - entry.ResolvedUtc < maxAge)
      {
        source = entry.Source;
        return true;
      }
      source = null;
      return false;
    }

    private void Cleanup()
    {
      if (_cache.Count < CleanupThreshold) return;
      var cutoff = DateTime.UtcNow - MaxKeep;
      foreach (var (id, entry) in _cache)
      {
        if (entry.ResolvedUtc < cutoff)
        {
          _cache.TryRemove(id, out _);
          _locks.TryRemove(id, out _);
        }
      }
    }
  }
}
