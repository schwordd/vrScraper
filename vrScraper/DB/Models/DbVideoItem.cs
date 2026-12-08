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

    /// <summary>Number of votes behind SiteRating (video page only; null = not scraped yet).</summary>
    public int? RatingCount { get; set; }

    public long? Views { get; set; }
    public string? Uploader { get; set; }
    public string? Link { get; set; }
    public string? Thumbnail { get; set; }
    public string? Quality { get; set; }
    public bool IsVr { get; set; }
    public string? DataVp { get; set; }

    /// <summary>When the video was added to this app ("in my library since").</summary>
    public DateTime? AddedUTC { get; set; }

    /// <summary>When the video was uploaded on the source site (null = not known yet).</summary>
    public DateTime? UploadedUtc { get; set; }

    /// <summary>Upload date on the site, falling back to when it was added here.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public DateTime? ReleasedUtc => UploadedUtc ?? AddedUTC;

    /// <summary>When the thumbnail frames were hashed for duplicate detection (null = not yet).</summary>
    public DateTime? FramesHashedUtc { get; set; }

    /// <summary>
    /// Set when this video was merged into another one as a duplicate. Merged videos are hidden everywhere,
    /// but stay in the database (known to the scrapers) and serve as playback fallback for the kept video.
    /// </summary>
    public long? DuplicateOfId { get; set; }

    /// <summary>Frames per second of the best stream (from the site API), null = unknown.</summary>
    public int? Fps { get; set; }

    /// <summary>Bitrate in kbit/s (from the video page), null = unknown.</summary>
    public int? BitrateKbps { get; set; }

    /// <summary>Real video width/height in pixels (from the video page, e.g. 8192x4096 = 8K), null = unknown.</summary>
    public int? Width { get; set; }
    public int? Height { get; set; }

    /// <summary>
    /// Title chosen by the user for a duplicate group (set on the kept video). Overrides the automatic
    /// consensus title and is never touched by rescrapes.
    /// </summary>
    public string? PreferredTitle { get; set; }

    /// <summary>
    /// Hidden by the user ("delete" in grid/HereSphere). The row stays so scrapes never add the video again;
    /// hidden videos are invisible everywhere, not rescraped, and can be restored in the settings.
    /// </summary>
    public DateTime? HiddenUtc { get; set; }

    /// <summary>
    /// The site removed this video, but it belongs to a duplicate group: kept as tombstone so its title, tags and
    /// actresses stay in the combined video. Never played or scraped again.
    /// </summary>
    public DateTime? RemovedOnlineUtc { get; set; }

    /// <summary>Visible in UI, tabs and VR players (not merged, not hidden, not removed online).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool IsVisible => DuplicateOfId == null && HiddenUtc == null && RemovedOnlineUtc == null;

    /// <summary>Number of duplicates merged into this video (in-memory only, set by the video service).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public int MergedCopyCount { get; set; }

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
