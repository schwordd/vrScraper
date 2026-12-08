using vrScraper.DB.Models;

namespace vrScraper.Services.Models
{
  public class DuplicateGroup
  {
    public List<DbVideoItem> Videos { get; set; } = [];

    /// <summary>Smallest average frame distance between two members (0 = identical frames).</summary>
    public double BestDistance { get; set; }
  }
}
