using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace vrScraper.Scrapers
{
  /// <summary>
  /// Client for the official Eporner API v2 (https://www.eporner.com/api/v2/).
  /// Follows the documented usage rules: one request at a time, honor Retry-After on 503/429,
  /// never treat a 503 as an empty result.
  /// </summary>
  public sealed class EpornerApiClient
  {
    private const string BaseUrl = "https://www.eporner.com/api/v2/";
    private const int MaxRetries = 5;
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromMinutes(5);

    // Global: the docs ask for one request at a time - across all features of the app
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    private static readonly HttpClient Http = CreateClient();

    private readonly ILogger _logger;

    public EpornerApiClient(ILogger logger) => _logger = logger;

    private static HttpClient CreateClient()
    {
      var client = new HttpClient(vrScraper.Services.ResilientHttp.CreateHandler())
      {
        BaseAddress = new Uri(BaseUrl),
        Timeout = TimeSpan.FromSeconds(60)
      };
      client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
      client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
      return client;
    }

    /// <summary>Extracts the 11-character video id from a video link (both /video-ID/ and legacy /hd-porn/ID/).</summary>
    public static string? ExtractVideoId(string? link)
    {
      if (string.IsNullOrEmpty(link)) return null;
      var m = Regex.Match(link, @"/(?:video-|hd-porn/)([A-Za-z0-9]{11})(?:/|$)");
      return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Extracts the numeric video id (our SiteVideoId) from a thumbnail url like .../19227591/14_240.jpg.</summary>
    public static string? ExtractNumericId(string? thumbnailUrl)
    {
      if (string.IsNullOrEmpty(thumbnailUrl)) return null;
      var m = Regex.Match(thumbnailUrl, @"/(\d+)/[^/]+\.jpg", RegexOptions.IgnoreCase);
      return m.Success ? m.Groups[1].Value : null;
    }

    public async Task<ApiSearchResult> SearchAsync(string query, int page, int perPage, string order,
      DateTime? addedAfterUtc, string fields, CancellationToken ct)
    {
      var url = $"video/search/?query={Uri.EscapeDataString(query)}&page={page}&per_page={perPage}&order={order}" +
                $"&thumbs=default&thumbsize=medium&fields={fields}&format=json";
      if (addedAfterUtc.HasValue)
        url += $"&added_after={new DateTimeOffset(DateTime.SpecifyKind(addedAfterUtc.Value, DateTimeKind.Utc)).ToUnixTimeSeconds()}";

      return await GetJsonAsync<ApiSearchResult>(url, ct)
             ?? throw new ScrapeBlockedException("Empty search reply from Eporner API");
    }

    /// <summary>Returns the video, or null when the API answers with an empty list (no such video).</summary>
    public async Task<ApiVideo?> GetVideoAsync(string videoId, string fields, CancellationToken ct)
    {
      var json = await GetStringAsync($"video/id/?id={Uri.EscapeDataString(videoId)}&thumbs=default&thumbsize=medium&fields={fields}&format=json", ct);
      var trimmed = json.TrimStart();
      if (trimmed.StartsWith('['))
        return null; // "[]" = no such video
      return JsonSerializer.Deserialize<ApiVideo>(json)
             ?? throw new ScrapeBlockedException($"Unreadable reply for video {videoId}");
    }

    /// <summary>Status for up to 100 ids. Returns id -> status (active, removed, unavailable, unknown).</summary>
    public async Task<Dictionary<string, ApiStatusEntry>> GetStatusAsync(IReadOnlyCollection<string> videoIds, CancellationToken ct)
    {
      if (videoIds.Count is 0 or > 100)
        throw new ArgumentException("1 to 100 ids per request", nameof(videoIds));

      var reply = await GetJsonAsync<ApiStatusList>($"video/status/?id={string.Join(",", videoIds.Select(Uri.EscapeDataString))}", ct)
                  ?? throw new ScrapeBlockedException("Empty status reply from Eporner API");

      // Sanity: the API answers one entry per id asked - anything else is not trustworthy
      if (reply.Videos.Count != videoIds.Count)
        throw new ScrapeBlockedException($"Status reply has {reply.Videos.Count} entries for {videoIds.Count} ids");

      return reply.Videos.ToDictionary(v => v.Id, v => v);
    }

    /// <summary>One page of the performer directory (sorted by popularity).</summary>
    public async Task<ApiPornstarList> GetPornstarsAsync(int page, int perPage, CancellationToken ct)
    {
      return await GetJsonAsync<ApiPornstarList>($"pornstars/?page={page}&per_page={perPage}", ct)
             ?? throw new ScrapeBlockedException("Empty pornstar reply from Eporner API");
    }

    /// <summary>Separate client for the large removed-videos list (~160 MB): long timeout, streamed.</summary>
    private static readonly HttpClient ListHttp = CreateListClient();

    private static HttpClient CreateListClient()
    {
      var client = new HttpClient(vrScraper.Services.ResilientHttp.CreateHandler()) { Timeout = TimeSpan.FromMinutes(15) };
      client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
      return client;
    }

    /// <summary>
    /// Downloads the site's list of ALL removed video ids (one request, ~13 million ids, redirects to
    /// /sitemap/removed.csv) and returns those contained in <paramref name="ourIds"/>. Streamed line by line,
    /// so memory stays small. Throws if the list looks incomplete - then nothing may be deleted.
    /// </summary>
    public async Task<HashSet<string>> FindRemovedAsync(IReadOnlySet<string> ourIds, Action<long>? progress, CancellationToken ct)
    {
      using var response = await ListHttp.GetAsync(BaseUrl + "video/removed/?format=txt", HttpCompletionOption.ResponseHeadersRead, ct);
      if (!response.IsSuccessStatusCode)
        throw new ScrapeBlockedException($"Removed-videos list: HTTP {(int)response.StatusCode}");

      var found = new HashSet<string>();
      long lines = 0;
      await using var stream = await response.Content.ReadAsStreamAsync(ct);
      using var reader = new StreamReader(stream);
      while (await reader.ReadLineAsync(ct) is { } line)
      {
        lines++;
        var id = line.Trim();
        if (id.Length > 0 && ourIds.Contains(id))
          found.Add(id);
        if (lines % 500_000 == 0)
          progress?.Invoke(lines);
      }

      // Dez 2026: ~13,4 Mio. Eintraege - deutlich weniger heisst abgebrochen/kaputt
      if (lines < 5_000_000)
        throw new ScrapeBlockedException($"Removed-videos list looks incomplete ({lines:N0} lines) - nothing changed");
      _logger.LogInformation("Removed-videos list: {Lines:N0} ids, {Found} of ours", lines, found.Count);
      return found;
    }

    private async Task<T?> GetJsonAsync<T>(string relativeUrl, CancellationToken ct)
    {
      var json = await GetStringAsync(relativeUrl, ct);
      return JsonSerializer.Deserialize<T>(json);
    }

    private async Task<string> GetStringAsync(string relativeUrl, CancellationToken ct)
    {
      for (var attempt = 1; ; attempt++)
      {
        HttpResponseMessage response;
        await OneAtATime.WaitAsync(ct);
        try
        {
          response = await Http.GetAsync(relativeUrl, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
          var reason = ex.GetBaseException().Message;
          if (attempt >= MaxRetries)
            throw new ScrapeBlockedException($"Eporner API not reachable after {MaxRetries} attempts: {reason}");
          _logger.LogWarning("Eporner API request failed ({Message}), retry {Attempt}/{Max}", reason, attempt, MaxRetries);
          // Wachsende Pause - bei einer Sperre hilft schnelles Nachfragen nicht, es verlaengert sie eher
          await Task.Delay(TimeSpan.FromSeconds(15 * attempt), ct);
          continue;
        }
        finally
        {
          OneAtATime.Release();
        }

        using (response)
        {
          if (response.IsSuccessStatusCode)
            return await response.Content.ReadAsStringAsync(ct);

          // 503 (and 429): wait as told and ask again - never an empty result
          if (response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests)
          {
            if (attempt >= MaxRetries)
              throw new ScrapeBlockedException($"Eporner API still unavailable after {MaxRetries} attempts (HTTP {(int)response.StatusCode})");

            var wait = response.Headers.RetryAfter?.Delta
                       ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null)
                       ?? TimeSpan.FromSeconds(10 * attempt);
            if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
            if (wait > MaxRetryWait) wait = MaxRetryWait;

            _logger.LogWarning("Eporner API answered {Status}, waiting {Seconds}s (Retry-After), attempt {Attempt}/{Max}",
              (int)response.StatusCode, (int)wait.TotalSeconds, attempt, MaxRetries);
            await Task.Delay(wait, ct);
            continue;
          }

          var body = await response.Content.ReadAsStringAsync(ct);
          throw new ScrapeBlockedException($"Eporner API HTTP {(int)response.StatusCode} for {relativeUrl}: {Truncate(body, 300)}");
        }
      }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
  }

  // ----- API v2 response models (only the fields we use; unknown fields are ignored) -----

  public sealed class ApiSearchResult
  {
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("page")] public int Page { get; set; }
    [JsonPropertyName("total_count")] public int TotalCount { get; set; }
    [JsonPropertyName("total_pages")] public int TotalPages { get; set; }
    [JsonPropertyName("videos")] public List<ApiVideo> Videos { get; set; } = [];
  }

  public sealed class ApiVideo
  {
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("keywords")] public string? Keywords { get; set; }
    [JsonPropertyName("views")] public long Views { get; set; }
    [JsonPropertyName("rate")] public string? Rate { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("added")] public string? Added { get; set; }
    [JsonPropertyName("length_sec")] public int LengthSec { get; set; }
    [JsonPropertyName("default_thumb")] public ApiThumb? DefaultThumb { get; set; }
    [JsonPropertyName("categories")] public List<ApiCategory>? Categories { get; set; }
    [JsonPropertyName("pornstars")] public List<ApiPornstar>? Pornstars { get; set; }
    [JsonPropertyName("quality")] public ApiQuality? Quality { get; set; }

    /// <summary>Rating normalized to 0..1 like the page scraper stores it (API: 0..5).</summary>
    /// <summary>Rating 0..1, or null for "0.00" - the API reports videos without any vote as 0.00, not as unrated.</summary>
    public double? RatingNormalized =>
      double.TryParse(Rate, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) && r > 0
        ? Math.Clamp(r / 5.0, 0, 1)
        : null;

    /// <summary>Same selection as the listing scraper: VR video with 4K (2160p).</summary>
    public bool IsVr4K => Quality is { Vr: true, Max: "2160p" };

    /// <summary>
    /// "added" in UTC. The API gives Eporner's local time without zone - the video page shows the same moment
    /// as "2026-11-18T22:24:18+01:00", i.e. Central European time (with DST).
    /// </summary>
    public DateTime? AddedUtc
    {
      get
      {
        if (!DateTime.TryParseExact(Added, "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
              System.Globalization.DateTimeStyles.None, out var local))
          return null;
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // Zeitumstellung im Fruehjahr: 02:00-02:59 gibt es lokal nicht - ConvertTimeToUtc wuerde werfen
        if (SiteTimeZone.IsInvalidTime(local))
          local = local.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, SiteTimeZone);
      }
    }

    private static readonly TimeZoneInfo SiteTimeZone =
      TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Berlin", out var tz) ? tz
      : TimeZoneInfo.TryFindSystemTimeZoneById("W. Europe Standard Time", out var tzWin) ? tzWin
      : TimeZoneInfo.Utc;
  }

  public sealed class ApiThumb
  {
    [JsonPropertyName("src")] public string Src { get; set; } = "";
  }

  public sealed class ApiCategory
  {
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("slug")] public string Slug { get; set; } = "";
  }

  public sealed class ApiPornstar
  {
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
  }

  public sealed class ApiPornstarList
  {
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("total_count")] public int TotalCount { get; set; }
    [JsonPropertyName("total_pages")] public int TotalPages { get; set; }
    [JsonPropertyName("pornstars")] public List<ApiPornstarEntry> Pornstars { get; set; } = [];
  }

  public sealed class ApiPornstarEntry
  {
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("gender")] public string? Gender { get; set; }
    [JsonPropertyName("videos")] public int Videos { get; set; }
  }

  public sealed class ApiQuality
  {
    [JsonPropertyName("max")] public string? Max { get; set; }
    [JsonPropertyName("vr")] public bool Vr { get; set; }
    [JsonPropertyName("fps")] public int Fps { get; set; }
  }

  public sealed class ApiStatusList
  {
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("videos")] public List<ApiStatusEntry> Videos { get; set; } = [];
  }

  public sealed class ApiStatusEntry
  {
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("removed_at")] public string? RemovedAt { get; set; }

    public bool IsActive => Status == "active";
    /// <summary>"removed" (gone for good) or "unknown" (no video with this id) - candidates for deletion.</summary>
    public bool IsGone => Status is "removed" or "unknown";
  }
}
