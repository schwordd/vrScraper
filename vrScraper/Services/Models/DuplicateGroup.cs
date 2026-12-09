using vrScraper.DB.Models;

namespace vrScraper.Services.Models
{
  /// <summary>A suggested group of duplicates (not merged yet).</summary>
  public class DuplicateGroup
  {
    /// <summary>Members, ranked: the first one is the suggested video to keep.</summary>
    public List<DbVideoItem> Videos { get; set; } = [];

    /// <summary>Smallest average frame distance between two members (0 = identical frames).</summary>
    public double BestDistance { get; set; }

    /// <summary>
    /// The group contains an already merged group (a kept video with copies): merging adds the new videos to it.
    /// The existing kept video is then the default to keep, so its id stays stable.
    /// </summary>
    public bool ExtendsMergedGroup { get; set; }

    /// <summary>
    /// All members are linked by "sure" matches: all 3 frames match, duration within 5 s, no black frame.
    /// Weaker matches are often only the same studio set with a different performer.
    /// </summary>
    public bool IsConfident { get; set; }

    /// <summary>Even stricter (nearly identical frames, duration within 2 s): merged automatically after a scrape.</summary>
    public bool IsAutoMergeSafe { get; set; }
  }

  /// <summary>An already merged group: the kept video and its hidden copies.</summary>
  public class MergedGroup
  {
    public DbVideoItem Kept { get; set; } = null!;
    public List<DbVideoItem> Copies { get; set; } = [];
  }
}
