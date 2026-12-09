using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using vrScraper.DB;
using vrScraper.DB.Models;
using vrScraper.Services.Interfaces;

namespace vrScraper.Services
{
  /// <summary>A video shown as visual help next to an actress.</summary>
  public record ActressVideo(long Id, string Title, string? Thumbnail, long Views);

  /// <param name="SiteVideoCount">Videos of this name on the whole site (performer directory), null if not listed.</param>
  public record ActressInfo(long Id, string Name, int VideoCount, IReadOnlyList<string> Aliases, bool InDirectory, IReadOnlyList<ActressVideo> Videos,
    int? SiteVideoCount = null);

  /// <summary>Two actresses that are probably the same person (different spelling).</summary>
  public record ActressDuplicate(ActressInfo A, ActressInfo B, int SharedVideos, bool IsConfident, IReadOnlyList<ActressVideo> Shared);

  /// <summary>
  /// Actress maintenance: duplicate spellings (merge into one actress + alias), rename, remove.
  /// </summary>
  public class ActressService(IServiceProvider serviceProvider, IVideoService videoService, ISettingService settingService,
    IPerformerDirectoryService directory, ILogger<ActressService> logger) : IActressService
  {
    private const string IgnoredPairsKey = "Actresses:DuplicateIgnores";
    private const int ThumbsPerActress = 4;

    // ------------------------------------------------------------------ duplicate suggestions

    public async Task<List<ActressDuplicate>> GetDuplicateSuggestions()
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var links = await context.VideoStars.AsNoTracking().Select(vs => new { vs.StarId, vs.VideoId }).ToListAsync();
      var stars = await context.Stars.AsNoTracking().Select(s => new { s.Id, s.Name }).ToListAsync();
      var groupOf = (await context.VideoItems.AsNoTracking().Select(v => new { v.Id, v.DuplicateOfId }).ToListAsync())
        .ToDictionary(v => v.Id, v => v.DuplicateOfId ?? v.Id);

      // Videos (als Dubletten-Gruppe) je Darstellerin
      var groupsByStar = links.GroupBy(l => l.StarId)
        .ToDictionary(g => g.Key, g => g.Select(l => groupOf.GetValueOrDefault(l.VideoId, l.VideoId)).ToHashSet());

      var ignored = LoadIgnoredPairs();
      var candidates = stars.Where(s => groupsByStar.ContainsKey(s.Id))
        .Select(s => (s.Id, s.Name, Norm: Normalize(s.Name)))
        .Where(s => s.Norm.Length > 0)
        .GroupBy(s => s.Norm.Split(' ')[0].Length >= 3 ? s.Norm.Split(' ')[0][..3] : s.Norm.Split(' ')[0]);

      var pairs = new List<(long A, long B, int Shared, bool Confident, HashSet<long> SharedGroups)>();
      foreach (var bucket in candidates)
      {
        var list = bucket.ToList();
        for (var i = 0; i < list.Count; i++)
          for (var j = i + 1; j < list.Count; j++)
          {
            var a = list[i];
            var b = list[j];
            var sameNormalized = a.Norm == b.Norm;
            if (!sameNormalized && !IsSimilar(a.Norm, b.Norm)) continue;
            var key = a.Id < b.Id ? $"{a.Id}:{b.Id}" : $"{b.Id}:{a.Id}";
            if (ignored.Contains(key)) continue;

            var shared = groupsByStar[a.Id].Intersect(groupsByStar[b.Id]).ToHashSet();
            // Sicher: nur Schreibweise/Akzente anders, oder mehrere gemeinsame Videos (Titel nennt beide Schreibweisen)
            pairs.Add((a.Id, b.Id, shared.Count, sameNormalized || shared.Count >= 2, shared));
          }
      }

      var involved = pairs.SelectMany(p => new[] { p.A, p.B }).ToHashSet();
      var infos = await LoadInfos(context, involved);
      var all = await videoService.GetAllVideoItemsIncludingMerged();
      var byId = all.ToDictionary(v => v.Id);

      return pairs
        .Select(p =>
        {
          var a = infos[p.A];
          var b = infos[p.B];
          // Vorschlag zum Behalten (links): gaengigste Schreibweise = mehr Videos auf der ganzen Seite,
          // dann normale Schreibung vor GROSSSCHRIFT, dann mehr Videos in der eigenen Bibliothek
          if (PreferAsKeep(b, a)) (a, b) = (b, a);
          var sharedVideos = p.SharedGroups.Where(byId.ContainsKey).Select(id => byId[id])
            .OrderByDescending(v => v.Views ?? 0).Take(ThumbsPerActress)
            .Select(v => new ActressVideo(v.Id, v.NormalizedTitle ?? v.Title, v.Thumbnail, v.Views ?? 0)).ToList();
          return new ActressDuplicate(a, b, p.Shared, p.Confident, sharedVideos);
        })
        .OrderByDescending(d => d.IsConfident)
        .ThenByDescending(d => d.SharedVideos)
        .ThenByDescending(d => d.A.VideoCount + d.B.VideoCount)
        .ToList();
    }

