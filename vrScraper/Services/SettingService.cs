using vrScraper.DB;
using vrScraper.DB.Models;
using vrScraper.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace vrScraper.Services
{
  public class SettingService(ILogger<SettingService> logger, IServiceProvider serviceProvider) : ISettingService
  {
    private List<DbSetting> _settings = new List<DbSetting>();
    private readonly object _settingsLock = new object();

    public async Task Initialize()
    {
      logger.LogInformation("loading all settings");
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var items = await context.Settings.AsNoTracking().AsSplitQuery().ToListAsync();
      lock (_settingsLock)
      {
        this._settings = items;
      }
      logger.LogInformation("all settings loaded ({items} settings)", items.Count);
      foreach (var s in items)
        ApplyRuntimeSetting(s.Key, s.Value);
    }

    /// <summary>Settings that act on static runtime state - applied at startup and on every change.</summary>
    private void ApplyRuntimeSetting(string key, string? value)
    {
      if (key == ResilientHttp.EpornerIntervalSettingKey
          && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms > 0)
      {
        ResilientHttp.SetMinInterval("www.eporner.com", TimeSpan.FromMilliseconds(ms));
        logger.LogInformation("Request gap for www.eporner.com: {Ms} ms", ms);
      }
      else if (key == RatingScore.PriorVotesSettingKey
          && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var votes) && votes > 0)
      {
        RatingScore.PriorVotes = votes;
      }
    }

    public Task<List<DbSetting>> GetAllSettings()
    {
      lock (_settingsLock)
      {
        return Task.FromResult(new List<DbSetting>(_settings));
      }
    }

    public Task<DbSetting?> GetSetting(string key)
    {
      lock (_settingsLock)
      {
        return Task.FromResult(this._settings.Where(a => a.Key == key).FirstOrDefault());
      }
    }

    public string? GetSettingValue(string key)
    {
      lock (_settingsLock)
      {
        return this._settings.Where(a => a.Key == key).FirstOrDefault()?.Value;
      }
    }

    public async Task<DbSetting?> UpdateSetting(DbSetting setting)
    {
      using var scope = serviceProvider.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<VrScraperContext>();
      var dbSetting = await context.Settings.Where(s => s.Key == setting.Key).FirstOrDefaultAsync();

      if (dbSetting == null)
      {
        // Create new setting (upsert)
        dbSetting = new DbSetting { Key = setting.Key, Type = setting.Type ?? "System.String", Value = setting.Value };
        context.Settings.Add(dbSetting);
        await context.SaveChangesAsync();

        lock (_settingsLock)
        {
          _settings.Add(dbSetting);
        }
        logger.LogInformation("Created new setting '{Key}'", setting.Key);
        ApplyRuntimeSetting(setting.Key, setting.Value);
        return setting;
      }

      dbSetting.Value = setting.Value;
      await context.SaveChangesAsync();

      lock (_settingsLock)
      {
        var memSetting = this._settings.Where(s => s.Key == setting.Key).FirstOrDefault();
        if (memSetting != null)
        {
          memSetting.Value = setting.Value;
        }
      }

      ApplyRuntimeSetting(setting.Key, setting.Value);
      return setting;
    }

    public async Task SaveSetting(string key, string value)
    {
      await UpdateSetting(new DbSetting { Key = key, Type = "System.String", Value = value });
    }
  }
}
