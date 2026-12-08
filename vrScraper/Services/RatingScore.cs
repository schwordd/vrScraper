using vrScraper.DB.Models;

namespace vrScraper.Services
{
  /// <summary>
  /// Weighted site rating (Bayesian average): a rating backed by few votes is pulled towards the average of all
  /// videos, one backed by many votes keeps its own value. "100 % with 5 votes" therefore no longer beats
  /// "95 % with 300 votes". Used for every rating based list, sort order and the HereSphere stars.
  /// </summary>
  public static class RatingScore
  {
    public const string PriorVotesSettingKey = "RatingPriorVotes";
    public const double DefaultPriorVotes = 20;

    /// <summary>
    /// Votes at which a video's own rating and the average count equally. Changed at runtime from the settings.
    /// </summary>
    public static double PriorVotes { get; set; } = DefaultPriorVotes;

    /// <summary>
    /// Fallback for videos without a vote count yet (not page-scraped since RatingCount exists): about 1 of
    /// 70 viewers votes. Rough value from samples - only used until the full refresh filled RatingCount.
    /// </summary>
    private const double ViewsPerVote = 70;

    /// <summary>Average site rating of the given videos (the value few-vote ratings are pulled towards).</summary>
    public static double Mean(IEnumerable<DbVideoItem> videos)
    {
      double sum = 0;
      var count = 0;
      foreach (var v in videos)
      {
        if (!v.SiteRating.HasValue) continue;
        sum += v.SiteRating.Value;
        count++;
      }
      return count > 0 ? sum / count : 0.5;
    }

    /// <summary>Votes behind the rating - real count if known, otherwise estimated from the views.</summary>
    public static double Votes(DbVideoItem v) =>
      v.RatingCount ?? (v.Views.HasValue ? v.Views.Value / ViewsPerVote : 0);

    /// <summary>Weighted rating 0..1; videos without rating get the mean.</summary>
    public static double Weighted(DbVideoItem v, double mean)
    {
      if (!v.SiteRating.HasValue) return mean;
      var votes = Votes(v);
      var prior = Math.Max(0.1, PriorVotes);
      return (votes * v.SiteRating.Value + prior * mean) / (votes + prior);
    }

    /// <summary>Display text like "100 % (5)" - the real rating plus the vote count when known.</summary>
    public static string Display(DbVideoItem v) =>
      !v.SiteRating.HasValue ? string.Empty
      : v.RatingCount.HasValue ? $"{v.SiteRating.Value * 100:F0} % ({v.RatingCount.Value})"
      : $"{v.SiteRating.Value * 100:F0} %";
  }
}