    private static bool PreferAsKeep(ActressInfo x, ActressInfo y)
    {
      var sx = x.SiteVideoCount ?? -1;
      var sy = y.SiteVideoCount ?? -1;
      if (sx != sy) return sx > sy;
      var capsX = IsAllCaps(x.Name);
      var capsY = IsAllCaps(y.Name);
      if (capsX != capsY) return !capsX;
      return x.VideoCount > y.VideoCount;
    }

    private static bool IsAllCaps(string s) => s.Any(char.IsLetter) && s.Where(char.IsLetter).All(char.IsUpper);

    /// <summary>Lowercase, accents removed, only letters and single spaces.</summary>
    public static string Normalize(string name)
    {
      var decomposed = name.Normalize(NormalizationForm.FormD);
      var sb = new StringBuilder();
      foreach (var c in decomposed)
      {
        if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
        var lower = char.ToLowerInvariant(c);
        // Alle Buchstaben behalten (auch Kyrillisch, ø, ß) - sonst wuerden verschiedene Namen gleich
        if (char.IsLetter(lower)) sb.Append(lower);
        else if (char.IsWhiteSpace(lower)) sb.Append(' ');
      }
      return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>At most 2 letters different, long enough, same start of the last name.</summary>
    private static bool IsSimilar(string a, string b)
    {
      if (a.Length < 8 || b.Length < 8 || Math.Abs(a.Length - b.Length) > 2) return false;
      var lastA = a.Split(' ')[^1];
      var lastB = b.Split(' ')[^1];
      if (lastA.Length < 2 || lastB.Length < 2 || lastA[..2] != lastB[..2]) return false;
      return Levenshtein(a, b) <= 2;
    }

    private static int Levenshtein(string a, string b)
    {
      var prev = new int[b.Length + 1];
      var cur = new int[b.Length + 1];
      for (var j = 0; j <= b.Length; j++) prev[j] = j;
      for (var i = 1; i <= a.Length; i++)
      {
        cur[0] = i;
        for (var j = 1; j <= b.Length; j++)
          cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        (prev, cur) = (cur, prev);
      }
      return prev[b.Length];
    }

    // ------------------------------------------------------------------ list

    public async Task<List<ActressInfo>> GetActresses(string? search, int limit)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var query = context.Stars.AsNoTracking();
      if (!string.IsNullOrWhiteSpace(search))
      {
        var s = search.Trim().ToLower();
        var aliasHits = context.StarAliases.Where(a => a.Name.ToLower().Contains(s)).Select(a => a.StarId);
        query = query.Where(st => st.Name.ToLower().Contains(s) || aliasHits.Contains(st.Id));
      }
      var ids = await query.Select(st => st.Id).ToListAsync();

      // Nach sichtbaren Videos sortieren (gemergte Kopien zaehlen als ein Video) - wie die Anzeige
      var infos = await LoadInfos(context, ids.ToHashSet());
      return infos.Values.OrderByDescending(i => i.VideoCount).ThenBy(i => i.Name).Take(limit).ToList();
    }

