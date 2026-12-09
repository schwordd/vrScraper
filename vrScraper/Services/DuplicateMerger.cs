using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using vrScraper.DB;
using vrScraper.DB.Models;

namespace vrScraper.Services
{
  /// <summary>
  /// Database operations for merged duplicates. Shared by the duplicates page (merge/unmerge) and by every
  /// place that deletes videos (a kept video that disappears is replaced by its best merged copy).
  /// </summary>
  public static class DuplicateMerger
  {
    /// <summary>
    /// Ranks videos for "which one to keep": higher resolution, higher fps, higher bitrate, clearly longer,
    /// then site views. Unknown values (null) rank below known ones.
    /// </summary>
    public static List<DbVideoItem> RankForKeep(IEnumerable<DbVideoItem> videos) =>
      videos
        .OrderByDescending(v => (long)(v.Width ?? 0) * (v.Height ?? 0))
        .ThenByDescending(v => v.Fps ?? 0)
        .ThenByDescending(v => v.BitrateKbps ?? 0)
        // Laufzeit in 5-Sekunden-Schritten, damit Rundungsunterschiede nicht entscheiden
        .ThenByDescending(v => (long)(v.Duration.TotalSeconds / 5))
        .ThenByDescending(v => v.Views ?? 0)
        .ThenBy(v => v.Id)
        .ToList();

    /// <summary>What a kept video looks like with its copies combined - shown before merging and used after.</summary>
    public sealed class CombinedView
    {
      public string Title { get; init; } = "";
      public string? NormalizedTitle { get; init; }
      public bool TitleIsManual { get; init; }
      public List<DbStar> Stars { get; init; } = [];
      public List<DbTag> Tags { get; init; } = [];
      public long Views { get; init; }
      public double? SiteRating { get; init; }
      /// <summary>Sum of known votes of all members (null if none known).</summary>
      public int? RatingCount { get; init; }
      /// <summary>Earliest known upload of the group (the original release).</summary>
      public DateTime? UploadedUtc { get; init; }
      public bool Liked { get; init; }
      public long PlayCount { get; init; }
      public int FallbackCopies { get; init; }
    }

    /// <summary>
    /// Combines a kept video with its copies: union of tags/actresses, best title (manual choice or consensus),
    /// summed views, vote-weighted rating and summed votes, earliest upload date, personal data as after a merge.
    /// <paramref name="members"/> contains the kept video and all copies.
    /// </summary>
    public static CombinedView Combine(DbVideoItem keep, IReadOnlyList<DbVideoItem> members, string? preferredTitle = null)
    {
      var stars = members.SelectMany(m => m.Stars ?? []).GroupBy(s => s.Id).Select(g => g.First()).ToList();
      var tags = members.SelectMany(m => m.Tags ?? []).GroupBy(t => t.Id).Select(g => g.First()).ToList();

      var manual = preferredTitle ?? keep.PreferredTitle;
      string title;
      string? normalized;
      if (!string.IsNullOrWhiteSpace(manual))
      {
        title = manual;
        normalized = manual;
      }
      else
      {
        (title, normalized) = PickGroupTitle(members, stars.Select(s => s.Name));
      }

      // Bewertung gewichtet nach Stimmen (bzw. Views-Schaetzung, solange keine Stimmenzahl bekannt ist)
      var rated = members.Where(m => m.SiteRating.HasValue).ToList();
      double? rating = null;
      if (rated.Count > 0)
      {
        var weight = rated.Sum(m => Math.Max(0.01, RatingScore.Votes(m)));
        rating = rated.Sum(m => m.SiteRating!.Value * Math.Max(0.01, RatingScore.Votes(m))) / weight;
      }
      var counted = members.Where(m => m.RatingCount.HasValue).ToList();

      return new CombinedView
      {
        Title = title,
        NormalizedTitle = normalized,
        TitleIsManual = !string.IsNullOrWhiteSpace(manual),
        Stars = stars,
        Tags = tags,
        Views = members.Sum(m => m.Views ?? 0),
        SiteRating = rating,
        RatingCount = counted.Count > 0 ? counted.Sum(m => m.RatingCount!.Value) : null,
        UploadedUtc = members.Where(m => m.UploadedUtc.HasValue).Select(m => m.UploadedUtc).Min(),
        Liked = members.Any(m => m.Liked),
        PlayCount = members.Sum(m => m.PlayCount),
        FallbackCopies = members.Count - 1
      };
    }

