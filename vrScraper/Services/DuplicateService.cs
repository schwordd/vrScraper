using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using vrScraper.DB;
using vrScraper.DB.Models;
using vrScraper.Scrapers.Interfaces;
using vrScraper.Services.Interfaces;
using vrScraper.Services.Models;

namespace vrScraper.Services
{
  /// <summary>
  /// Duplicate detection via perceptual hashes of thumbnail frames.
  /// Eporner offers 15 frames per video spread over its runtime; a re-upload of the same video has nearly
  /// identical frames at the same positions - independent of title, tags or the chosen preview image.
  /// </summary>
  public class DuplicateService(ILogger<DuplicateService> logger, IServiceProvider serviceProvider, IVideoService videoService) : IDuplicateService
  {
    private const string Site = "eporner.com";

    /// <summary>Frames that are hashed per video (small size, ~5 KB each).</summary>
    public static readonly int[] Frames = [4, 8, 12];

    /// <summary>Parallel downloads - the CDN handles hundreds of thumbnails per second from a browser.</summary>
    private const int Workers = 6;
    private const int MaxDelayMs = 60_000;
    private const int MaxConsecutiveFailures = 10;
    private const int FlushEvery = 100;

    // .../thumbs/static4/1/19/191/19197556/5_240.jpg -> base ".../19197556/"
    private static readonly Regex ThumbPattern = new(@"^(?<base>https?://[^?#]+/\d+/)\d+(?:_\d+)?\.jpg$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HttpClient ImageClient = CreateImageClient();

    private bool _hashingInProgress;
    private string _hashingStatus = string.Empty;
    private CancellationTokenSource? _cts;

    public bool HashingInProgress => _hashingInProgress;
    public string HashingStatus => _hashingStatus;

    private static HttpClient CreateImageClient()
    {
      var client = new HttpClient(ResilientHttp.CreateHandler()) { Timeout = TimeSpan.FromSeconds(20) };
      client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
      client.DefaultRequestHeaders.Accept.ParseAdd("image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
      client.DefaultRequestHeaders.Referrer = new Uri("https://www.eporner.com/");
      return client;
    }

    /// <summary>URL of a frame in the small size, derived from the stored thumbnail URL.</summary>
    public static string? FrameUrl(string? thumbnail, int frame)
    {
      if (string.IsNullOrEmpty(thumbnail)) return null;
      var m = ThumbPattern.Match(thumbnail);
      return m.Success ? $"{m.Groups["base"].Value}{frame}.jpg" : null;
    }

    // ------------------------------------------------------------------ hashing

    private readonly object _hashingStartLock = new();

    /// <summary>Atomic check-and-set, so a button press during a pipeline run can't start a second run.</summary>
    private bool TryBeginHashing()
    {
      lock (_hashingStartLock)
      {
        if (_hashingInProgress) return false;
        _hashingInProgress = true;
        return true;
      }
    }

    public void StartHashing()
    {
      if (!TryBeginHashing()) return;
      _cts?.Dispose();
      _cts = new CancellationTokenSource();
      var token = _cts.Token;
      _hashingStatus = "Starting...";

      Task.Run(async () =>
      {
        try
        {
          await RunHashing(token);
        }
        catch (OperationCanceledException)
        {
          logger.LogInformation("Thumbnail hashing stopped");
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "Thumbnail hashing failed");
          _hashingStatus = $"⚠ Hashing failed: {ex.Message}";
          await Task.Delay(8000, CancellationToken.None);
        }
        finally
        {
          _hashingInProgress = false;
          _hashingStatus = string.Empty;
        }
      });
    }

    public void StopHashing() => _cts?.Cancel();

    public bool HashingByPipeline { get; private set; }

    public async Task RunHashingAsync(CancellationToken ct)
    {
      if (!TryBeginHashing()) return; // laeuft bereits (z. B. per Button gestartet)
      HashingByPipeline = true;
      try
      {
        await RunHashing(ct);
      }
      finally
      {
        _hashingInProgress = false;
        HashingByPipeline = false;
        _hashingStatus = string.Empty;
      }
    }

    public async Task<int> CountSuggestions(CancellationToken ct = default) =>
      (await FindDuplicates(10, ct)).Count;

    /// <summary>Setting (default on): after a scrape, merge groups that are certain duplicates automatically.</summary>
    public const string AutoMergeSettingKey = "Duplicates:AutoMergeAfterScrape";

    public async Task<(int AutoMerged, int ToReview)> AutoMergeAndCount(CancellationToken ct = default)
    {
      var groups = await FindDuplicates(10, ct);
      var enabled = serviceProvider.GetRequiredService<ISettingService>().GetSettingValue(AutoMergeSettingKey) != "false";
      if (!enabled) return (0, groups.Count);

      // Behalten wird das vorgeschlagene Video (bei bestehender Gruppe deren behaltenes), automatischer Titel
      var safe = groups.Where(g => g.IsAutoMergeSafe).ToList();
      if (safe.Count == 0) return (0, groups.Count);
      var batch = safe.Select(g => (KeepId: g.Videos[0].Id, DuplicateIds: g.Videos.Skip(1).Select(v => v.Id).ToList())).ToList();
      var merged = await MergeGroups(batch, null, ct);
      logger.LogInformation("Auto-merge after scrape: {Merged} certain duplicate group(s) merged, {Review} left to review", merged, groups.Count - merged);
      return (merged, groups.Count - merged);
    }

    private enum FetchResult { Ok, NotFound, Throttled, Failed }

    private async Task RunHashing(CancellationToken ct)
    {
      List<(long Id, string? Thumbnail)> todo;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        todo = (await context.VideoItems.AsNoTracking()
            .Where(v => v.Site == Site && v.FramesHashedUtc == null)
            .OrderByDescending(v => v.Id)
            .Select(v => new { v.Id, v.Thumbnail })
            .ToListAsync(ct))
          .Select(v => (v.Id, v.Thumbnail)).ToList();
      }

      logger.LogInformation("Thumbnail hashing: {Count} videos to process with {Workers} workers", todo.Count, Workers);

      var queue = new ConcurrentQueue<(long Id, string? Thumbnail)>(todo);
      var stateLock = new object();
      var flushGate = new SemaphoreSlim(1, 1);
      var pendingHashes = new List<DbVideoFrameHash>();
      var pendingDone = new List<long>();
      int done = 0, hashedVideos = 0, noImage = 0, retryLater = 0;
      int consecutiveThrottled = 0, consecutiveFailed = 0;
      var backoffMs = 0.0;                    // gemeinsame Pause nach Drosselung/Fehlern
      var pauseUntil = DateTime.MinValue;     // alle Worker warten bis dahin
      string? abortReason = null;

      using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      var token = abortCts.Token;

      async Task FlushPendingAsync(bool force)
      {
        List<DbVideoFrameHash> hashes;
        List<long> doneIds;
        lock (stateLock)
        {
          if (pendingDone.Count == 0 || (!force && pendingDone.Count < FlushEvery)) return;
          hashes = [.. pendingHashes];
          doneIds = [.. pendingDone];
          pendingHashes.Clear();
          pendingDone.Clear();
        }
        await flushGate.WaitAsync(CancellationToken.None);
        try { await FlushAsync(hashes, doneIds); }
        finally { flushGate.Release(); }
      }

      void RegisterOutcome(FetchResult result)
      {
        lock (stateLock)
        {
          switch (result)
          {
            case FetchResult.Ok:
            case FetchResult.NotFound:
              consecutiveThrottled = consecutiveFailed = 0;
              backoffMs = backoffMs < 500 ? 0 : backoffMs * 0.8;
              return;
            case FetchResult.Throttled:
              consecutiveThrottled++;
              backoffMs = Math.Min(MaxDelayMs, Math.Max(2000, backoffMs * 2));
              logger.LogWarning("Thumbnail CDN throttling - all workers pause {Delay} ms", (int)backoffMs);
              break;
            default:
              consecutiveFailed++;
              backoffMs = Math.Min(MaxDelayMs, Math.Max(1000, backoffMs * 1.5));
              break;
          }
          pauseUntil = DateTime.UtcNow.AddMilliseconds(backoffMs);
          if (consecutiveThrottled >= MaxConsecutiveFailures || consecutiveFailed >= MaxConsecutiveFailures)
          {
            abortReason ??= consecutiveThrottled >= MaxConsecutiveFailures ? "CDN rate limit" : "CDN not reachable";
            abortCts.Cancel();
          }
        }
      }

      async Task Worker()
      {
        while (!token.IsCancellationRequested && queue.TryDequeue(out var item))
        {
          var (id, thumbnail) = item;
          var current = Interlocked.Increment(ref done);
          _hashingStatus = $"Hashing thumbnails: {current}/{todo.Count} - Ok: {hashedVideos}, Dead: {noImage}, Errors: {retryLater}";

          if (FrameUrl(thumbnail, Frames[0]) == null)
          {
            // Kein auswertbares Thumbnail-Format - nicht wieder versuchen
            Interlocked.Increment(ref noImage);
            lock (stateLock) pendingDone.Add(id);
            continue;
          }

          var hashes = new List<DbVideoFrameHash>();
          var postpone = false;
          foreach (var frame in Frames)
          {
            DateTime waitUntil;
            lock (stateLock) waitUntil = pauseUntil;
            var wait = waitUntil - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
              await Task.Delay(wait, token);

            var (result, bytes) = await FetchAsync(FrameUrl(thumbnail, frame)!, token);
            RegisterOutcome(result);

            if (result == FetchResult.Ok)
            {
              long? hash = null;
              try
              {
                hash = PerceptualHash.Compute(bytes!);
              }
              catch (Exception ex)
              {
                // Ein kaputtes Bild darf nie den ganzen Lauf beenden
                logger.LogWarning("Could not hash frame {Frame} of video {Id}: {Message}", frame, id, ex.Message);
              }
              if (hash.HasValue)
                hashes.Add(new DbVideoFrameHash { VideoId = id, FrameIndex = frame, Hash = hash.Value });
            }
            else if (result != FetchResult.NotFound)
            {
              postpone = true; // naechster Lauf versucht dieses Video erneut
              break;
            }
          }

          if (postpone)
          {
            Interlocked.Increment(ref retryLater);
            continue;
          }

          if (hashes.Count > 0)
            Interlocked.Increment(ref hashedVideos);
          else
            Interlocked.Increment(ref noImage);
          lock (stateLock)
          {
            pendingHashes.AddRange(hashes);
            pendingDone.Add(id);
          }
          await FlushPendingAsync(force: false);
        }
      }

      try
      {
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Task.Run(Worker, CancellationToken.None)));
      }
      catch (OperationCanceledException) when (abortReason != null || ct.IsCancellationRequested)
      {
        // Abbruch (Stop oder Drosselung) - Ergebnisse werden unten gesichert
      }
      finally
      {
        // Auch bei Stop/Fehler: bisherige Ergebnisse sichern
        await FlushPendingAsync(force: true);
      }

