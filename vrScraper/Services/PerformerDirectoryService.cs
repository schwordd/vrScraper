using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using vrScraper.DB;
using vrScraper.DB.Models;
using vrScraper.Scrapers;
using vrScraper.Services.Interfaces;

namespace vrScraper.Services
{
  /// <summary>
  /// Detects actresses that are not yet known to the app:
  /// A) imports the site's performer directory (API) and links directory names found in titles,
  /// B) suggests name-like word pairs (known first name + word) that appear in many titles.
  /// </summary>
  public class PerformerDirectoryService(ILogger<PerformerDirectoryService> logger, IServiceProvider serviceProvider,
    IVideoService videoService, ISettingService settingService) : IPerformerDirectoryService
  {
    private const string Site = "eporner.com";
    private const string LastImportKey = "PerformerDirectory:LastImportUtc";
    private const string IgnoredKey = "PerformerDirectory:IgnoredSuggestions";
    private const string PendingKey = "PerformerDirectory:PendingReviewStarIds";

    private static readonly char[] Separators = [' ', '-', ',', '.', '(', ')', ':', '\'', '"', '!', '?', '/', '|', '[', ']', '&', '+'];

    // Woerter, die nie Teil eines erkannten Namens sein sollen (Titel-Fuellwoerter)
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
      "vr", "porn", "pov", "sex", "xxx", "hd", "4k", "5k", "6k", "8k", "full", "part", "scene", "video", "clip", "new",
      "the", "and", "with", "her", "his", "my", "your", "for", "from", "in", "on", "at", "to", "of", "is", "are", "was",
      "gets", "got", "has", "had", "fucks", "fucked", "fucking", "loves", "takes", "rides", "sucks", "and", "or", "but",
      "hot", "big", "sexy", "little", "teen", "milf", "babe", "girl", "girls", "busty", "petite", "latina", "asian",
      "blonde", "brunette", "redhead", "ebony", "amateur", "solo", "lesbian", "threesome", "remastered", "uncut",
      "edition", "version", "vol", "episode", "ep", "trailer", "preview", "compilation", "best", "first", "last", "time"
    };

    private bool _inProgress;
    private string _status = string.Empty;
    private CancellationTokenSource? _cts;

    public bool InProgress => _inProgress;
    public bool RunningInPipeline { get; private set; }
    public string Status => _status;

    // ------------------------------------------------------------------ runner

    public void StartImportAndMatch() => Start("Import", async ct => { await ImportDirectory(ct); await MatchTitles(ct); });
    public void StartMatch() => Start("Match", ct => MatchTitles(ct));
    public void Stop() => _cts?.Cancel();

    private void Start(string name, Func<CancellationToken, Task> work)
    {
      if (_inProgress) return;
      _inProgress = true;
      _cts?.Dispose();
      _cts = new CancellationTokenSource();
      var token = _cts.Token;
      _status = $"{name}: starting...";

      Task.Run(async () =>
      {
        try
        {
          await work(token);
        }
        catch (OperationCanceledException)
        {
          logger.LogInformation("Performer directory {Name} stopped", name);
        }
        catch (Exception ex)
        {
          logger.LogError(ex, "Performer directory {Name} failed", name);
          _status = $"⚠ {name} failed: {ex.Message}";
          await Task.Delay(8000, CancellationToken.None);
        }
        finally
        {
          _inProgress = false;
          _status = string.Empty;
        }
      });
    }

    public async Task<(int Count, DateTime? LastImportUtc)> GetDirectoryInfo()
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var count = await context.KnownPerformers.CountAsync();
      var last = DateTime.TryParse(settingService.GetSettingValue(LastImportKey), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : (DateTime?)null;
      return (count, last);
    }

    // ------------------------------------------------------------------ A) directory import

