namespace vrScraper.Scrapers
{
  /// <summary>
  /// Shared pacing for requests against a site: time-of-day base delay, exponential backoff on
  /// consecutive errors, slight progressive slowdown on long runs and random jitter.
  /// </summary>
  /// <param name="errorBackoffOnly">
  /// True for requests that already pass the central per-host gate (ResilientHttp): no base pause, only the
  /// growing pause after consecutive errors. False for hosts without a gate (time-of-day based pacing).
  /// </param>
  public sealed class AdaptiveThrottle(ILogger logger, double speedFactor = 1.0, int minDelayMs = 1500, bool errorBackoffOnly = false)
  {
    private const int MaxDelayMs = 300_000;
    private int _requestIndex;

    public int ConsecutiveErrors { get; private set; }

    public void RegisterSuccess() => ConsecutiveErrors = 0;

    public void RegisterError() => ConsecutiveErrors++;

    public Task WaitAsync(CancellationToken cancellationToken) => Task.Delay(NextDelayMs(), cancellationToken);

    public int NextDelayMs()
    {
      if (errorBackoffOnly)
      {
        if (ConsecutiveErrors == 0) return 0;
        var backoff = 2000 * Math.Pow(2, Math.Min(ConsecutiveErrors, 6));
        logger.LogWarning("Consecutive errors: {Count}, pausing {Delay}ms", ConsecutiveErrors, (int)backoff);
        return (int)Math.Min(backoff * (1 + Random.Shared.Next(-25, 26) / 100.0), MaxDelayMs);
      }

      // Lokale Uhrzeit: die Zeitfenster beziehen sich auf den Tagesrhythmus hier
      var hour = DateTime.Now.Hour;
      double delay;
      if (hour >= 22 || hour < 6)
        delay = 2000;   // Nacht: wenig Traffic auf der Gegenseite
      else if (hour >= 9 && hour <= 17)
        delay = 5000;   // Tagsueber: am defensivsten
      else
        delay = 3000;   // Uebergang

      delay *= speedFactor;

      if (ConsecutiveErrors > 0)
      {
        delay *= Math.Pow(2, Math.Min(ConsecutiveErrors, 6));
        logger.LogWarning("Consecutive errors: {Count}, delay increased to {Delay}ms", ConsecutiveErrors, (int)delay);
      }

      // Lange Laeufe leicht verlangsamen (+5 % je 200 Requests, max. +50 %)
      delay *= 1.0 + Math.Min(_requestIndex++ / 200 * 0.05, 0.5);

      // Jitter +-25 %
      delay *= 1 + Random.Shared.Next(-25, 26) / 100.0;

      return (int)Math.Clamp(delay, minDelayMs, MaxDelayMs);
    }
  }
}
