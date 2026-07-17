using Microsoft.EntityFrameworkCore;
using vrScraper.DB;
using vrScraper.Services.Interfaces;
using vrScraper.Services.Models;

namespace vrScraper.Services
{
  public class PlaybackStatsService : IPlaybackStatsService
  {
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PlaybackStatsService> _logger;

    private static readonly string[] MonthShort =
      { "", "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };
    private static readonly string[] WeekdayShort =
      { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

    public PlaybackStatsService(IServiceScopeFactory scopeFactory, ILogger<PlaybackStatsService> logger)
    {
      _scopeFactory = scopeFactory;
      _logger = logger;
    }

    public async Task<PlaybackStats> ComputeStats(int gapMinutes = 60)
    {
      if (gapMinutes < 1) gapMinutes = 1;
      var stats = new PlaybackStats { GapMinutes = gapMinutes };

      try
      {
        using var scope = _scopeFactory.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

        // Ordered, minimal projection. SessionId is ignored on purpose so that
        // pre-feature events (no SessionId) also count — same single user.
        var events = await ctx.PlaybackEvents
          .OrderBy(e => e.UtcTimestamp).ThenBy(e => e.Id)
          .Select(e => new EvRow { VideoId = e.VideoId, Ts = e.UtcTimestamp })
          .ToListAsync();

        stats.TotalEvents = events.Count;
        if (events.Count == 0)
          return stats;

        // --- Sessionize by idle gap ---
        var gap = TimeSpan.FromMinutes(gapMinutes);
        var sessions = new List<Session>();
        Session? cur = null;
        DateTime prevUtc = default;

        foreach (var ev in events)
        {
          var utc = DateTime.SpecifyKind(ev.Ts, DateTimeKind.Utc);
          if (cur == null || (utc - prevUtc) > gap)
          {
            cur = new Session { StartUtc = utc, EndUtc = utc };
            cur.Videos.Add(ev.VideoId);
            sessions.Add(cur);
          }
          else
          {
            cur.EndUtc = utc;
            cur.Videos.Add(ev.VideoId);
          }
          prevUtc = utc;
        }

        // --- Session-level metrics (local time) ---
        var rows = sessions.Select(s => new SessionRow
        {
          StartLocal = s.StartUtc.ToLocalTime(),
          LenMinutes = (s.EndUtc - s.StartUtc).TotalMinutes,
          VideoCount = s.Videos.Count
        }).ToList();

        stats.SessionCount = rows.Count;
        stats.TotalVideosOpened = rows.Sum(r => (long)r.VideoCount);
        stats.AvgVideosPerSession = Math.Round(rows.Average(r => r.VideoCount), 1);
        stats.TotalWatchHours = Math.Round(rows.Sum(r => r.LenMinutes) / 60.0, 1);
        stats.AvgSessionMinutes = Math.Round(rows.Average(r => r.LenMinutes), 1);
        stats.MaxSessionMinutes = Math.Round(rows.Max(r => r.LenMinutes), 1);
        stats.ActiveDays = rows.Select(r => r.StartLocal.Date).Distinct().Count();
        stats.FirstLocal = rows.Min(r => r.StartLocal);
        stats.LastLocal = rows.Max(r => r.StartLocal);

        // --- Videos-per-session distribution ---
        stats.VideosPerSessionDist = new List<DistBucket>
        {
          new() { Label = "≤10",     Count = rows.Count(r => r.VideoCount <= 10) },
          new() { Label = "11–50",   Count = rows.Count(r => r.VideoCount >= 11 && r.VideoCount <= 50) },
          new() { Label = "51–150",  Count = rows.Count(r => r.VideoCount >= 51 && r.VideoCount <= 150) },
          new() { Label = "151–300", Count = rows.Count(r => r.VideoCount >= 151 && r.VideoCount <= 300) },
          new() { Label = ">300",    Count = rows.Count(r => r.VideoCount > 300) },
        };

        // --- By hour of day (0..23, all present) ---
        var byHour = rows.GroupBy(r => r.StartLocal.Hour)
          .ToDictionary(g => g.Key, g => g);
        for (int h = 0; h < 24; h++)
        {
          byHour.TryGetValue(h, out var g);
          stats.ByHour.Add(new TimeBucket
          {
            Key = h.ToString("00"),
            Label = h.ToString("00"),
            Dim = h % 2 != 0,
            Sessions = g?.Count() ?? 0,
            Videos = g?.Sum(r => (long)r.VideoCount) ?? 0,
            WatchHours = Math.Round((g?.Sum(r => r.LenMinutes) ?? 0) / 60.0, 1)
          });
        }

        // --- By weekday (Mon..Sun) ---
        for (int wd = 0; wd < 7; wd++)
        {
          var g = rows.Where(r => MondayIndex(r.StartLocal.DayOfWeek) == wd).ToList();
          stats.ByWeekday.Add(new TimeBucket
          {
            Key = WeekdayShort[wd],
            Label = WeekdayShort[wd],
            Sessions = g.Count,
            Videos = g.Sum(r => (long)r.VideoCount),
            WatchHours = Math.Round(g.Sum(r => r.LenMinutes) / 60.0, 1)
          });
        }

        // --- By month (chronological) ---
        stats.ByMonth = rows
          .GroupBy(r => new { r.StartLocal.Year, r.StartLocal.Month })
          .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month)
          .Select(g => new TimeBucket
          {
            Key = $"{g.Key.Year}-{g.Key.Month:00}",
            Label = MonthShort[g.Key.Month],
            Sessions = g.Count(),
            Videos = g.Sum(r => (long)r.VideoCount),
            WatchHours = Math.Round(g.Sum(r => r.LenMinutes) / 60.0, 1)
          }).ToList();

        // --- Heatmap weekday x hour (session starts) ---
        var heatLookup = rows
          .GroupBy(r => (Wd: MondayIndex(r.StartLocal.DayOfWeek), Hr: r.StartLocal.Hour))
          .ToDictionary(g => g.Key, g => (Sessions: g.Count(), Hours: g.Sum(r => r.LenMinutes) / 60.0));
        int heatMax = 0;
        for (int wd = 0; wd < 7; wd++)
          for (int h = 0; h < 24; h++)
          {
            heatLookup.TryGetValue((wd, h), out var cell);
            if (cell.Sessions > heatMax) heatMax = cell.Sessions;
            stats.Heatmap.Add(new HeatCell
            {
              Weekday = wd,
              Hour = h,
              Sessions = cell.Sessions,
              WatchHours = Math.Round(cell.Hours, 1)
            });
          }
        stats.HeatmapMax = heatMax;

        // --- Calendar: one entry per day across the period, capped at 1 year ---
        var byDay = rows
          .GroupBy(r => r.StartLocal.Date)
          .ToDictionary(g => g.Key, g => (
            Sessions: g.Count(),
            Videos: g.Sum(r => (long)r.VideoCount),
            Hours: g.Sum(r => r.LenMinutes) / 60.0));

        var lastDay = rows.Max(r => r.StartLocal).Date;
        var firstDay = rows.Min(r => r.StartLocal).Date;
        // never span more than 1 year
        var earliestAllowed = lastDay.AddDays(-364);
        if (firstDay < earliestAllowed) firstDay = earliestAllowed;

        for (var d = firstDay; d <= lastDay; d = d.AddDays(1))
        {
          byDay.TryGetValue(d, out var v);
          stats.Calendar.Add(new DayActivity
          {
            Date = d,
            Sessions = v.Sessions,
            Videos = v.Videos,
            WatchHours = Math.Round(v.Hours, 1)
          });
        }
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "ComputeStats failed");
      }

      return stats;
    }

    private static int MondayIndex(DayOfWeek d) => ((int)d + 6) % 7; // Mon=0 .. Sun=6

    private struct EvRow { public long VideoId; public DateTime Ts; }

    private class Session
    {
      public DateTime StartUtc;
      public DateTime EndUtc;
      public HashSet<long> Videos = new();
    }

    private struct SessionRow
    {
      public DateTime StartLocal;
      public double LenMinutes;
      public int VideoCount;
    }
  }
}
