namespace vrScraper.DB.Models
{
  /// <summary>
  /// Perceptual hash (pHash, 64 bit) of one thumbnail frame of a video, used to find duplicate uploads.
  /// </summary>
  public class DbVideoFrameHash
  {
    public long VideoId { get; set; }

    /// <summary>Frame number of the site's thumbnail strip (Eporner: 1..15, spread over the video).</summary>
    public int FrameIndex { get; set; }

    public long Hash { get; set; }
  }
}