    private async Task ImportDirectory(CancellationToken ct)
    {
      var api = new EpornerApiClient(logger);
      int page = 1, totalPages = 1, imported = 0;

      while (page <= totalPages)
      {
        ct.ThrowIfCancellationRequested();
        // Anfragen laufen ueber die zentrale Bremse fuer www.eporner.com (ResilientHttp)
        var list = await api.GetPornstarsAsync(page, 1000, ct);
        totalPages = list.TotalPages;

        using (var scope = serviceProvider.CreateScope())
        {
          var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
          var ids = list.Pornstars.Select(p => p.Id).ToList();
          var existing = await context.KnownPerformers
            .Where(p => p.Site == Site && ids.Contains(p.SitePerformerId))
            .ToDictionaryAsync(p => p.SitePerformerId, ct);

          foreach (var p in list.Pornstars.Where(p => !string.IsNullOrWhiteSpace(p.Name)))
          {
            if (!existing.TryGetValue(p.Id, out var row))
            {
              row = new DbKnownPerformer { Site = Site, SitePerformerId = p.Id };
              context.KnownPerformers.Add(row);
              existing[p.Id] = row;
            }
            row.Name = p.Name.Trim();
            row.Gender = p.Gender;
            row.VideoCount = p.Videos;
            row.UpdatedUtc = DateTime.UtcNow;
          }
          await context.SaveChangesAsync(ct);
        }

        imported += list.Pornstars.Count;
        _status = $"Importing performer directory: page {page}/{totalPages} ({imported:N0} of {list.TotalCount:N0})";
        page++;
      }

      await settingService.SaveSetting(LastImportKey, DateTime.UtcNow.ToString("O"));
      logger.LogInformation("Performer directory imported: {Count} entries", imported);
    }

    public Task ImportIfDueAsync(bool force, CancellationToken ct) => RunInPipeline("Directory", async () =>
    {
      var (count, last) = await GetDirectoryInfo();
      var due = force || count == 0 || last == null || DateTime.UtcNow - last.Value > TimeSpan.FromDays(7);
      if (due)
        await ImportDirectory(ct);
      // Abgleich ueber alle Titel ist billig (Sekunden) - immer, damit neue Verzeichnisnamen greifen
      await MatchTitles(ct, null, pauseAtEnd: false);
    });

    public Task MatchVideosAsync(IReadOnlyCollection<long> videoIds, CancellationToken ct) =>
      videoIds.Count == 0 ? Task.CompletedTask : RunInPipeline("Match", () => MatchTitles(ct, videoIds, pauseAtEnd: false));

    /// <summary>Pipeline-Aufruf: sperrt die Buttons auf der Seite, laeuft aber nicht doppelt neben einem manuellen Lauf.</summary>
    private async Task RunInPipeline(string name, Func<Task> work)
    {
      if (_inProgress)
      {
        logger.LogInformation("Performer directory {Name} skipped: a manual run is in progress", name);
        return;
      }
      _inProgress = true;
      RunningInPipeline = true;
      try
      {
        await work();
      }
      finally
      {
        _inProgress = false;
        RunningInPipeline = false;
        _status = string.Empty;
      }
    }

    // ------------------------------------------------------------------ title index + matching

    private sealed class TitleIndex
    {
      public required List<(long Id, string Title, string[] Words)> Videos { get; init; }
      public required Dictionary<string, List<int>> ByWord { get; init; }
    }

