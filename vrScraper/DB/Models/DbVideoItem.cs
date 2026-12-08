using vrScraper.Misc;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;

#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
namespace vrScraper.DB.Models
{

  [Index(nameof(Site), nameof(SiteVideoId), IsUnique = true)]
  public class DbVideoItem
  {
    [Key]
    public long Id { get; set; }

    [Required]
    public string Site { get; set; }

    [Required]
    public string SiteVideoId { get; set; }

    [Required]
    public string Title { get; set; }

    public TimeSpan Duration { get; set; }
    public double? SiteRating { get; set; }
    public long? Views { get; set; }
    public string? Uploader { get; set; }
    public string? Link { get; set; }
    public string? Thumbnail { get; set; }
    public string? Quality { get; set; }
    public bool IsVr { get; set; }
    public string? DataVp { get; set; }

    public DateTime? AddedUTC { get; set; }

    /// <summary>When the thumbnail frames were hashed for duplicate detection (null = not yet).</summary>
    public DateTime? FramesHashedUtc { get; set; }

    public virtual List<DbTag> Tags { get; set; }
    public virtual List<DbStar> Stars { get; set; }

    public virtual List<DbVideoTag> VideoTags { get; set; }
    public virtual List<DbVideoStar> VideoStars { get; set; }

    public bool ParsedDetails { get; set; }

    public long PlayCount { get; set; }
    public TimeSpan PlayDurationEst { get; set; }

    public bool Liked { get; set; }
    public bool Disliked { get; set; }
    public double? LocalRating { get; set; }

    public int? ErrorCount { get; set; }

    public DateTime? LastPlayedUtc { get; set; }

    public DateTime? LastScrapedUtc { get; set; }

    public string? NormalizedTitle { get; set; }

    public virtual DbVideoEngagement? Engagement { get; set; }

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool IsThumbnailNotAvailable { get; set; }
  }

}
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