    /// <summary>"8K", "6K", "5K", "4K" or "1440p" from the real width/height; null if unknown.</summary>
    public static string? ResolutionLabel(DbVideoItem v)
    {
      if (v.Width is not > 0 || v.Height is not > 0) return null;
      return v.Width.Value switch
      {
        >= 7680 => "8K",
        >= 5760 => "6K",
        >= 5120 => "5K",
        >= 3840 => "4K",
        _ => $"{v.Height}p"
      };
    }

    /// <summary>
    /// Picks the best title of a duplicate group by consensus: words that appear in many copies' titles score,
    /// a title naming one of the group's actresses gets a bonus, titles that were mangled by decoding
    /// (obfuscated originals like "Ἇṥ†ἕṝἴᾶ") get a penalty. Returns (Title, NormalizedTitle) of the winner.
    /// </summary>
    public static (string Title, string? NormalizedTitle) PickGroupTitle(IReadOnlyList<DbVideoItem> members, IEnumerable<string> starNames)
    {
      static string Display(DbVideoItem v) => string.IsNullOrWhiteSpace(v.NormalizedTitle) ? v.Title : v.NormalizedTitle!;
      static HashSet<string> Tokens(string s) =>
        System.Text.RegularExpressions.Regex.Matches(s.ToLowerInvariant(), @"[\p{L}\p{Nd}]{2,}")
          .Select(m => m.Value).ToHashSet();

      var tokenSets = members.Select(m => Tokens(Display(m))).ToList();
      var frequency = tokenSets.SelectMany(t => t).GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
      var stars = starNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.ToLowerInvariant()).ToList();
      var starWords = stars.SelectMany(s => s.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToHashSet();

      double Score(int i)
      {
        var member = members[i];
        var display = Display(member).ToLowerInvariant();
        var tokens = tokenSets[i];
        double score = tokens.Sum(t => frequency[t] - 1);         // Konsens: Woerter, die andere Kopien teilen
        if (stars.Any(s => display.Contains(s))) score += 3;    // nennt die Darstellerin
        if (tokens.Count < 2) score -= 3;                        // zu duerftig ("Budding", "T J")

        // Original verschleiert (viele Nicht-ASCII-Buchstaben): nur bestrafen, wenn die Entschluesselung
        // danebenging - also unbekannte Woerter wie "Stil", "Udding", "Ussy" uebrig bleiben.
        // Sauber entschluesselte Titel ("Kloe Love") werden nicht benachteiligt.
        // Runes statt chars: Zeichen wie "𝚕𝚊𝚝𝚒𝚗𝚊" liegen ausserhalb der BMP und bestehen aus zwei
        // char-Haelften, die char.IsLetter nicht als Buchstaben erkennt
        var letters = member.Title.EnumerateRunes().Where(System.Text.Rune.IsLetter).ToList();
        var obfuscated = letters.Count > 0 && letters.Count(r => r.Value > 127) > letters.Count / 3;
        if (obfuscated && DecodeQuality(tokens) < 0.9) score -= 8;
        return score;
      }

      // Anteil der Woerter, die echt aussehen: Woerterbuch, Name einer Darstellerin der Gruppe oder Zahl
      double DecodeQuality(HashSet<string> tokens)
      {
        if (tokens.Count == 0) return 0;
        var known = tokens.Count(t =>
          t.All(char.IsDigit)
          || vrScraper.Normalization.CharacterMappings.WordDictionary.Contains(t)
          || starWords.Contains(t));
        return (double)known / tokens.Count;
      }

      var best = Enumerable.Range(0, members.Count)
        .OrderByDescending(Score)
        .ThenByDescending(i => tokenSets[i].Count)
        .First();
      return (members[best].Title, members[best].NormalizedTitle);
    }

