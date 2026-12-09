using Microsoft.EntityFrameworkCore;
using vrScraper.DB;
using vrScraper.DB.Models;

namespace vrScraper.Services
{
  /// <summary>
  /// In-memory map "other spelling -> actress" (case-insensitive). Every place that turns a name into an actress
  /// (page scrape, API, directory matching, title detection) resolves through here, so a merged spelling never
  /// creates a second actress again. Reloaded after every merge/rename.
  /// </summary>
  public static class StarAliases
  {
    private sealed record Entry(long StarId, string Canonical);

    private static volatile Dictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);

    public static void Load(VrScraperContext context)
    {
      var rows = context.StarAliases.AsNoTracking()
        .Join(context.Stars.AsNoTracking(), a => a.StarId, s => s.Id, (a, s) => new { a.Name, s.Id, Canonical = s.Name })
        .ToList();
      Set(rows.Select(r => (r.Name, r.Id, r.Canonical)));
    }

    public static async Task ReloadAsync(VrScraperContext context)
    {
      var rows = await context.StarAliases.AsNoTracking()
        .Join(context.Stars.AsNoTracking(), a => a.StarId, s => s.Id, (a, s) => new { a.Name, s.Id, Canonical = s.Name })
        .ToListAsync();
      Set(rows.Select(r => (r.Name, r.Id, r.Canonical)));
    }

    private static void Set(IEnumerable<(string Name, long Id, string Canonical)> rows)
    {
      var map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
      foreach (var (name, id, canonical) in rows)
        map[name.Trim()] = new Entry(id, canonical);
      _map = map;
    }

    /// <summary>The actress name to use for <paramref name="name"/> (unchanged if it is no alias).</summary>
    public static string Resolve(string name) =>
      _map.TryGetValue(name.Trim(), out var e) ? e.Canonical : name.Trim();

    /// <summary>Actress id if <paramref name="name"/> is an alias.</summary>
    public static long? StarIdFor(string name) =>
      _map.TryGetValue(name.Trim(), out var e) ? e.StarId : null;

    public static IReadOnlyCollection<string> AliasNames => _map.Keys;

    /// <summary>
    /// Untracked stand-ins (alias name, actress id) for title detection: a title containing the alias links
    /// the actress. Never add these to a DbContext.
    /// </summary>
    public static IEnumerable<DbStar> DetectionStandIns() =>
      _map.Select(kv => new DbStar { Id = kv.Value.StarId, Name = kv.Key });
  }
}