    private async Task<Dictionary<long, ActressInfo>> LoadInfos(VrScraperContext context, HashSet<long> starIds)
    {
      if (starIds.Count == 0) return [];
      var ids = starIds.ToList();
      var stars = await context.Stars.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.Name }).ToListAsync();
      var aliases = (await context.StarAliases.AsNoTracking().Where(a => ids.Contains(a.StarId)).ToListAsync())
        .GroupBy(a => a.StarId).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(a => a.Name).OrderBy(n => n).ToList());
      var links = await context.VideoStars.AsNoTracking().Where(vs => ids.Contains(vs.StarId))
        .Select(vs => new { vs.StarId, vs.VideoId }).ToListAsync();
      // Videos je Name auf der ganzen Seite (Verzeichnis kann denselben Namen mehrfach fuehren - groesster Wert)
      var directoryCounts = (await context.KnownPerformers.AsNoTracking().Select(p => new { p.Name, p.VideoCount }).ToListAsync())
        .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.Max(p => p.VideoCount), StringComparer.OrdinalIgnoreCase);

      // Sichtbare Videos (gemergte Kopien zaehlen als ihre Gruppe) als Bild-Hilfe
      var all = await videoService.GetAllVideoItemsIncludingMerged();
      var byId = all.ToDictionary(v => v.Id);
      DbVideoItem? Visible(long videoId) =>
        byId.TryGetValue(videoId, out var v) ? (v.DuplicateOfId is long keep && byId.TryGetValue(keep, out var k) ? k : v) : null;

      var videosByStar = links.GroupBy(l => l.StarId).ToDictionary(g => g.Key,
        g => g.Select(l => Visible(l.VideoId)).Where(v => v != null && v.HiddenUtc == null && v.RemovedOnlineUtc == null)
          .Select(v => v!).DistinctBy(v => v.Id).ToList());

      return stars.ToDictionary(s => s.Id, s =>
      {
        var videos = videosByStar.GetValueOrDefault(s.Id) ?? [];
        int? siteCount = directoryCounts.TryGetValue(s.Name, out var dc) ? dc : null;
        return new ActressInfo(s.Id, s.Name, videos.Count, aliases.GetValueOrDefault(s.Id) ?? [], siteCount != null,
          videos.OrderByDescending(v => v.Views ?? 0).Take(ThumbsPerActress)
            .Select(v => new ActressVideo(v.Id, v.NormalizedTitle ?? v.Title, v.Thumbnail, v.Views ?? 0)).ToList(),
          siteCount);
      });
    }

    // ------------------------------------------------------------------ actions

    public async Task Merge(long keepId, long mergeId)
    {
      if (await MergeCore(keepId, mergeId))
        await AfterChange();
    }

    /// <summary>Merge without the (expensive) cache reload - callers reload once.</summary>
    private async Task<bool> MergeCore(long keepId, long mergeId)
    {
      if (keepId == mergeId) return false;
      string keepName, mergeName;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var keep = await context.Stars.FirstOrDefaultAsync(s => s.Id == keepId);
        var merge = await context.Stars.FirstOrDefaultAsync(s => s.Id == mergeId);
        if (keep == null || merge == null) return false;
        keepName = keep.Name;
        mergeName = merge.Name;

        await using var tx = await context.Database.BeginTransactionAsync();
        // Bestaetigte (von der Seite gelistete) Verknuepfung gewinnt gegen automatisch erkannte
        await context.Database.ExecuteSqlInterpolatedAsync($@"
          UPDATE VideoStars SET IsAutoDetected = 0
          WHERE StarId = {keepId} AND IsAutoDetected = 1
            AND VideoId IN (SELECT VideoId FROM VideoStars WHERE StarId = {mergeId} AND IsAutoDetected = 0)");
        await context.Database.ExecuteSqlInterpolatedAsync($@"
          INSERT INTO VideoStars (VideoId, StarId, IsAutoDetected)
          SELECT VideoId, {keepId}, IsAutoDetected FROM VideoStars
          WHERE StarId = {mergeId} AND VideoId NOT IN (SELECT VideoId FROM VideoStars WHERE StarId = {keepId})");
        await context.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM VideoStars WHERE StarId = {mergeId}");
        await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE StarAliases SET StarId = {keepId} WHERE StarId = {mergeId}");

        await AddAlias(context, keepId, mergeName, keepName);
        context.Stars.Remove(merge);
        await context.SaveChangesAsync();
        await ReplaceInTabs(context, mergeName, keepName);
        await tx.CommitAsync();
        // Alias sofort wirksam (billig) - laufende Scrapes legen den Namen sonst neu an; Video-Cache spaeter gesammelt
        await StarAliases.ReloadAsync(context);
      }

      logger.LogInformation("Actress '{Merge}' merged into '{Keep}' (now an alias)", mergeName, keepName);
      await directory.KeepDetected([mergeId]); // aus der Pruefliste
      return true;
    }

    public async Task<int> MergeAll(IReadOnlyList<(long KeepId, long MergeId)> pairs, IProgress<int>? progress = null, CancellationToken ct = default)
    {
      var done = 0;
      // Eine Darstellerin kann in mehreren Paaren stecken: bereits zusammengefuehrte auf ihr Ziel umlenken
      var mergedInto = new Dictionary<long, long>();
      long Target(long id) { while (mergedInto.TryGetValue(id, out var t)) id = t; return id; }
      try
      {
        foreach (var (keepId, mergeId) in pairs)
        {
          ct.ThrowIfCancellationRequested();
          var keep = Target(keepId);
          var merge = Target(mergeId);
          if (keep == merge) continue;
          if (await MergeCore(keep, merge))
          {
            mergedInto[merge] = keep;
            progress?.Report(++done);
          }
        }
      }
      catch (OperationCanceledException)
      {
        // Bereits zusammengefuehrte bleiben es
      }
      finally
      {
        if (done > 0) await AfterChange();
      }
      return done;
    }

    public async Task Rename(long starId, string newName)
    {
      newName = newName.Trim();
      if (newName.Length == 0) return;
      string oldName;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var star = await context.Stars.FirstOrDefaultAsync(s => s.Id == starId);
        if (star == null || star.Name == newName) return;
        oldName = star.Name;

        // Name gibt es schon als andere Darstellerin -> zusammenfuehren statt doppelt
        // Vergleiche im Speicher: SQLite lower() kennt nur ASCII
        var existing = (await context.Stars.Where(s => s.Id != starId).ToListAsync())
          .FirstOrDefault(s => string.Equals(s.Name, newName, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
          if (await MergeCore(existing.Id, starId)) await AfterChange();
          return;
        }

        // Neuer Name war bisher eine andere Schreibweise -> kein Alias mehr
        var aliasRows = (await context.StarAliases.ToListAsync())
          .Where(a => string.Equals(a.Name, newName, StringComparison.OrdinalIgnoreCase)).ToList();
        context.StarAliases.RemoveRange(aliasRows);
        star.Name = newName;
        await context.SaveChangesAsync();
        await AddAlias(context, starId, oldName, newName);
        await ReplaceInTabs(context, oldName, newName);
      }
      logger.LogInformation("Actress '{Old}' renamed to '{New}'", oldName, newName);
      await AfterChange();
    }

    public async Task Remove(long starId)
    {
      List<string> names;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var star = await context.Stars.FirstOrDefaultAsync(s => s.Id == starId);
        if (star == null) return;
        names = [star.Name, .. await context.StarAliases.Where(a => a.StarId == starId).Select(a => a.Name).ToListAsync()];

        await context.VideoStars.Where(vs => vs.StarId == starId).ExecuteDeleteAsync();
        await context.StarAliases.Where(a => a.StarId == starId).ExecuteDeleteAsync();
        context.Stars.Remove(star);
        await context.SaveChangesAsync();
        foreach (var name in names)
          await ReplaceInTabs(context, name, null);
      }

      // Nicht wieder erkennen/vorschlagen
      foreach (var name in names)
        await directory.IgnoreSuggestion(name);
      await directory.KeepDetected([starId]);
      logger.LogInformation("Actress '{Name}' removed with all links", names[0]);
      await AfterChange();
    }

    public async Task IgnorePair(long a, long b)
    {
      var set = LoadIgnoredPairs();
      set.Add(a < b ? $"{a}:{b}" : $"{b}:{a}");
      await settingService.SaveSetting(IgnoredPairsKey, JsonSerializer.Serialize(set.OrderBy(x => x)));
    }

    // ------------------------------------------------------------------ helpers

    private static async Task AddAlias(VrScraperContext context, long starId, string alias, string actressName)
    {
      // Nur Gross-/Kleinschreibung anders: die Aufloesung ist ohnehin case-insensitiv, kein Alias noetig
      if (string.Equals(alias, actressName, StringComparison.OrdinalIgnoreCase)) return;
      if ((await context.StarAliases.Select(a => a.Name).ToListAsync()).Any(n => string.Equals(n, alias, StringComparison.OrdinalIgnoreCase))) return;
      context.StarAliases.Add(new DbStarAlias { Name = alias, StarId = starId });
      await context.SaveChangesAsync();
    }

    /// <summary>Rewrites actress white/blacklists of the tabs (null = remove the name).</summary>
    private static async Task ReplaceInTabs(VrScraperContext context, string from, string? to)
    {
      var tabs = await context.Tabs.ToListAsync();
      var changed = false;
      foreach (var tab in tabs)
      {
        var white = Replace(tab.ActressWhitelist);
        var black = Replace(tab.ActressBlacklist);
        if (white != tab.ActressWhitelist || black != tab.ActressBlacklist)
        {
          tab.ActressWhitelist = white;
          tab.ActressBlacklist = black;
          changed = true;
        }
      }
      if (changed) await context.SaveChangesAsync();

      string Replace(string? json)
      {
        // Kein Substring-Vorfilter: der Serializer schreibt Umlaute/Apostrophe als \uXXXX
        if (string.IsNullOrEmpty(json)) return json ?? "[]";
        List<string> list;
        try { list = JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return json; }
        if (!list.Any(n => string.Equals(n, from, StringComparison.OrdinalIgnoreCase))) return json;
        var result = list.Select(n => string.Equals(n, from, StringComparison.OrdinalIgnoreCase) ? to : n)
          .Where(n => n != null).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return JsonSerializer.Serialize(result);
      }
    }

    private async Task AfterChange()
    {
      using (var scope = serviceProvider.CreateScope())
        await StarAliases.ReloadAsync(scope.ServiceProvider.GetRequiredService<VrScraperContext>());
      await videoService.ReloadVideos();
      await serviceProvider.GetRequiredService<ITabService>().Initialize();
    }

    private HashSet<string> LoadIgnoredPairs()
    {
      try
      {
        var json = settingService.GetSettingValue(IgnoredPairsKey);
        return string.IsNullOrEmpty(json) ? [] : (JsonSerializer.Deserialize<List<string>>(json) ?? []).ToHashSet();
      }
      catch (JsonException)
      {
        return [];
      }
    }
  }
}