    /// <summary>
    /// Merges <paramref name="duplicateIds"/> into <paramref name="keepId"/>: personal data (like, play count,
    /// rating, history, engagement, tab/watchlist membership) moves to the kept video, the duplicates are
    /// hidden via DuplicateOfId. Runs in one transaction.
    /// </summary>
    public static async Task MergeAsync(VrScraperContext context, long keepId, IReadOnlyCollection<long> duplicateIds)
    {
      var dupIds = duplicateIds.Where(id => id != keepId).Distinct().ToList();
      if (dupIds.Count == 0) return;

      await using var tx = await context.Database.BeginTransactionAsync();

      var keep = await context.VideoItems.FirstAsync(v => v.Id == keepId);
      // Der Context kann das Video schon (veraltet) im Tracker haben - z. B. direkt nach PromoteFallback
      await context.Entry(keep).ReloadAsync();
      if (keep.DuplicateOfId != null)
        throw new InvalidOperationException($"Video {keepId} is itself merged into {keep.DuplicateOfId}");

      var dups = await context.VideoItems.Where(v => dupIds.Contains(v.Id)).ToListAsync();
      foreach (var dup in dups)
        await context.Entry(dup).ReloadAsync();

      // --- Persoenliche Daten auf das behaltene Video
      foreach (var dup in dups)
      {
        keep.Liked |= dup.Liked;
        keep.Disliked |= dup.Disliked;
        keep.PlayCount += dup.PlayCount;
        keep.PlayDurationEst += dup.PlayDurationEst;
        if (dup.LocalRating.HasValue && (!keep.LocalRating.HasValue || dup.LocalRating > keep.LocalRating))
          keep.LocalRating = dup.LocalRating;
        if (dup.LastPlayedUtc.HasValue && (!keep.LastPlayedUtc.HasValue || dup.LastPlayedUtc > keep.LastPlayedUtc))
          keep.LastPlayedUtc = dup.LastPlayedUtc;

        // Uebertragen, nicht kopieren - sonst zaehlen Statistiken doppelt, falls das Mergen aufgehoben wird
        dup.Liked = false;
        dup.Disliked = false;
        dup.PlayCount = 0;
        dup.PlayDurationEst = TimeSpan.Zero;
        dup.LocalRating = null;
        dup.DuplicateOfId = keepId;
      }
      if (keep.Liked) keep.Disliked = false;

      // Videos, die bereits in eine der Dubletten gemergt waren, zeigen jetzt direkt auf das behaltene
      await context.VideoItems.Where(v => v.DuplicateOfId != null && dupIds.Contains(v.DuplicateOfId.Value))
        .ExecuteUpdateAsync(s => s.SetProperty(v => v.DuplicateOfId, keepId));

      await context.SaveChangesAsync();

      // --- Wiedergabeverlauf
      await context.PlaybackEvents.Where(e => dupIds.Contains(e.VideoId))
        .ExecuteUpdateAsync(s => s.SetProperty(e => e.VideoId, keepId));

      // --- Engagement (1:1 pro Video): zusammenrechnen
      var engagements = await context.VideoEngagements.Where(e => e.VideoId == keepId || dupIds.Contains(e.VideoId)).ToListAsync();
      var dupEngagements = engagements.Where(e => e.VideoId != keepId).ToList();
      if (dupEngagements.Count > 0)
      {
        var keepEngagement = engagements.FirstOrDefault(e => e.VideoId == keepId);
        if (keepEngagement == null)
        {
          keepEngagement = new DbVideoEngagement { VideoId = keepId };
          context.VideoEngagements.Add(keepEngagement);
        }
        foreach (var e in dupEngagements)
        {
          keepEngagement.OpenCount += e.OpenCount;
          keepEngagement.ScrubEventCount += e.ScrubEventCount;
          keepEngagement.BackwardScrubCount += e.BackwardScrubCount;
          keepEngagement.ScrubCoveragePercent = Math.Max(keepEngagement.ScrubCoveragePercent, e.ScrubCoveragePercent);
          if (e.LastSessionUtc.HasValue && (!keepEngagement.LastSessionUtc.HasValue || e.LastSessionUtc > keepEngagement.LastSessionUtc))
            keepEngagement.LastSessionUtc = e.LastSessionUtc;
        }
        context.VideoEngagements.RemoveRange(dupEngagements);
        await context.SaveChangesAsync();
      }

      // --- Tabs / Watchlists: Video-ID-Listen umschreiben
      await ReplaceInTabsAsync(context, dupIds.ToHashSet(), keepId);

      await tx.CommitAsync();
    }