    private async Task<TitleIndex> BuildIndex(IReadOnlyCollection<long>? onlyVideoIds = null)
    {
      var all = await videoService.GetAllVideoItemsIncludingMerged();
      if (onlyVideoIds != null)
      {
        var only = onlyVideoIds.ToHashSet();
        all = all.Where(v => only.Contains(v.Id)).ToList();
      }
      var videos = all.Select(v =>
      {
        // Eigene Zeile, nicht das zusammengerechnete Gesamt-Video
        var title = string.IsNullOrWhiteSpace(v.NormalizedTitle) ? v.Title : v.NormalizedTitle!;
        return (v.Id, title, title.ToLowerInvariant().Split(Separators, StringSplitOptions.RemoveEmptyEntries));
      }).ToList();

      var byWord = new Dictionary<string, List<int>>();
      for (var i = 0; i < videos.Count; i++)
        foreach (var w in videos[i].Item3.Distinct())
        {
          // Possessiv-s ("biancas") wird beim Abgleich ueber einen zweiten Lookup behandelt
          if (!byWord.TryGetValue(w, out var list)) byWord[w] = list = [];
          list.Add(i);
        }

      return new TitleIndex { Videos = videos.Select(v => (v.Id, v.title, v.Item3)).ToList(), ByWord = byWord };
    }

    private static bool WordMatches(string titleWord, string nameWord) =>
      titleWord == nameWord || (titleWord.Length == nameWord.Length + 1 && titleWord[^1] == 's' && titleWord.StartsWith(nameWord));

    /// <summary>Videos whose title contains the name words as a consecutive sequence.</summary>
    private static List<int> FindName(TitleIndex index, string[] nameWords)
    {
      // Kandidaten ueber das seltenste Wort (exakt oder mit Possessiv-s) vorfiltern
      List<int>? candidates = null;
      foreach (var w in nameWords)
      {
        var hits = new HashSet<int>();
        if (index.ByWord.TryGetValue(w, out var a)) hits.UnionWith(a);
        if (index.ByWord.TryGetValue(w + "s", out var b)) hits.UnionWith(b);
        candidates = candidates == null ? hits.ToList() : candidates.Where(hits.Contains).ToList();
        if (candidates.Count == 0) return [];
      }

      var result = new List<int>();
      foreach (var i in candidates!)
      {
        var words = index.Videos[i].Words;
        for (var p = 0; p + nameWords.Length <= words.Length; p++)
        {
          var ok = true;
          for (var k = 0; k < nameWords.Length && ok; k++)
            ok = k == nameWords.Length - 1 ? WordMatches(words[p + k], nameWords[k]) : words[p + k] == nameWords[k];
          if (ok) { result.Add(i); break; }
        }
      }
      return result;
    }

    /// <summary>Name usable for title detection: at least two words of 3+ letters, no filler words.</summary>
    private static string[]? NameWords(string name)
    {
      var words = name.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
      if (words.Length < 2 || name.Length < 6) return null;
      if (words.Any(w => w.Length < 3 || !w.All(char.IsLetter) || StopWords.Contains(w))) return null;
      return words;
    }

