using vrScraper.Services.Models;

namespace vrScraper.Services.Interfaces
{
  public interface IDuplicateService
  {
    bool HashingInProgress { get; }
    string HashingStatus { get; }

    /// <summary>Starts hashing all videos whose thumbnail frames are not hashed yet (background, resumable).</summary>
    void StartHashing();
    void StopHashing();

    Task<(int Hashed, int Total)> GetHashProgress();

    /// <summary>Groups of videos whose thumbnail frames are (nearly) identical.</summary>
    Task<List<DuplicateGroup>> FindDuplicates(int maxDistance, CancellationToken ct = default);

    /// <summary>Marks all videos of a group as "not duplicates of each other".</summary>
    Task IgnoreGroup(IReadOnlyList<long> videoIds);
  }
}