    /// <summary>Makes a merged video visible again (personal data stays on the previously kept video).</summary>
    public static async Task UnmergeAsync(VrScraperContext context, long videoId)
    {
      await context.VideoItems.Where(v => v.Id == videoId)
        .ExecuteUpdateAsync(s => s.SetProperty(v => v.DuplicateOfId, (long?)null));
    }

    /// <summary>
    /// Makes a merged copy the kept video of its group: the previous kept video and all other copies are
    /// merged into it (personal data moves along).
    /// </summary>
    public static async Task MakeKeptAsync(VrScraperContext context, long newKeepId)
    {
      var newKeep = await context.VideoItems.AsNoTracking().FirstAsync(v => v.Id == newKeepId);
      if (newKeep.DuplicateOfId == null) return; // ist schon das behaltene Video
      // Online entfernt oder ausgeblendet: als behaltenes Video waere die ganze Gruppe unsichtbar
      if (newKeep.RemovedOnlineUtc != null || newKeep.HiddenUtc != null)
        throw new InvalidOperationException("This copy is removed online or hidden and cannot become the kept video.");

      var oldKeepId = newKeep.DuplicateOfId.Value;
      await context.VideoItems.Where(v => v.Id == newKeepId)
        .ExecuteUpdateAsync(s => s.SetProperty(v => v.DuplicateOfId, (long?)null));

      var others = await context.VideoItems.AsNoTracking()
        .Where(v => v.DuplicateOfId == oldKeepId && v.Id != newKeepId)
        .Select(v => v.Id).ToListAsync();

      await MergeAsync(context, newKeepId, others.Append(oldKeepId).ToList());
    }

    /// <summary>
    /// Call before deleting a video: if other videos are merged into it, the best of them becomes the new
    /// kept video and receives its personal data. Returns the promoted video id or null.
    /// </summary>
    public static async Task<long?> PromoteFallbackAsync(VrScraperContext context, long videoId)
    {
      var copies = await context.VideoItems.AsNoTracking().Where(v => v.DuplicateOfId == videoId).ToListAsync();
      // Nachruecken darf nur eine Kopie, die online noch existiert und nicht ausgeblendet ist
      var live = copies.Where(c => c.RemovedOnlineUtc == null && c.HiddenUtc == null).ToList();
      if (live.Count == 0) return null;

      var promoted = RankForKeep(live).First();
      await context.VideoItems.Where(v => v.Id == promoted.Id)
        .ExecuteUpdateAsync(s => s.SetProperty(v => v.DuplicateOfId, (long?)null));

      // Das wegfallende Video samt aller uebrigen Kopien (auch online entfernte) in das nachgerueckte mergen
      await MergeAsync(context, promoted.Id, copies.Where(f => f.Id != promoted.Id).Select(f => f.Id).Append(videoId).ToList());
      return promoted.Id;
    }

    public enum RemovedOnlineResult { Deleted, KeptAsTombstone }

