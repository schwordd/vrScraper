namespace vrScraper.Services.Interfaces
{
  public record PerformerSuggestion(string Name, int VideoCount, List<string> SampleTitles);

  /// <summary>An actress created automatically from the directory, waiting for review.</summary>
  public record DetectedActress(long StarId, string Name, int VideoCount, List<string> SampleTitles, bool Suspicious);

  public interface IPerformerDirectoryService
  {
    bool InProgress { get; }

    /// <summary>The current run is a step of Scrape / Full refresh - stop it on the home page.</summary>
    bool RunningInPipeline { get; }
    string Status { get; }

    /// <summary>Number of performers in the imported directory and when it was last imported.</summary>
    Task<(int Count, DateTime? LastImportUtc)> GetDirectoryInfo();

    /// <summary>Imports the site's performer directory, then detects directory names in all titles (background).</summary>
    void StartImportAndMatch();

    /// <summary>Only re-runs the title matching against the already imported directory (background).</summary>
    void StartMatch();

    void Stop();

    /// <summary>Imports the directory if it was never imported or is older than 7 days (or always with force), then matches all titles.</summary>
    Task ImportIfDueAsync(bool force, CancellationToken ct);

    /// <summary>Matches directory names only in the given videos' titles (used after scraping new videos).</summary>
    Task MatchVideosAsync(IReadOnlyCollection<long> videoIds, CancellationToken ct);

    /// <summary>Name-like word pairs found in many titles that are not yet an actress.</summary>
    Task<List<PerformerSuggestion>> GetSuggestions(int minVideos = 3);

    /// <summary>Creates the actress and links all videos whose title contains the name.</summary>
    Task<int> AcceptSuggestion(string name);

    /// <summary>Never suggest this name again.</summary>
    Task IgnoreSuggestion(string name);

    /// <summary>Actresses created from the directory that were not reviewed yet (suspicious ones first).</summary>
    Task<List<DetectedActress>> GetPendingReview();

    /// <summary>Confirms detected actresses (removes them from the review list).</summary>
    Task KeepDetected(IReadOnlyCollection<long> starIds);

    /// <summary>Wrong detection: removes the auto-detected links (and the actress if nothing else uses her) and ignores the name.</summary>
    Task RemoveDetected(long starId);
  }
}