    private async Task MatchTitles(CancellationToken ct, IReadOnlyCollection<long>? onlyVideoIds = null, bool pauseAtEnd = true)
    {
      _status = "Matching directory names against titles...";
      var index = await BuildIndex(onlyVideoIds);
      if (index.Videos.Count == 0) return;

      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var performers = await context.KnownPerformers.AsNoTracking()
        .Where(p => p.Gender == "female")
        .Select(p => p.Name).ToListAsync(ct);
      var starNames = (await context.Stars.AsNoTracking().Select(s => s.Name).ToListAsync(ct))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

      int checkedNames = 0, created = 0, linked = 0;
      var affected = new HashSet<long>();
      var createdStars = new List<DbStar>();
      var ignored = LoadIgnored();

      // Andere Schreibweisen (Aliase) gehoeren zu einer bestehenden Darstellerin: Treffer dort verknuepfen
      var aliasLinks = 0;
      var existingStarIds = (await context.Stars.AsNoTracking().Select(s => s.Id).ToListAsync(ct)).ToHashSet();
      // Mehrere Aliase derselben Darstellerin koennen im selben Titel stehen - jede Verknuepfung nur einmal anlegen
      var addedLinks = new HashSet<(long VideoId, long StarId)>();
      foreach (var alias in StarAliases.AliasNames.ToList())
      {
        ct.ThrowIfCancellationRequested();
        if (StarAliases.StarIdFor(alias) is not long targetId || !existingStarIds.Contains(targetId)) continue;
        var aliasWords = NameWords(alias);
        if (aliasWords == null) continue;
        var aliasHits = FindName(index, aliasWords);
        if (aliasHits.Count == 0) continue;
        var hitIds = aliasHits.Select(i => index.Videos[i].Id).ToList();
        var already = (await context.VideoStars.AsNoTracking().Where(vs => vs.StarId == targetId && hitIds.Contains(vs.VideoId))
          .Select(vs => vs.VideoId).ToListAsync(ct)).ToHashSet();
        foreach (var id in hitIds.Where(id => !already.Contains(id) && addedLinks.Add((id, targetId))))
        {
          context.VideoStars.Add(new DbVideoStar { VideoId = id, StarId = targetId, IsAutoDetected = true });
          affected.Add(id);
          aliasLinks++;
        }
      }
      if (aliasLinks > 0)
      {
        await context.SaveChangesAsync(ct);
        linked += aliasLinks;
      }

      foreach (var name in performers.Distinct(StringComparer.OrdinalIgnoreCase))
      {
        ct.ThrowIfCancellationRequested();
        checkedNames++;
        if (checkedNames % 2000 == 0)
          _status = $"Matching directory names: {checkedNames:N0}/{performers.Count:N0} - {created} new actresses, {linked} links";

        if (starNames.Contains(name)) continue; // bereits bekannt -> erkennt das normale Enrichment
        if (StarAliases.StarIdFor(name) != null) continue; // Alias einer bekannten Darstellerin - oben verknuepft
        if (ignored.Contains(name)) continue;   // bei der Pruefung als falsch entfernt
        var words = NameWords(name);
        if (words == null) continue;

        var hits = FindName(index, words);
        if (hits.Count == 0) continue;

        var star = new DbStar { Name = name };
        context.Stars.Add(star);
        foreach (var i in hits)
        {
          context.VideoStars.Add(new DbVideoStar { VideoId = index.Videos[i].Id, Star = star, IsAutoDetected = true });
          affected.Add(index.Videos[i].Id);
          linked++;
        }
        starNames.Add(name);
        createdStars.Add(star);
        created++;

        if (created % 200 == 0)
          await context.SaveChangesAsync(ct);
      }
      await context.SaveChangesAsync(ct);

      // Neu angelegte Darstellerinnen zur Pruefung vormerken
      if (createdStars.Count > 0)
      {
        var pending = LoadPending() ?? [];
        pending.UnionWith(createdStars.Select(s => s.Id));
        await SavePending(pending);
      }

      logger.LogInformation("Directory matching: {Created} new actresses, {Linked} video links", created, linked);
      _status = $"✓ {created} new actresses detected, linked to {affected.Count} videos";
      if (affected.Count > 0)
      {
        if (onlyVideoIds != null) await videoService.RefreshVideos(affected.ToList());
        else await videoService.ReloadVideos();
      }
      if (pauseAtEnd) await Task.Delay(5000, CancellationToken.None);
    }

    // ------------------------------------------------------------------ B) suggestions