    /// <summary>
    /// The site removed a video. It is only deleted when nothing of the user hangs on it: no duplicate group and
    /// no personal data (liked/disliked, played, rated, playback history, engagement, in a tab list).
    /// Otherwise it stays as invisible tombstone - inside a group title, tags and actresses remain part of the
    /// combined video, and if it was the kept video, the best live copy takes its place first.
    /// </summary>
    public static async Task<RemovedOnlineResult> HandleRemovedOnlineAsync(VrScraperContext context, long videoId)
    {
      var video = await context.VideoItems.AsNoTracking().FirstOrDefaultAsync(v => v.Id == videoId);
      if (video == null) return RemovedOnlineResult.Deleted;

      var hasCopies = await context.VideoItems.AnyAsync(v => v.DuplicateOfId == videoId);
      if (video.DuplicateOfId == null && !hasCopies && !await HasPersonalDataAsync(context, video))
      {
        // Verknuepfungen (Tags, Stars, Hashes, Engagement) loeschen per Cascade mit
        await context.VideoItems.Where(v => v.Id == videoId).ExecuteDeleteAsync();
        return RemovedOnlineResult.Deleted;
      }

      if (hasCopies)
        await PromoteFallbackAsync(context, videoId); // ohne lebende Kopie bleibt die Gruppe (unsichtbar) stehen

      var now = DateTime.UtcNow;
      await context.VideoItems.Where(v => v.Id == videoId)
        .ExecuteUpdateAsync(s => s.SetProperty(v => v.RemovedOnlineUtc, now));
      return RemovedOnlineResult.KeptAsTombstone;
    }

    /// <summary>
    /// True when the user ever interacted with the video - such a video must never be deleted automatically.
    /// Hidden videos count too: the row must stay, otherwise a later scrape would add the video again.
    /// </summary>
    public static async Task<bool> HasPersonalDataAsync(VrScraperContext context, DbVideoItem video)
    {
      if (video.Liked || video.Disliked || video.PlayCount > 0 || video.LocalRating.HasValue || video.LastPlayedUtc.HasValue
          || video.HiddenUtc.HasValue)
        return true;
      if (await context.PlaybackEvents.AnyAsync(e => e.VideoId == video.Id))
        return true;
      if (await context.VideoEngagements.AnyAsync(e => e.VideoId == video.Id))
        return true;

      var id = video.Id.ToString();
      var tabs = await context.Tabs.AsNoTracking().Select(t => new { t.VideoWhitelist, t.VideoBlacklist }).ToListAsync();
      return tabs.Any(t => ContainsId(t.VideoWhitelist) || ContainsId(t.VideoBlacklist));

      bool ContainsId(string? json)
      {
        if (string.IsNullOrEmpty(json) || !json.Contains(id)) return false;
        try { return JsonSerializer.Deserialize<List<string>>(json)?.Contains(id) == true; }
        catch (JsonException) { return false; }
      }
    }

    private static async Task ReplaceInTabsAsync(VrScraperContext context, HashSet<long> fromIds, long toId)
    {
      var from = fromIds.Select(i => i.ToString()).ToHashSet();
      var to = toId.ToString();
      var tabs = await context.Tabs.ToListAsync();
      var changed = false;

      foreach (var tab in tabs)
      {
        var white = Replace(tab.VideoWhitelist);
        if (white != null) { tab.VideoWhitelist = white; changed = true; }
        var black = Replace(tab.VideoBlacklist);
        if (black != null) { tab.VideoBlacklist = black; changed = true; }
      }

      if (changed)
        await context.SaveChangesAsync();

      string? Replace(string? json)
      {
        if (string.IsNullOrEmpty(json)) return null;
        List<string>? ids;
        try { ids = JsonSerializer.Deserialize<List<string>>(json); }
        catch (JsonException) { return null; }
        if (ids == null || !ids.Any(from.Contains)) return null;

        // Reihenfolge erhalten (Watchlists sind sortiert), Doppelte entfernen
        var result = new List<string>();
        foreach (var id in ids.Select(i => from.Contains(i) ? to : i))
          if (!result.Contains(id)) result.Add(id);
        return JsonSerializer.Serialize(result);
      }
    }
  }
}
