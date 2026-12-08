using System.Net;
using System.Net.Sockets;

namespace vrScraper.Services
{
  /// <summary>
  /// HTTP handler with a browser-like connection strategy ("Happy Eyeballs" light):
  /// IPv4 and IPv6 addresses are tried alternately (IPv4 first), each attempt limited to a few seconds.
  /// .NET otherwise walks all addresses of one family in DNS order and waits for the full TCP timeout
  /// on each - a broken IPv6 route to a site then looks like the site being down, while browsers
  /// silently fall back to IPv4.
  /// </summary>
  public static class ResilientHttp
  {
    private static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Minimum gap between two request starts per host, shared by ALL clients of the app (API, pages,
    /// stream lookups, proxy). Sites rate-limit by request density over time - bursts trigger IP blocks.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TimeSpan> MinIntervalPerHost = new(StringComparer.OrdinalIgnoreCase)
    {
      ["www.eporner.com"] = TimeSpan.FromMilliseconds(DefaultEpornerIntervalMs),
    };

    /// <summary>Default gap between requests to www.eporner.com (setting <see cref="EpornerIntervalSettingKey"/>).</summary>
    public const int DefaultEpornerIntervalMs = 500; // VPN-Test 2026-12-08: bis 0,25 s ohne Sperre und Qualitaetsverlust, 0,5 s = doppelter Abstand
    public const string EpornerIntervalSettingKey = "Site:eporner.com:RequestIntervalMs";

    /// <summary>Changes the gap for a host at runtime (from the settings) - applies to the next request.</summary>
    public static void SetMinInterval(string host, TimeSpan interval) =>
      MinIntervalPerHost[host] = interval < TimeSpan.FromMilliseconds(250) ? TimeSpan.FromMilliseconds(250) : interval;

    public static TimeSpan GetMinInterval(string host) =>
      MinIntervalPerHost.TryGetValue(host, out var i) ? i : TimeSpan.Zero;

    public static HttpMessageHandler CreateHandler(bool decompress = true, bool allowAutoRedirect = true, int maxRedirects = 5, bool useCookies = false)
      => new HostRateLimitHandler(CreateSocketsHandler(decompress, allowAutoRedirect, maxRedirects, useCookies));

    private static SocketsHttpHandler CreateSocketsHandler(bool decompress, bool allowAutoRedirect, int maxRedirects, bool useCookies)
    {
      return new SocketsHttpHandler
      {
        AllowAutoRedirect = allowAutoRedirect,
        MaxAutomaticRedirections = maxRedirects,
        UseCookies = useCookies,
        AutomaticDecompression = decompress
          ? DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
          : DecompressionMethods.None,
        // Neue DNS-Ergebnisse regelmaessig beruecksichtigen
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(30),
        ConnectCallback = ConnectAsync
      };
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
      var endpoint = context.DnsEndPoint;
      var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken);
      var v4 = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();
      var v6 = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).ToList();

      // Abwechselnd, IPv4 zuerst
      var ordered = new List<IPAddress>(addresses.Length);
      for (var i = 0; i < Math.Max(v4.Count, v6.Count); i++)
      {
        if (i < v4.Count) ordered.Add(v4[i]);
        if (i < v6.Count) ordered.Add(v6[i]);
      }

      Exception? lastError = null;
      foreach (var address in ordered)
      {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCts.CancelAfter(PerAttemptTimeout);
        try
        {
          await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), attemptCts.Token);
          return new NetworkStream(socket, ownsSocket: true);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
          socket.Dispose();
          lastError = ex;
        }
        catch
        {
          socket.Dispose();
          throw;
        }
      }

      throw new HttpRequestException(
        $"Could not connect to {endpoint.Host}:{endpoint.Port} on any of {ordered.Count} addresses - " +
        "if this persists while other sites work, the site is probably blocking this IP for a while (wait 30-60 min)", lastError);
    }

    /// <summary>Enforces <see cref="MinIntervalPerHost"/> across all handler instances (static gate per host).</summary>
    private sealed class HostRateLimitHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
      private sealed class Gate
      {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public DateTime NextAllowedUtc = DateTime.MinValue;
      }

      private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Gate> Gates = new(StringComparer.OrdinalIgnoreCase);

      protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
      {
        var host = request.RequestUri?.Host;
        if (host != null && MinIntervalPerHost.TryGetValue(host, out var interval))
        {
          var gate = Gates.GetOrAdd(host, _ => new Gate());
          await gate.Lock.WaitAsync(cancellationToken);
          try
          {
            var wait = gate.NextAllowedUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
              await Task.Delay(wait, cancellationToken);
            // +-20 % Jitter, damit kein starres Muster entsteht
            var jitter = interval.TotalMilliseconds * (Random.Shared.NextDouble() * 0.4 - 0.2);
            gate.NextAllowedUtc = DateTime.UtcNow + interval + TimeSpan.FromMilliseconds(jitter);
          }
          finally
          {
            gate.Lock.Release();
          }
        }

        return await base.SendAsync(request, cancellationToken);
      }
    }
  }
}