    public async Task<List<PerformerSuggestion>> GetSuggestions(int minVideos = 3)
    {
      var index = await BuildIndex();

      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var femaleNames = await context.KnownPerformers.AsNoTracking()
        .Where(p => p.Gender == "female").Select(p => p.Name).ToListAsync();
      var firstNames = femaleNames
        .Select(n => n.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant())
        .Where(f => f != null && f.Length >= 3 && f.All(char.IsLetter) && !StopWords.Contains(f))
        .ToHashSet()!;
      var directory = femaleNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
      var stars = (await context.Stars.AsNoTracking().Select(s => s.Name).ToListAsync()).ToHashSet(StringComparer.OrdinalIgnoreCase);
      stars.UnionWith(StarAliases.AliasNames); // bekannte andere Schreibweisen nicht erneut vorschlagen
      var ignored = LoadIgnored();

      var found = new Dictionary<string, (HashSet<long> Videos, List<string> Samples)>();
      foreach (var (id, title, words) in index.Videos)
      {
        for (var p = 0; p + 1 < words.Length; p++)
        {
          var first = words[p];
          var second = words[p + 1];
          if (!firstNames.Contains(first)) continue;
          if (second.Length < 3 || !second.All(char.IsLetter) || StopWords.Contains(second)) continue;

          var key = $"{first} {second}";
          if (!found.TryGetValue(key, out var entry)) found[key] = entry = (new HashSet<long>(), new List<string>());
          if (entry.Videos.Add(id) && entry.Samples.Count < 3) entry.Samples.Add(title);
        }
      }

      return found
        .Where(f => f.Value.Videos.Count >= minVideos)
        .Select(f => (Name: ToTitle(f.Key), f.Value))
        .Where(f => !stars.Contains(f.Name) && !directory.Contains(f.Name) && !ignored.Contains(f.Name))
        .OrderByDescending(f => f.Value.Videos.Count)
        .Take(200)
        .Select(f => new PerformerSuggestion(f.Name, f.Value.Videos.Count, f.Value.Samples))
        .ToList();
    }

    public async Task<int> AcceptSuggestion(string name)
    {
      name = StarAliases.Resolve(ToTitle(name.Trim()));
      var words = name.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
      var index = await BuildIndex();
      var hits = FindName(index, words);

      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      // Vergleich im Speicher: SQLite lower() kennt nur ASCII (Umlaute/Akzente)
      var star = (await context.Stars.ToListAsync()).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
      if (star == null)
      {
        star = new DbStar { Name = name };
        context.Stars.Add(star);
        await context.SaveChangesAsync();
      }

      var ids = hits.Select(i => index.Videos[i].Id).ToList();
      var already = (await context.VideoStars.Where(vs => vs.StarId == star.Id && ids.Contains(vs.VideoId)).Select(vs => vs.VideoId).ToListAsync()).ToHashSet();
      foreach (var id in ids.Where(id => !already.Contains(id)))
        context.VideoStars.Add(new DbVideoStar { VideoId = id, StarId = star.Id, IsAutoDetected = true });
      await context.SaveChangesAsync();

      logger.LogInformation("Actress '{Name}' added from suggestion, linked to {Count} videos", name, ids.Count);
      await videoService.RefreshVideos(ids);
      return ids.Count;
    }

    public async Task IgnoreSuggestion(string name)
    {
      var ignored = LoadIgnored();
      ignored.Add(name.Trim());
      await settingService.SaveSetting(IgnoredKey, JsonSerializer.Serialize(ignored.OrderBy(n => n)));
    }

    // ------------------------------------------------------------------ review of detected actresses

    public async Task<List<DetectedActress>> GetPendingReview()
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();

      var femaleNames = await context.KnownPerformers.AsNoTracking()
        .Where(p => p.Gender == "female").Select(p => p.Name).ToListAsync();

      var pending = LoadPending();
      if (pending == null)
      {
        // Erster Aufruf (Import lief vor Einfuehrung der Pruefliste): Darstellerinnen aus dem Verzeichnis,
        // die ausschliesslich automatisch erkannte Verknuepfungen haben, nachtraeglich vormerken
        var directory = femaleNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = await context.Stars.AsNoTracking()
          .Where(s => s.VideoStars.Any() && s.VideoStars.All(vs => vs.IsAutoDetected))
          .Select(s => new { s.Id, s.Name }).ToListAsync();
        pending = candidates.Where(c => directory.Contains(c.Name)).Select(c => c.Id).ToHashSet();
        await SavePending(pending);
      }
      if (pending.Count == 0) return [];