      if (abortReason != null)
      {
        logger.LogWarning("Thumbnail hashing aborted: {Reason}", abortReason);
        _hashingStatus = $"⚠ Aborted ({abortReason}) after {done}/{todo.Count} - progress is saved, start again later";
        // Als Pipeline-Schritt nicht als erledigt melden - sonst gilt z. B. Full refresh Schritt 6 als fertig
        if (HashingByPipeline)
          throw new InvalidOperationException($"Thumbnail hashing aborted ({abortReason}) after {done}/{todo.Count} - progress is saved, continue later");
        await Task.Delay(8000, CancellationToken.None);
        return;
      }
      ct.ThrowIfCancellationRequested();

      logger.LogInformation("Thumbnail hashing finished: {Hashed} hashed, {NoImage} without image, {Retry} to retry", hashedVideos, noImage, retryLater);
      _hashingStatus = $"✓ Hashing finished - Ok: {hashedVideos}, Dead: {noImage}, Errors: {retryLater}";
      await Task.Delay(5000, CancellationToken.None);
    }

    private static async Task<(FetchResult, byte[]?)> FetchAsync(string url, CancellationToken ct)
    {
      try
      {
        using var response = await ImageClient.GetAsync(url, ct);
        if (response.IsSuccessStatusCode)
          return (FetchResult.Ok, await response.Content.ReadAsByteArrayAsync(ct));
        return response.StatusCode switch
        {
          HttpStatusCode.NotFound or HttpStatusCode.Gone => (FetchResult.NotFound, null),
          HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => (FetchResult.Throttled, null),
          _ => (FetchResult.Failed, null)
        };
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
      {
        return (FetchResult.Failed, null);
      }
    }

    private async Task FlushAsync(List<DbVideoFrameHash> hashes, List<long> doneIds)
    {
      if (doneIds.Count == 0) return;

      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      await using var tx = await context.Database.BeginTransactionAsync();

      // Falls ein frueherer, abgebrochener Lauf schon Hashes fuer diese Videos geschrieben hat
      await context.VideoFrameHashes.Where(h => doneIds.Contains(h.VideoId)).ExecuteDeleteAsync();
      context.VideoFrameHashes.AddRange(hashes);
      await context.SaveChangesAsync();

      var now = DateTime.UtcNow;
      await context.VideoItems.Where(v => doneIds.Contains(v.Id))
        .ExecuteUpdateAsync(s => s.SetProperty(v => v.FramesHashedUtc, now));

      await tx.CommitAsync();
      hashes.Clear();
      doneIds.Clear();
    }

    public async Task<(int Hashed, int Total)> GetHashProgress()
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var total = await context.VideoItems.CountAsync(v => v.Site == Site);
      var hashed = await context.VideoItems.CountAsync(v => v.Site == Site && v.FramesHashedUtc != null);
      return (hashed, total);
    }

    // ------------------------------------------------------------------ duplicate search

    public async Task<List<DuplicateGroup>> FindDuplicates(int maxDistance, CancellationToken ct = default)
    {
      List<DbVideoFrameHash> allHashes;
      HashSet<(long, long)> ignored;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        allHashes = await context.VideoFrameHashes.AsNoTracking().ToListAsync(ct);
        ignored = (await context.DuplicateIgnores.AsNoTracking().Select(i => new { i.VideoIdA, i.VideoIdB }).ToListAsync(ct))
          .Select(i => (i.VideoIdA, i.VideoIdB)).ToHashSet();
      }

      var videos = (await videoService.GetVideoItems()).ToDictionary(v => v.Id);

      // Pro Video ein festes Array [Frame 4, 8, 12]
      var byVideo = allHashes
        .Where(h => videos.ContainsKey(h.VideoId))
        .GroupBy(h => h.VideoId)
        .Select(g =>
        {
          var arr = new long[Frames.Length];
          var mask = 0;
          foreach (var h in g)
          {
            var idx = Array.IndexOf(Frames, h.FrameIndex);
            if (idx < 0) continue;
            arr[idx] = h.Hash;
            mask |= 1 << idx;
          }
          return (Id: g.Key, Hashes: arr, Mask: mask, Seconds: videos[g.Key].Duration.TotalSeconds);
        })
        .Where(x => x.Mask != 0)
        .ToArray();

      return await Task.Run(() =>
      {
        var pairs = new ConcurrentBag<(int A, int B, double AvgDistance, bool Strong, bool AutoSafe)>();
        Parallel.For(0, byVideo.Length, new ParallelOptions { CancellationToken = ct }, i =>
        {
          var a = byVideo[i];
          for (var j = i + 1; j < byVideo.Length; j++)
          {
            var b = byVideo[j];

            // Laufzeit muss passen (+-20 %) - unterschiedlich lange Teile desselben Drehs sind keine Dubletten
            if (a.Seconds > 0 && b.Seconds > 0 && Math.Max(a.Seconds, b.Seconds) / Math.Min(a.Seconds, b.Seconds) > 1.2)
              continue;

            var common = a.Mask & b.Mask;
            if (common == 0) continue;

            int compared = 0, matched = 0, distSum = 0;
            for (var f = 0; f < Frames.Length; f++)
            {
              if ((common & (1 << f)) == 0) continue;
              compared++;
              var d = PerceptualHash.Distance(a.Hashes[f], b.Hashes[f]);
              if (d <= maxDistance)
              {
                matched++;
                distSum += d;
              }
            }

            // Mindestens 2 uebereinstimmende Frames - oder 1, wenn nur einer vergleichbar ist (dann strenger)
            var isMatch = compared >= 2
              ? matched >= 2
              : matched == 1 && distSum <= maxDistance / 2;
            if (!isMatch) continue;

            var key = a.Id < b.Id ? (a.Id, b.Id) : (b.Id, a.Id);
            if (ignored.Contains(key)) continue;

            // "Sicher": alle 3 Frames vergleichbar und gleich, kein Schwarzbild, Laufzeit +-5 s.
            // Schwaechere Treffer sind oft nur dasselbe Studio-Set mit anderer Darstellerin.
            var strong = compared == Frames.Length && matched == Frames.Length
              && a.Seconds > 0 && b.Seconds > 0 && Math.Abs(a.Seconds - b.Seconds) <= 5
              && !a.Hashes.Contains(0) && !b.Hashes.Contains(0);

            // Fuer das automatische Zusammenfuehren noch strenger: Bilder nahezu identisch, Laufzeit +-2 s
            var avgDistance = (double)distSum / matched;
            var autoSafe = strong && avgDistance <= 3 && Math.Abs(a.Seconds - b.Seconds) <= 2;

            pairs.Add((i, j, avgDistance, strong, autoSafe));
          }
        });

        bool ContainsIgnoredPair(List<long> ids)
        {
          for (var x = 0; x < ids.Count; x++)
            for (var y = x + 1; y < ids.Count; y++)
              if (ignored.Contains(ids[x] < ids[y] ? (ids[x], ids[y]) : (ids[y], ids[x])))
                return true;
          return false;
        }

        // Paare zu Gruppen zusammenfassen (Union-Find)
        var parent = Enumerable.Range(0, byVideo.Length).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        var best = new Dictionary<int, double>();
        foreach (var (a, b, dist, _, _) in pairs)
        {
          var ra = Find(a);
          var rb = Find(b);
          if (ra != rb) parent[ra] = rb;
        }

        // Zweites Union-Find nur ueber sichere Paare: Gruppe ist sicher, wenn alle Mitglieder darueber verbunden sind
        var strongParent = Enumerable.Range(0, byVideo.Length).ToArray();
        int FindStrong(int x) { while (strongParent[x] != x) x = strongParent[x] = strongParent[strongParent[x]]; return x; }
        foreach (var (a, b, _, strong, _) in pairs)
        {
          if (!strong) continue;
          var ra = FindStrong(a);
          var rb = FindStrong(b);
          if (ra != rb) strongParent[ra] = rb;
        }

        // Drittes Union-Find fuer das automatische Zusammenfuehren nach einem Scrape
        var autoParent = Enumerable.Range(0, byVideo.Length).ToArray();
        int FindAuto(int x) { while (autoParent[x] != x) x = autoParent[x] = autoParent[autoParent[x]]; return x; }
        foreach (var (a, b, _, _, autoSafe) in pairs)
        {
          if (!autoSafe) continue;
          var ra = FindAuto(a);
          var rb = FindAuto(b);
          if (ra != rb) autoParent[ra] = rb;
        }

        foreach (var (a, _, dist, _, _) in pairs)
        {
          var root = Find(a);
          best[root] = best.TryGetValue(root, out var cur) ? Math.Min(cur, dist) : dist;
        }

        return pairs
          .SelectMany(p => new[] { p.A, p.B })
          .Distinct()
          .GroupBy(Find)
          .Select(g => new DuplicateGroup
          {
            // Erstes Video = Vorschlag zum Behalten (Aufloesung > FPS > Bitrate > Laufzeit > Views)
            Videos = DuplicateMerger.RankForKeep(g.Select(i => videos[byVideo[i].Id])),
            BestDistance = best[g.Key],
            // Ein als "keine Dublette" markiertes Paar kann ueber ein drittes Video in dieselbe Gruppe geraten - dann nie "sicher"
            IsConfident = g.Select(FindStrong).Distinct().Count() == 1 && !ContainsIgnoredPair(g.Select(i => byVideo[i].Id).ToList()),
            IsAutoMergeSafe = g.Select(FindAuto).Distinct().Count() == 1 && !ContainsIgnoredPair(g.Select(i => byVideo[i].Id).ToList())
          })
          .Select(g =>
          {
            // Enthaelt die Gruppe schon eine gemergte Gruppe: deren Video bleibt das behaltene (stabile ID),
            // die neuen Videos kommen nur dazu
            var existing = g.Videos.Where(v => v.MergedCopyCount > 0).OrderByDescending(v => v.MergedCopyCount).FirstOrDefault();
            if (existing != null)
            {
              g.ExtendsMergedGroup = true;
              g.Videos.Remove(existing);
              g.Videos.Insert(0, existing);
            }
            return g;
          })
          .OrderByDescending(g => g.ExtendsMergedGroup)
          .ThenBy(g => g.BestDistance)
          .ThenByDescending(g => g.Videos.Count)
          .ToList();
      }, ct);
    }

    // ------------------------------------------------------------------ merging

    public async Task MergeGroup(long keepId, IReadOnlyList<long> duplicateIds, string? preferredTitle = null)
    {
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        await DuplicateMerger.MergeAsync(context, keepId, duplicateIds);
        if (!string.IsNullOrWhiteSpace(preferredTitle))
          await context.VideoItems.Where(v => v.Id == keepId).ExecuteUpdateAsync(s => s.SetProperty(v => v.PreferredTitle, preferredTitle));
      }
      logger.LogInformation("Merged {Count} duplicate(s) into video {KeepId}: {Ids}", duplicateIds.Count, keepId, string.Join(", ", duplicateIds));
      await RefreshAfterMergeChange(duplicateIds.Append(keepId).ToList());
    }

    public async Task<int> MergeGroups(IReadOnlyList<(long KeepId, List<long> DuplicateIds)> groups, IProgress<int>? progress = null, CancellationToken ct = default)
    {
      var done = 0;
      var affected = new List<long>();
      try
      {
        foreach (var (keepId, duplicateIds) in groups)
        {
          ct.ThrowIfCancellationRequested();
          using (var scope = serviceProvider.CreateScope())
          {
            var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
            await DuplicateMerger.MergeAsync(context, keepId, duplicateIds);
          }
          logger.LogInformation("Merged {Count} duplicate(s) into video {KeepId}: {Ids}", duplicateIds.Count, keepId, string.Join(", ", duplicateIds));
          affected.Add(keepId);
          affected.AddRange(duplicateIds);
          done++;
          progress?.Report(done);
        }
      }
      catch (OperationCanceledException)
      {
        // Bereits gemergte Gruppen bleiben gemergt - unten trotzdem einmal neu laden
      }
      finally
      {
        logger.LogInformation("Bulk merge: {Done} of {Total} group(s) merged", done, groups.Count);
        // Einmal am Ende neu laden statt nach jeder Gruppe (Tabs/Watchlists neu aufbauen ist teuer)
        if (affected.Count > 0)
          await RefreshAfterMergeChange(affected);
      }
      return done;
    }

    public async Task SetPreferredTitle(long keptId, string? title)
    {
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var value = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        await context.VideoItems.Where(v => v.Id == keptId).ExecuteUpdateAsync(s => s.SetProperty(v => v.PreferredTitle, value));
      }
      await videoService.RefreshVideos([keptId]);
    }

    public async Task<List<MergedGroup>> GetMergedGroups()
    {
      var all = await videoService.GetAllVideoItemsIncludingMerged();
      var byId = all.ToDictionary(v => v.Id);
      return all
        .Where(v => v.DuplicateOfId != null && byId.ContainsKey(v.DuplicateOfId.Value))
        .GroupBy(v => v.DuplicateOfId!.Value)
        .Select(g => new MergedGroup { Kept = byId[g.Key], Copies = DuplicateMerger.RankForKeep(g) })
        .OrderByDescending(g => g.Kept.Id)
        .ToList();
    }

    public async Task Unmerge(long videoId)
    {
      long? formerKeep;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        formerKeep = await context.VideoItems.Where(v => v.Id == videoId).Select(v => v.DuplicateOfId).FirstOrDefaultAsync();
        await DuplicateMerger.UnmergeAsync(context, videoId);
      }
      // Unmerge = "war keine Dublette": nie wieder mit der Gruppe vorschlagen, sonst mergt "Merge all sure" es erneut
      if (formerKeep.HasValue)
      {
        List<long> group;
        using (var scope = serviceProvider.CreateScope())
        {
          var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
          group = await context.VideoItems.Where(v => v.DuplicateOfId == formerKeep.Value).Select(v => v.Id).ToListAsync();
        }
        group.Add(formerKeep.Value);
        await SplitGroup([videoId], group);
      }
      logger.LogInformation("Unmerged video {Id}", videoId);
      await RefreshAfterMergeChange(formerKeep.HasValue ? [videoId, formerKeep.Value] : [videoId]);
    }

    public async Task MakeKept(long videoId)
    {
      long? formerKeep;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        formerKeep = await context.VideoItems.Where(v => v.Id == videoId).Select(v => v.DuplicateOfId).FirstOrDefaultAsync();
        await DuplicateMerger.MakeKeptAsync(context, videoId);
      }
      logger.LogInformation("Video {Id} is now the kept video of its group", videoId);
      await RefreshAfterMergeChange(formerKeep.HasValue ? [videoId, formerKeep.Value] : [videoId]);
    }

    public async Task RefreshQuality(IReadOnlyList<long> videoIds, CancellationToken ct = default)
    {
      var eporner = serviceProvider.GetRequiredService<IEpornerScraper>();
      foreach (var id in videoIds)
      {
        ct.ThrowIfCancellationRequested();
        var video = await videoService.GetVideoById(id);
        if (video == null || !video.Site.Equals("eporner.com", StringComparison.OrdinalIgnoreCase))
          continue;
        // Anfragen an www.eporner.com laufen ueber die zentrale Bremse (ResilientHttp)
        await eporner.RefreshQualityInfo(id, ct);
      }
    }

    private async Task RefreshAfterMergeChange(IReadOnlyCollection<long> affectedIds)
    {
      // Nur die betroffenen Gruppen neu laden + zusammenrechnen (statt aller Videos), Watchlists neu laden
      await videoService.RefreshVideos(affectedIds);
      await serviceProvider.GetRequiredService<ITabService>().Initialize();
    }

    public Task IgnoreGroup(IReadOnlyList<long> videoIds)
    {
      var ids = videoIds.Distinct().ToList();
      var pairs = new List<(long, long)>();
      for (var i = 0; i < ids.Count; i++)
        for (var j = i + 1; j < ids.Count; j++)
          pairs.Add((ids[i], ids[j]));
      return IgnorePairs(pairs);
    }

    public Task SplitGroup(IReadOnlyList<long> splitOffIds, IReadOnlyList<long> remainingIds) =>
      // Nur die Paare ZWISCHEN den Teilen ignorieren - innerhalb jedes Teils bleiben es Dubletten
      IgnorePairs(splitOffIds.SelectMany(a => remainingIds.Where(b => b != a).Select(b => (a, b))).ToList());

    private async Task IgnorePairs(IReadOnlyCollection<(long, long)> pairs)
    {
      if (pairs.Count == 0) return;
      var normalized = pairs.Select(p => p.Item1 < p.Item2 ? p : (p.Item2, p.Item1)).ToHashSet();
      var ids = normalized.SelectMany(p => new[] { p.Item1, p.Item2 }).Distinct().ToList();

      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var existing = (await context.DuplicateIgnores.AsNoTracking()
          .Where(i => ids.Contains(i.VideoIdA) && ids.Contains(i.VideoIdB))
          .Select(i => new { i.VideoIdA, i.VideoIdB }).ToListAsync())
        .Select(i => (i.VideoIdA, i.VideoIdB)).ToHashSet();

      foreach (var (a, b) in normalized.Where(p => !existing.Contains(p)))
        context.DuplicateIgnores.Add(new DbDuplicateIgnore { VideoIdA = a, VideoIdB = b, CreatedUtc = DateTime.UtcNow });

      await context.SaveChangesAsync();
    }
  }
}
