namespace vrScraper.DB.Models
{
  /// <summary>
  /// Another spelling of an actress (e.g. "Haley Spade" for "Haley Spades"). Created when two actresses are
  /// merged or one is renamed; scrapes and title detection map the alias to the actress instead of creating
  /// a second one.
  /// </summary>
  public class DbStarAlias
  {
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public long StarId { get; set; }
  }
}
