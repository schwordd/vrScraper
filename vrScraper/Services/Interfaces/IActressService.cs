namespace vrScraper.Services.Interfaces
{
  public interface IActressService
  {
    /// <summary>Pairs of actresses with (nearly) the same name - "sure" when only spelling differs or they share videos.</summary>
    Task<List<ActressDuplicate>> GetDuplicateSuggestions();

    /// <summary>Actresses by video count, optionally filtered by name or alias.</summary>
    Task<List<ActressInfo>> GetActresses(string? search, int limit);

    /// <summary>Moves all videos of <paramref name="mergeId"/> to <paramref name="keepId"/>; its name becomes an alias.</summary>
    Task Merge(long keepId, long mergeId);

    /// <summary>Merges many pairs, reloading caches once at the end. Returns the number merged.</summary>
    Task<int> MergeAll(IReadOnlyList<(long KeepId, long MergeId)> pairs, IProgress<int>? progress = null, CancellationToken ct = default);

    /// <summary>Renames an actress (old name becomes an alias). An existing name merges both.</summary>
    Task Rename(long starId, string newName);

    /// <summary>Removes an actress with all links; her names are never detected again.</summary>
    Task Remove(long starId);

    /// <summary>"Not the same person" - never suggest this pair again.</summary>
    Task IgnorePair(long a, long b);
  }
}
