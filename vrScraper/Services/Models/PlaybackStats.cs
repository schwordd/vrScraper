namespace vrScraper.Services.Models
{
  /// <summary>
  /// Aggregated playback analytics computed live from PlaybackEvents.
  /// A "session" is a time-cluster of playback events split by an idle gap.
  /// </summary>
  public class PlaybackStats
  {
    public int GapMinutes { get; set; }

    // Headline KPIs
    public int SessionCount { get; set; }
    public long TotalVideosOpened { get; set; }
    public double AvgVideosPerSession { get; set; }
    public double TotalWatchHours { get; set; }
    public double AvgSessionMinutes { get; set; }
    public double MaxSessionMinutes { get; set; }
    public int ActiveDays { get; set; }
    public DateTime? FirstLocal { get; set; }
    public DateTime? LastLocal { get; set; }
    public int TotalEvents { get; set; }

    // Distributions
    public List<DistBucket> VideosPerSessionDist { get; set; } = new();
    public List<TimeBucket> ByHour { get; set; } = new();     // 0..23 (all present)
    public List<TimeBucket> ByWeekday { get; set; } = new();  // Mon..Sun
    public List<TimeBucket> ByMonth { get; set; } = new();    // chronological
    public List<HeatCell> Heatmap { get; set; } = new();      // 7 x 24
    public int HeatmapMax { get; set; }

    // Calendar (one entry per day across the period, capped at 1 year)
    public List<DayActivity> Calendar { get; set; } = new();
  }

  public class DistBucket
  {
    public string Label { get; set; } = "";
    public int Count { get; set; }
  }

  public class TimeBucket
  {
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public int Sessions { get; set; }
    public long Videos { get; set; }
    public double WatchHours { get; set; }
    public bool Dim { get; set; }
  }

  public class HeatCell
  {
    public int Weekday { get; set; } // 0 = Mon .. 6 = Sun
    public int Hour { get; set; }    // 0..23
    public int Sessions { get; set; }
    public double WatchHours { get; set; }
  }

  public class DayActivity
  {
    public DateTime Date { get; set; } // local date (midnight)
    public int Sessions { get; set; }
    public long Videos { get; set; }
    public double WatchHours { get; set; }
  }
}
