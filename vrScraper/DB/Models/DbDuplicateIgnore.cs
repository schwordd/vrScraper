namespace vrScraper.DB.Models
{
  /// <summary>
  /// A pair of videos the user marked as "not a duplicate" - never suggested again.
  /// Stored with VideoIdA &lt; VideoIdB.
  /// </summary>
  public class DbDuplicateIgnore
  {
    public long VideoIdA { get; set; }
    public long VideoIdB { get; set; }
    public DateTime CreatedUtc { get; set; }
  }
}