      // "Verdaechtig": Name besteht nur aus Woerterbuch-Woertern und das erste Wort ist als Vorname selten
      var firstNameFrequency = femaleNames
        .Select(n => n.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant())
        .Where(f => f != null)
        .GroupBy(f => f!)
        .ToDictionary(g => g.Key, g => g.Count());

      var ids = pending.ToList();
      var stars = await context.Stars.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.Name }).ToListAsync();
      var links = await context.VideoStars.AsNoTracking()
        .Where(vs => ids.Contains(vs.StarId))
        .Select(vs => new { vs.StarId, Title = vs.Video.NormalizedTitle ?? vs.Video.Title })
        .ToListAsync();
      var byStar = links.GroupBy(l => l.StarId).ToDictionary(g => g.Key, g => g.Select(x => x.Title).ToList());

      return stars
        .Select(s =>
        {
          var titles = byStar.GetValueOrDefault(s.Id) ?? [];
          var words = s.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
          var allDictionary = words.All(w => vrScraper.Normalization.CharacterMappings.WordDictionary.Contains(w));
          var first = words.FirstOrDefault()?.ToLowerInvariant() ?? "";
          var suspicious = allDictionary && firstNameFrequency.GetValueOrDefault(first) < 5;
          return new DetectedActress(s.Id, s.Name, titles.Count, titles.Take(2).ToList(), suspicious);
        })
        .OrderByDescending(d => d.Suspicious)
        .ThenByDescending(d => d.VideoCount)
        .ThenBy(d => d.Name)
        .ToList();
    }

    public async Task KeepDetected(IReadOnlyCollection<long> starIds)
    {
      var pending = LoadPending() ?? [];
      pending.ExceptWith(starIds);
      await SavePending(pending);
    }

    public async Task RemoveDetected(long starId)
    {
      List<long> affected;
      using (var scope = serviceProvider.CreateScope())
      {
        var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
        var star = await context.Stars.FirstOrDefaultAsync(s => s.Id == starId);
        if (star == null) return;

        var autoLinks = await context.VideoStars.Where(vs => vs.StarId == starId && vs.IsAutoDetected).ToListAsync();
        affected = autoLinks.Select(l => l.VideoId).ToList();
        context.VideoStars.RemoveRange(autoLinks);
        await context.SaveChangesAsync();

        // Nur loeschen, wenn die Site sie nirgends selbst als Darstellerin fuehrt
        if (!await context.VideoStars.AnyAsync(vs => vs.StarId == starId))
        {
          context.Stars.Remove(star);
          await context.SaveChangesAsync();
        }

        await IgnoreSuggestion(star.Name);
        logger.LogInformation("Detected actress '{Name}' removed (wrong detection), {Count} links", star.Name, affected.Count);
      }

      await KeepDetected([starId]);
      // Aliase der geloeschten Darstellerin sind per FK mitgeloescht - Zuordnung im Speicher nachziehen
      using (var scope = serviceProvider.CreateScope())
        await StarAliases.ReloadAsync(scope.ServiceProvider.GetRequiredService<VrScraperContext>());
      await videoService.RefreshVideos(affected);
    }

    private HashSet<long>? LoadPending()
    {
      var json = settingService.GetSettingValue(PendingKey);
      if (json == null) return null;
      try { return (JsonSerializer.Deserialize<List<long>>(json) ?? []).ToHashSet(); }
      catch (JsonException) { return []; }
    }

    private Task SavePending(HashSet<long> ids) =>
      settingService.SaveSetting(PendingKey, JsonSerializer.Serialize(ids.OrderBy(i => i)));

    private HashSet<string> LoadIgnored()
    {
      try
      {
        var json = settingService.GetSettingValue(IgnoredKey);
        return string.IsNullOrEmpty(json)
          ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
          : new HashSet<string>(JsonSerializer.Deserialize<List<string>>(json) ?? [], StringComparer.OrdinalIgnoreCase);
      }
      catch (JsonException)
      {
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      }
    }

    private static string ToTitle(string s) =>
      string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));
  }
}
