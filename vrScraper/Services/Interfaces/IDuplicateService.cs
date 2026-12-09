using vrScraper.Services.Models;

namespace vrScraper.Services.Interfaces
{
  public interface IDuplicateService
  {
    bool HashingInProgress { get; }
    string HashingStatus { get; }

    /// <summary>Hashing runs as a step of Scrape / Full refresh - stop it there, not on the Duplicates page.</summary>
    bool HashingByPipeline { get; }

    /// <summary>Starts hashing all videos whose thumbnail frames are not hashed yet (background, resumable).</summary>
    void StartHashing();
    void StopHashing();

    /// <summary>Hashes all not yet hashed videos and returns when done (used by the maintenance pipeline).</summary>
    Task RunHashingAsync(CancellationToken ct);

    /// <summary>Number of suggested duplicate groups at the default similarity (for the pipeline summary).</summary>
    Task<int> CountSuggestions(CancellationToken ct = default);

    /// <summary>Merges certain duplicate groups (if enabled in the settings) and returns how many were merged / are left.</summary>
    Task<(int AutoMerged, int ToReview)> AutoMergeAndCount(CancellationToken ct = default);

    Task<(int Hashed, int Total)> GetHashProgress();

    /// <summary>Groups of visible videos whose thumbnail frames are (nearly) identical, ranked for keeping.</summary>
    Task<List<DuplicateGroup>> FindDuplicates(int maxDistance, CancellationToken ct = default);

    /// <summary>Marks all videos of a group as "not duplicates of each other".</summary>
    Task IgnoreGroup(IReadOnlyList<long> videoIds);

    /// <summary>Splits a suggested group: the two parts are never suggested together again, each part stays a duplicate group.</summary>
    Task SplitGroup(IReadOnlyList<long> splitOffIds, IReadOnlyList<long> remainingIds);

    /// <summary>Merges the duplicates into the kept video (hidden, personal data moves, playback fallback).</summary>
    Task MergeGroup(long keepId, IReadOnlyList<long> duplicateIds, string? preferredTitle = null);

    /// <summary>Merges many groups in one go (automatic title), refreshing caches only once at the end. Returns the number merged.</summary>
    Task<int> MergeGroups(IReadOnlyList<(long KeepId, List<long> DuplicateIds)> groups, IProgress<int>? progress = null, CancellationToken ct = default);

    /// <summary>Sets (or with null clears) the manually chosen title of a merged group.</summary>
    Task SetPreferredTitle(long keptId, string? title);

    /// <summary>All merged groups (kept video + hidden copies).</summary>
    Task<List<MergedGroup>> GetMergedGroups();

    /// <summary>Makes a merged copy visible again.</summary>
    Task Unmerge(long videoId);

    /// <summary>Makes a merged copy the kept video of its group.</summary>
    Task MakeKept(long videoId);

    /// <summary>Loads fps and bitrate of the given videos from the site (rate limited).</summary>
    Task RefreshQuality(IReadOnlyList<long> videoIds, CancellationToken ct = default);
  }
}
