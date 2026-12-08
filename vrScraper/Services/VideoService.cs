using vrScraper.DB;
using vrScraper.DB.Models;
using vrScraper.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace vrScraper.Services
{
  public class VideoChangedEventArgs : EventArgs
  {
    public DbVideoItem? Video { get; private set; }
    public VideoChangedEventArgs(DbVideoItem? video)
    {
      Video = video;
    }
  }

  public class VideoService(ILogger<VideoService> logger, IServiceProvider serviceProvider) : IVideoService, IDisposable
  {
    private List<DbVideoItem> videoItems = new List<DbVideoItem>();
    // Ohne gemergte Dubletten - das sehen UI, Tabs und VR-Player
    private List<DbVideoItem> visibleItems = new List<DbVideoItem>();
    private readonly ReaderWriterLockSlim _videoLock = new ReaderWriterLockSlim();

    private readonly object dblock = new object();
    private long? currentVideoId;
    private DbVideoItem? currentVideo;
    private DateTime? requestedCurrentVideoItem;


    public DbVideoItem? CurrentLiveVideo => this.currentVideo;

    public delegate void LiveVideoChanged(object sender, VideoChangedEventArgs e);
    public event LiveVideoChanged? OnLiveVideoChanged;

    public async Task Initialize()
    {
      await ReloadVideos();
    }

    public async Task ReloadVideos()
    {
      logger.LogInformation("reloading all video meta data");
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var items = await context.VideoItems
        .Include(a => a.Tags).Include(a => a.Stars)
        .Include(a => a.VideoStars).Include(a => a.VideoTags)
        .Include(a => a.Engagement)
        .AsNoTracking().AsSplitQuery().ToListAsync();

      var merged = AggregateMergedDuplicates(items);

      _videoLock.EnterWriteLock();
      try
      {
        this.videoItems = items;
        this.visibleItems = items.Where(v => v.IsVisible).ToList();
      }
      finally { _videoLock.ExitWriteLock(); }
      logger.LogInformation("all video meta data reloaded ({items} items, {merged} merged duplicates)", items.Count, merged);

    }

    /// <summary>
    /// Reloads only the given videos and everything in their duplicate groups (instead of all videos) and
    /// recombines those groups. Used after merge/unmerge - milliseconds instead of a full reload.
    /// </summary>
    public async Task RefreshVideos(IReadOnlyCollection<long> videoIds)
    {
      if (videoIds.Count == 0) return;

      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      // Gruppen-Kopf jedes betroffenen Videos ermitteln, dann die kompletten Gruppen laden
      var heads = await context.VideoItems.AsNoTracking()
        .Where(v => videoIds.Contains(v.Id))
        .Select(v => v.DuplicateOfId ?? v.Id)
        .ToListAsync();
      var groupIds = heads.Concat(videoIds).Distinct().ToList();

      var fresh = await context.VideoItems
        .Where(v => groupIds.Contains(v.Id) || (v.DuplicateOfId != null && groupIds.Contains(v.DuplicateOfId.Value)))
        .Include(a => a.Tags).Include(a => a.Stars)
        .Include(a => a.VideoStars).Include(a => a.VideoTags)
        .Include(a => a.Engagement)
        .AsNoTracking().AsSplitQuery().ToListAsync();

      // Frisch geladene (noch nicht zusammengerechnete) Objekte -> nur diese Gruppen kombinieren
      AggregateMergedDuplicates(fresh);

      var freshIds = fresh.Select(v => v.Id).ToHashSet();
      var removedIds = videoIds.Where(id => !freshIds.Contains(id)).ToHashSet(); // inzwischen geloescht

      _videoLock.EnterWriteLock();
      try
      {
        // Neue Listen statt In-Place-Aenderung (laufende Iterationen bleiben gueltig)
        var all = videoItems.Where(v => !freshIds.Contains(v.Id) && !removedIds.Contains(v.Id)).Concat(fresh).ToList();
        videoItems = all;
        visibleItems = all.Where(v => v.IsVisible).ToList();
      }
      finally { _videoLock.ExitWriteLock(); }

      logger.LogInformation("Refreshed {Count} video(s) of {Groups} group(s)", fresh.Count, heads.Distinct().Count());
    }

    /// <summary>
    /// Builds the "combined" view of a kept video and its merged duplicates - in memory only, the database rows
    /// stay untouched (so every rescrape keeps working on its own row): union of tags and actresses, the best
    /// available (decoded) title, summed views and a views-weighted site rating.
    /// </summary>
    private static int AggregateMergedDuplicates(List<DbVideoItem> items)
    {
      var byId = items.ToDictionary(v => v.Id);
      var groups = items.Where(v => v.DuplicateOfId != null).GroupBy(v => v.DuplicateOfId!.Value).ToList();

      foreach (var group in groups)
      {
        if (!byId.TryGetValue(group.Key, out var primary))
          continue; // verwaist (Ziel geloescht) - bleibt einfach unsichtbar

        var members = group.Prepend(primary).ToList();
        // Badge zeigt nur abspielbare Fallback-Kopien (online entfernte zaehlen nur fuer Tags/Titel)
        primary.MergedCopyCount = group.Count(c => c.RemovedOnlineUtc == null && c.HiddenUtc == null);

        // Dieselbe Berechnung wie die Merge-Vorschau auf der Duplicates-Seite (vor dem Erweitern der Listen)
        var combined = DuplicateMerger.Combine(primary, members);

        // Tags/Stars: Vereinigung (nach Id), inkl. Junction-Eintraegen fuer die Auto-Detected-Anzeige
        foreach (var dup in group)
        {
          foreach (var tag in dup.Tags.Where(t => primary.Tags.All(p => p.Id != t.Id)).ToList())
          {
            primary.Tags.Add(tag);
            var link = dup.VideoTags?.FirstOrDefault(l => l.TagId == tag.Id);
            if (link != null)
              primary.VideoTags?.Add(new DbVideoTag { VideoId = primary.Id, TagId = tag.Id, IsAutoDetected = link.IsAutoDetected });
          }
          foreach (var star in dup.Stars.Where(s => primary.Stars.All(p => p.Id != s.Id)).ToList())
          {
            primary.Stars.Add(star);
            var link = dup.VideoStars?.FirstOrDefault(l => l.StarId == star.Id);
            if (link != null)
              primary.VideoStars?.Add(new DbVideoStar { VideoId = primary.Id, StarId = star.Id, IsAutoDetected = link.IsAutoDetected });
          }
        }

        // Titel (manuell gewaehlt oder Konsens), Views-Summe, gewichtetes Rating
        primary.Title = combined.Title;
        primary.NormalizedTitle = combined.NormalizedTitle;
        primary.Views = combined.Views;
        if (combined.SiteRating.HasValue)
          primary.SiteRating = combined.SiteRating;
        if (combined.RatingCount.HasValue)
          primary.RatingCount = combined.RatingCount;
        if (combined.UploadedUtc.HasValue)
          primary.UploadedUtc = combined.UploadedUtc;
      }

      return groups.Sum(g => g.Count());
    }

    public void Dispose()
    {
      _videoLock.Dispose();
    }

    public Task<List<DbVideoItem>> GetVideoItems()
    {
      _videoLock.EnterReadLock();
      try { return Task.FromResult(visibleItems); }
      finally { _videoLock.ExitReadLock(); }
    }

    public Task<List<DbVideoItem>> GetAllVideoItemsIncludingMerged()
    {
      _videoLock.EnterReadLock();
      try { return Task.FromResult(videoItems); }
      finally { _videoLock.ExitReadLock(); }
    }

    public Task<DbVideoItem?> GetVideoById(long id)
    {
      _videoLock.EnterReadLock();
      try { return Task.FromResult(videoItems.FirstOrDefault(a => a.Id == id)); }
      finally { _videoLock.ExitReadLock(); }
    }

    public async Task HideVideo(long id)
    {
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var now = DateTime.UtcNow;
        await context.VideoItems.Where(v => v.Id == id).ExecuteUpdateAsync(s => s.SetProperty(v => v.HiddenUtc, now));
      }
      logger.LogInformation("Video {Id} hidden", id);
      await RefreshVideos([id]);
    }

    public async Task UnhideVideo(long id)
    {
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        await context.VideoItems.Where(v => v.Id == id).ExecuteUpdateAsync(s => s.SetProperty(v => v.HiddenUtc, (DateTime?)null));
      }
      logger.LogInformation("Video {Id} restored", id);
      await RefreshVideos([id]);
    }

    public Task<List<DbVideoItem>> GetHiddenVideos()
    {
      _videoLock.EnterReadLock();
      try
      {
        // Gemergte Kopien sind ohnehin unsichtbar - hier nur die vom User ausgeblendeten Videos/Gruppen
        return Task.FromResult(videoItems.Where(v => v.HiddenUtc != null && v.DuplicateOfId == null)
          .OrderByDescending(v => v.HiddenUtc).ToList());
      }
      finally { _videoLock.ExitReadLock(); }
    }

    public Task<DbVideoItem?> ResolveVideo(long id)
    {
      _videoLock.EnterReadLock();
      try
      {
        var video = videoItems.FirstOrDefault(a => a.Id == id);
        // Alte Links (z. B. von HereSphere/DeoVR zwischengespeichert) auf eine gemergte Kopie -> behaltenes Video
        if (video?.DuplicateOfId != null)
          video = videoItems.FirstOrDefault(a => a.Id == video.DuplicateOfId) ?? video;
        return Task.FromResult(video);
      }
      finally { _videoLock.ExitReadLock(); }
    }

    public async Task<List<(DbTag Tag, long Count)>> GetTagInfos()
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      // Aus den sichtbaren Videos im Speicher zaehlen: gemergte Dubletten zaehlen als eine Gruppe,
      // deren Tags die Vereinigung aller Kopien sind
      var counts = CountVisible(v => v.Tags.Select(t => t.Id));

      var tags = await context.Tags
          .Where(t => t.ApprovalStatus == DB.Models.TagApprovalStatus.Approved)
          .ToListAsync();

      return tags
          .Select(t => (Tag: t, Count: counts.GetValueOrDefault(t.Id, 0L)))
          .OrderByDescending(t => t.Count)
          .ToList();
    }

    public async Task<List<(DbStar Star, long Count)>> GetActorInfos()
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var counts = CountVisible(v => v.Stars.Select(s => s.Id));

      var stars = await context.Stars.ToListAsync();

      return stars
          .Select(s => (Star: s, Count: counts.GetValueOrDefault(s.Id, 0L)))
          .OrderByDescending(t => t.Count)
          .ToList();
    }


    private Dictionary<long, long> CountVisible(Func<DbVideoItem, IEnumerable<long>> ids)
    {
      _videoLock.EnterReadLock();
      try
      {
        return visibleItems.SelectMany(v => ids(v).Distinct()).GroupBy(id => id).ToDictionary(g => g.Key, g => (long)g.Count());
      }
      finally { _videoLock.ExitReadLock(); }
    }

    public void SetPlayedVideo(DbVideoItem vid, [System.Runtime.CompilerServices.CallerMemberName] string? caller = null, string? callerSource = null)
    {
      var source = callerSource ?? caller ?? "unknown";
      logger.LogDebug("[TRACK] SetPlayedVideo(vid={VidId}) from {Source}", vid.Id, source);

      lock (dblock)
      {
        // Record previous video if switching to a different one
        if (this.currentVideoId != null && this.currentVideoId != vid.Id && requestedCurrentVideoItem != null)
        {
          TimeSpan watchedTime = DateTime.UtcNow - (DateTime)requestedCurrentVideoItem;

          using var scope = serviceProvider.CreateScope();
          var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
          var prevVideo = context.VideoItems.Find(currentVideoId);

          if (prevVideo != null)
          {
            // Cap PlayDurationEst at video duration (if known)
            if (prevVideo.Duration > TimeSpan.Zero)
              watchedTime = TimeSpan.FromSeconds(Math.Min(watchedTime.TotalSeconds, prevVideo.Duration.TotalSeconds));

            prevVideo.PlayDurationEst += watchedTime;
            prevVideo.PlayCount += 1;
            context.SaveChanges();

            var savedPlayCount = prevVideo.PlayCount;
            var savedPlayDuration = prevVideo.PlayDurationEst;
            var savedId = prevVideo.Id;

            _videoLock.EnterWriteLock();
            try
            {
              var memVid = this.videoItems.FirstOrDefault(a => a.Id == savedId);
              if (memVid != null)
              {
                memVid.PlayCount = savedPlayCount;
                memVid.PlayDurationEst = savedPlayDuration;
              }
            }
            finally { _videoLock.ExitWriteLock(); }

            logger.LogDebug("[TRACK] RECORD: video {VidId} PlayCount={Count}, PlayDurationEst={Est}",
              savedId, savedPlayCount, savedPlayDuration);
          }
        }

        this.currentVideoId = vid.Id;
        this.currentVideo = vid;

        // Update LastPlayedUtc
        {
          using var scope2 = serviceProvider.CreateScope();
          var ctx2 = scope2.ServiceProvider.GetRequiredService<VrScraperContext>();
          var dbVid = ctx2.VideoItems.Find(vid.Id);
          if (dbVid != null) { dbVid.LastPlayedUtc = DateTime.UtcNow; ctx2.SaveChanges(); }
          _videoLock.EnterWriteLock();
          try
          {
            var memVid = this.videoItems.FirstOrDefault(v => v.Id == vid.Id);
            if (memVid != null) memVid.LastPlayedUtc = DateTime.UtcNow;
          }
          finally { _videoLock.ExitWriteLock(); }
        }

        if (OnLiveVideoChanged != null)
        {
          OnLiveVideoChanged(this, new VideoChangedEventArgs(vid));
        }

        this.requestedCurrentVideoItem = DateTime.UtcNow;
      }
    }

    public DbVideoItem LikeVideo(DbVideoItem vid)
    {
      vid.Liked = !vid.Liked;

      if (vid.Liked == false)
      {
        // Keine Aktion mehr für Favorite erforderlich
      }

      if (vid.Liked == true)
      {
        vid.Disliked = false;
      }

      return UpdateLikeDisklikeFav(vid);
    }

    public DbVideoItem DislikeVideo(DbVideoItem vid)
    {
      vid.Disliked = !vid.Disliked;

      if (vid.Disliked == true)
      {
        vid.Liked = false;
        // Keine Aktion mehr für Favorite erforderlich
      }

      return UpdateLikeDisklikeFav(vid);
    }

    public DbVideoItem FavVideo(DbVideoItem vid)
    {
      // Statt Favorite umzuschalten, setzen wir einfach Liked auf true
      vid.Liked = true;
      vid.Disliked = false;

      return UpdateLikeDisklikeFav(vid);
    }

    private DbVideoItem UpdateLikeDisklikeFav(DbVideoItem vid)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var dbVid = context.VideoItems.Where(a => a.Id == vid.Id).Single();

      dbVid.Liked = vid.Liked;
      dbVid.Disliked = vid.Disliked;

      context.SaveChanges();

      _videoLock.EnterWriteLock();
      try
      {
        var memVid = this.videoItems.FirstOrDefault(a => a.Id == vid.Id);
        if (memVid != null)
        {
          memVid.Liked = vid.Liked;
          memVid.Disliked = vid.Disliked;
        }
      }
      finally { _videoLock.ExitWriteLock(); }

      return vid;
    }

    public async Task<bool> UpdateVideoLikeStatus(long id, bool liked)
    {
      try
      {
        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var dbVid = await context.VideoItems.FirstOrDefaultAsync(a => a.Id == id);

        if (dbVid == null)
        {
          return false;
        }

        dbVid.Liked = liked;

        // Wenn ein Video geliked wird, kann es nicht gleichzeitig disliked sein
        if (liked)
        {
          dbVid.Disliked = false;
        }

        await context.SaveChangesAsync();

        // Aktualisieren des Videos im Speicher-Cache
        _videoLock.EnterWriteLock();
        try
        {
          var memVid = this.videoItems.FirstOrDefault(a => a.Id == id);
          if (memVid != null)
          {
            memVid.Liked = liked;
            if (liked)
            {
              memVid.Disliked = false;
            }
          }
        }
        finally { _videoLock.ExitWriteLock(); }

        return true;
      }
      catch (Exception)
      {
        return false;
      }
    }

    // Markiert ein Video als "gesehen", ohne es tatsächlich abzuspielen.
    // "Gesehen" ist im System als PlayCount > 0 definiert (Unwatched-Filter = PlayCount == 0),
    // daher PlayCount auf mindestens 1 anheben und LastPlayedUtc setzen. So taucht z.B.
    // schnell weggeklickter Müll bei aktivem "Unwatched"-Filter nicht erneut auf.
    public async Task<bool> MarkVideoWatched(long id)
    {
      try
      {
        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var dbVid = await context.VideoItems.FirstOrDefaultAsync(a => a.Id == id);

        if (dbVid == null)
          return false;

        if (dbVid.PlayCount < 1)
          dbVid.PlayCount = 1;
        dbVid.LastPlayedUtc = DateTime.UtcNow;

        await context.SaveChangesAsync();

        // Speicher-Cache aktualisieren, damit Filter/Sortierung sofort greifen
        _videoLock.EnterWriteLock();
        try
        {
          var memVid = this.videoItems.FirstOrDefault(a => a.Id == id);
          if (memVid != null)
          {
            if (memVid.PlayCount < 1)
              memVid.PlayCount = 1;
            memVid.LastPlayedUtc = dbVid.LastPlayedUtc;
          }
        }
        finally { _videoLock.ExitWriteLock(); }

        logger.LogInformation("Video {id} als gesehen markiert (PlayCount={count})", id, dbVid.PlayCount);
        return true;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "MarkVideoWatched fehlgeschlagen für Video {id}", id);
        return false;
      }
    }

    public async Task<bool> UpdateVideoRating(long id, double rating)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var video = await context.VideoItems.FindAsync(id);

      if (video == null)
        return false;

      video.LocalRating = rating;
      await context.SaveChangesAsync();

      _videoLock.EnterWriteLock();
      try
      {
        var memVideo = videoItems.FirstOrDefault(v => v.Id == id);
        if (memVideo != null)
        {
          memVideo.LocalRating = rating;
        }
      }
      finally { _videoLock.ExitWriteLock(); }

      logger.LogInformation("Rating for video {id} updated to {rating}", id, rating);
      return true;
    }

    public async Task<bool> UpdateVideoErrorCount(long id)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var video = await context.VideoItems.FindAsync(id);

      if (video == null)
        return false;

      if (video.ErrorCount == null)
        video.ErrorCount = 1;
      else
        video.ErrorCount++;

      await context.SaveChangesAsync();

      // Update video in memory
      _videoLock.EnterWriteLock();
      try
      {
        var memVideo = videoItems.FirstOrDefault(v => v.Id == id);
        if (memVideo != null)
        {
          memVideo.ErrorCount = video.ErrorCount;
        }
      }
      finally { _videoLock.ExitWriteLock(); }

      logger.LogWarning("Fehler für Video-ID {0} erhöht auf {1}", id, video.ErrorCount);
      return true;
    }

    public async Task DeleteVideo(long id)
    {
      DbVideoItem? video;
      _videoLock.EnterReadLock();
      try { video = videoItems.FirstOrDefault(a => a.Id == id); }
      finally { _videoLock.ExitReadLock(); }
      if (video == null) return;

      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      // Gibt es gemergte Kopien, rueckt die beste nach und uebernimmt Like, Verlauf, Watchlists usw.
      var promoted = await DuplicateMerger.PromoteFallbackAsync(context, id);

      var entity = await context.VideoItems.FindAsync(id);
      if (entity != null)
      {
        context.VideoItems.Remove(entity);
        await context.SaveChangesAsync();
      }

      if (promoted != null)
      {
        logger.LogInformation("Video {Id} deleted, merged copy {Promoted} takes its place", id, promoted);
        await ReloadVideos();
        await serviceProvider.GetRequiredService<ITabService>().Initialize();
        return;
      }

      // Neue Listen statt RemoveAll: wer gerade ueber die alte Liste iteriert, bekommt keine
      // "Collection was modified"-Exception
      _videoLock.EnterWriteLock();
      try
      {
        videoItems = videoItems.Where(v => v.Id != id).ToList();
        visibleItems = visibleItems.Where(v => v.Id != id).ToList();
      }
      finally { _videoLock.ExitWriteLock(); }

      logger.LogInformation($"Video with ID {id} deleted");
    }

    public DbVideoItem? FinishCurrentPlayback()
    {
      lock (dblock)
      {
        if (currentVideoId == null || requestedCurrentVideoItem == null || currentVideo == null)
        {
          logger.LogInformation("No active playback to finish");
          return null;
        }

        // Berechne Wiedergabezeit
        TimeSpan watchedTime = DateTime.UtcNow - (DateTime)requestedCurrentVideoItem;

        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var video = context.VideoItems.Find(currentVideoId);

        if (video != null)
        {
          // Cap PlayDurationEst at video duration (if known)
          if (video.Duration > TimeSpan.Zero)
            watchedTime = TimeSpan.FromSeconds(Math.Min(watchedTime.TotalSeconds, video.Duration.TotalSeconds));

          video.PlayDurationEst += watchedTime;
          video.PlayCount += 1;
          context.SaveChanges();

          // Aktualisiere In-Memory-Cache
          _videoLock.EnterWriteLock();
          try
          {
            var memVid = this.videoItems.FirstOrDefault(v => v.Id == currentVideoId);
            if (memVid != null)
            {
              memVid.PlayCount = video.PlayCount;
              memVid.PlayDurationEst = video.PlayDurationEst;
            }
          }
          finally { _videoLock.ExitWriteLock(); }

          logger.LogInformation("Finished playback for video {0}. PlayCount: {1}, Total PlayDuration: {2}",
              video.Id, video.PlayCount, video.PlayDurationEst);
        }

        // Speichere Referenz zum beendeten Video
        var finishedVideo = currentVideo;

        // Setze current video state zurück
        currentVideoId = null;
        currentVideo = null;
        requestedCurrentVideoItem = null;

        OnLiveVideoChanged?.Invoke(this, new VideoChangedEventArgs(null));

        return finishedVideo;
      }
    }

  }
}
