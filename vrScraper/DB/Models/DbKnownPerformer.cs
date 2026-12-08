namespace vrScraper.DB.Models
{
  /// <summary>
  /// Performer from the site's directory (Eporner API). Only a lookup list for detecting names in titles -
  /// a performer becomes a real <see cref="DbStar"/> once her name is found in a video title.
  /// </summary>
  public class DbKnownPerformer
  {
    public long Id { get; set; }
    public string Site { get; set; } = "";
    public long SitePerformerId { get; set; }
    public string Name { get; set; } = "";
    public string? Gender { get; set; }
    public int VideoCount { get; set; }
    public DateTime UpdatedUtc { get; set; }
  }
}
