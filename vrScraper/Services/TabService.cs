using vrScraper.DB.Models;
using vrScraper.DB;
using vrScraper.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace vrScraper.Services
{
  public class TabService(ILogger<TabService> logger, IServiceProvider serviceProvider) : ITabService
  {
    private List<DbVrTab> tabs = new List<DbVrTab>();
    private readonly object _tabsLock = new object();

    public async Task Initialize()
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var items = await context.Tabs.AsNoTracking().ToListAsync();
      lock (_tabsLock)
      {
        this.tabs = items;
      }
      logger.LogInformation("{c} Vr tabs loaded", items.Count);
    }

    public Task<List<DbVrTab>> GetAllTabs()
    {
      lock (_tabsLock)
      {
        return Task.FromResult(new List<DbVrTab>(tabs));
      }
    }

    public async Task AddTab(DbVrTab newTab)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      context.Tabs.Add(newTab);
      await context.SaveChangesAsync();

      lock (_tabsLock)
      {
        tabs.Add(newTab);
      }
    }

    public async Task DeleteTab(long id)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var tabToDelete = await context.Tabs.FindAsync(id);

      if (tabToDelete != null)
      {
        context.Tabs.Remove(tabToDelete);
        await context.SaveChangesAsync();

        lock (_tabsLock)
        {
          tabs.RemoveAll(a => a.Id == tabToDelete.Id);
        }
      }
    }

    /// <summary>
    /// Saves the settings edited on the tabs page. The video lists (watchlist entries, excluded videos) are not
    /// edited there and are kept from the DB: the page's copy may be stale - videos added from the headset or
    /// ids rewritten by a duplicate merge since the page was opened would otherwise be lost.
    /// </summary>
    public async Task UpdateTab(DbVrTab tab)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var current = await context.Tabs.FirstOrDefaultAsync(t => t.Id == tab.Id);
      if (current == null) return;

      current.Name = tab.Name;
      current.Active = tab.Active;
      current.Order = tab.Order;
      current.TagWhitelist = tab.TagWhitelist;
      current.TagBlacklist = tab.TagBlacklist;
      current.ActressWhitelist = tab.ActressWhitelist;
      current.ActressBlacklist = tab.ActressBlacklist;
      current.SiteFilter = tab.SiteFilter;
      await context.SaveChangesAsync();

      // Seite zeigt die aktuellen Listen (z. B. Anzahl der Watchlist-Videos)
      tab.VideoWhitelist = current.VideoWhitelist;
      tab.VideoBlacklist = current.VideoBlacklist;

      lock (_tabsLock)
      {
        var index = tabs.FindIndex(t => t.Id == tab.Id);
        if (index != -1)
        {
          tabs[index] = current;
        }
      }
    }

    public List<DbVrTab> GetWatchlistTabs()
    {
      lock (_tabsLock)
      {
        return tabs.Where(t => t.Type == "WATCHLIST").ToList();
      }
    }

    public Task AddVideoToWatchlist(long tabId, long videoId) => ModifyWatchlist(tabId, ids =>
    {
      var idStr = videoId.ToString();
      if (ids.Contains(idStr)) return (false, 0);
      ids.Insert(0, idStr);
      return (true, 1);
    });

    public Task RemoveVideoFromWatchlist(long tabId, long videoId) => ModifyWatchlist(tabId, ids =>
    {
      var removed = ids.Remove(videoId.ToString());
      return (removed, removed ? 1 : 0);
    });

    public Task<int> RemoveWatchedVideosFromWatchlist(long tabId, HashSet<long> watchedVideoIds) => ModifyWatchlist(tabId, ids =>
    {
      var removed = ids.RemoveAll(id => long.TryParse(id, out var vid) && watchedVideoIds.Contains(vid));
      return (removed > 0, removed);
    });

    /// <summary>
    /// Read-modify-write on the current DB row, not on the cached tab: a merge rewrites watchlist ids in the DB
    /// (copy -> kept video) and saving a stale cached copy would bring the old ids back.
    /// </summary>
    private async Task<int> ModifyWatchlist(long tabId, Func<List<string>, (bool Changed, int Result)> change)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var tab = await context.Tabs.FirstOrDefaultAsync(t => t.Id == tabId && t.Type == "WATCHLIST");
      if (tab == null) return 0;

      var ids = tab.VideoWhitelistList.ToList();
      var (changed, result) = change(ids);
      if (changed)
      {
        tab.VideoWhitelistList = ids;
        await context.SaveChangesAsync();
      }

      lock (_tabsLock)
      {
        var index = tabs.FindIndex(t => t.Id == tab.Id);
        if (index != -1) tabs[index] = tab;
      }
      return result;
    }
  }
}
