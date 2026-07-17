using vrScraper.Services.Models;

namespace vrScraper.Services.Interfaces
{
  public interface IPlaybackStatsService
  {
    /// <summary>
    /// Computes playback analytics live from the PlaybackEvents table.
    /// Sessions are formed by splitting the ordered event stream whenever the
    /// idle gap between two consecutive events exceeds <paramref name="gapMinutes"/>.
    /// </summary>
    Task<PlaybackStats> ComputeStats(int gapMinutes = 60);
  }
}
