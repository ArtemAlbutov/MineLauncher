using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using MineLauncher.Core;

namespace MineLauncher.App.Services;

/// <summary>
/// In-memory bitmap cache for remote images (mod icons, screenshots).
/// One download and one decode per URL, shared by every card that references it.
/// Downloads are bounded so a page of cards does not open one connection per icon, and every card of the
/// catalog starts its own load, so scrolling shows icons as soon as the network answers.
/// </summary>
public static class ImageLoader
{
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Cache = new(StringComparer.Ordinal);

    /// <summary>Images fetched at the same time: ten keeps a scrolling catalog filling in fast.</summary>
    private const int MaxConcurrentDownloads = 10;

    /// <summary>Anything bigger is not an icon or a screenshot; refusing it keeps a hostile page from exhausting memory.</summary>
    private const int MaxImageBytes = 20 * 1024 * 1024;

    /// <summary>
    /// A compressed icon can decode into gigabytes (a 20 MB PNG "bomb"). The header is checked before decoding:
    /// 40 megapixels is far above any real icon or screenshot and still bounds a single bitmap.
    /// </summary>
    private const long MaxDecodedPixels = 40_000_000;

    /// <summary>Bitmaps are cached for the session; beyond this the oldest completed entries are dropped.</summary>
    private const int MaxCachedBitmaps = 2000;

    /// <summary>Disk cache bound: icons are small, so this is months of catalog browsing, not a leak.</summary>
    private const long MaxCacheBytes = 192L * 1024 * 1024;

    private const int MaxCacheFiles = 1500;

    /// <summary>Pruning runs at most once an hour, whatever the number of loaded icons.</summary>
    private static long _lastPruneTicks;

    private static readonly SemaphoreSlim DownloadSlots = new(MaxConcurrentDownloads, MaxConcurrentDownloads);

    /// <summary>
    /// One client for every icon and screenshot of the app: it owns one tuned connection pool and is
    /// reused for the whole session instead of a new client (and a new TLS handshake) per view model.
    /// </summary>
    private static readonly Lazy<HttpClient> SharedClient = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = MaxConcurrentDownloads,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.All,
            // Redirects are followed by DownloadImageAsync, which validates every hop: a public CDN URL must
            // not be able to hand the request over to 127.0.0.1 or 192.168.x.x.
            AllowAutoRedirect = false
        };

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherVersion.UserAgent);
        return client;
    });

    /// <summary>The shared icon client; view models may keep the reference, it is never re-created.</summary>
    public static HttpClient CreateClient() => SharedClient.Value;

    /// <summary>Returns the cached bitmap, or loads it once; null when the URL is missing or the download failed.</summary>
    public static Task<Bitmap?> GetOrLoadAsync(string? url, HttpClient httpClient)
    {
        if (!TryCreatePublicUri(url, out _))
            return Task.FromResult<Bitmap?>(null);

        return Cache.GetOrAdd(url!, key => LoadAsync(key, httpClient));
    }

    /// <summary>
    /// Only a public http(s) address may be fetched. A mod description is untrusted input: an image link to
    /// 127.0.0.1 or 192.168.x.x would make the launcher probe services on the user's own machine.
    /// </summary>
    internal static bool TryCreatePublicUri(string? url, out Uri uri)
    {
        uri = null!;

        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var candidate) ||
            candidate.Scheme is not ("http" or "https") ||
            candidate.IsLoopback)
        {
            return false;
        }

        var host = candidate.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var address) &&
            (IPAddress.IsLoopback(address) || IsPrivate(address)))
        {
            return false;
        }

        uri = candidate;
        return true;
    }

    private static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var v6 = address.GetAddressBytes();
            return address.IsIPv6LinkLocal
                   || address.IsIPv6SiteLocal
                   || (v6[0] & 0xFE) == 0xFC; // fc00::/7, unique local addresses
        }

        var bytes = address.GetAddressBytes();
        return bytes[0] switch
        {
            0 => true,                              // "this" network
            10 => true,                             // private
            100 => bytes[1] is >= 64 and <= 127,    // carrier-grade NAT
            127 => true,                            // loopback
            169 => bytes[1] == 254,                 // link-local
            172 => bytes[1] is >= 16 and <= 31,     // private
            192 => bytes[1] == 168,                 // private
            198 => bytes[1] is 18 or 19,            // benchmarking
            _ => false,
        };
    }

    /// <summary>
    /// Resolves the host before the request: an image URL from a mod description must not make the launcher
    /// probe a service on the local network (DNS name resolving to 127.0.0.1 or 192.168.x.x included).
    /// </summary>
    private static async Task<bool> IsPublicHostAsync(Uri uri)
    {
        if (IPAddress.TryParse(uri.Host, out var literal))
            return !IPAddress.IsLoopback(literal) && !IsPrivate(literal);

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.Host).ConfigureAwait(false);
            return addresses.Length > 0 && addresses.All(a => !IPAddress.IsLoopback(a) && !IsPrivate(a));
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary><c>%APPDATA%\MineLauncher\cache</c>: cleared by the "Очистить кеш" button.</summary>
    public static string CacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MineLauncher",
        "cache");

    private static async Task<Bitmap?> LoadAsync(string url, HttpClient httpClient)
    {
        try
        {
            // Disk cache first: a repeat session (or an offline one) decodes in place, without a network request.
            var bytes = await ReadFromDiskCacheAsync(url).ConfigureAwait(false);
            var fromNetwork = false;
            if (bytes is null || bytes.Length == 0)
            {
                await DownloadSlots.WaitAsync().ConfigureAwait(false);
                try
                {
                    bytes = await DownloadImageAsync(httpClient, url).ConfigureAwait(false);
                    fromNetwork = true;
                }
                finally
                {
                    DownloadSlots.Release();
                }
            }

            if (bytes is null || bytes.Length == 0 || bytes.Length > MaxImageBytes || !HasSafeDimensions(bytes))
            {
                Cache.TryRemove(url, out _);
                return null;
            }

            // Only a fresh download refreshes the cache file. Re-writing bytes that came from the disk cache
            // would bump LastWriteTimeUtc on every view and make the "oldest first" pruning useless.
            if (fromNetwork)
                await WriteToDiskCacheAsync(url, bytes).ConfigureAwait(false);

            // Avalonia bitmaps are thread-affine: decode where the views live.
            var bitmap = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                using var stream = new MemoryStream(bytes);
                return new Bitmap(stream);
            });

            TrimMemoryCache();
            return bitmap;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException
                                       or ArgumentException or NotSupportedException or IOException)
        {
            // A missing icon is a normal state: the UI falls back to a placeholder.
            Cache.TryRemove(url, out _);
            return null;
        }
    }

    /// <summary>
    /// Downloads one image, following redirects only while every hop stays on a public host. A trusted CDN
    /// URL that redirects to 127.0.0.1 or 192.168.x.x must not make the launcher probe the local network.
    /// The body is streamed and capped while reading: the Content-Length header is not trusted.
    /// </summary>
    private static async Task<byte[]?> DownloadImageAsync(HttpClient httpClient, string url)
    {
        var current = new Uri(url);
        for (var hop = 0; hop < 5; hop++)
        {
            if (!TryCreatePublicUri(current.ToString(), out _) ||
                !await IsPublicHostAsync(current).ConfigureAwait(false))
            {
                return null;
            }

            using var response = await httpClient
                .GetAsync(current, HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                if (location.IsAbsoluteUri)
                {
                    current = location;
                }
                else if (Uri.TryCreate(current, location, out var next))
                {
                    current = next;
                }
                else
                {
                    return null;
                }

                continue;
            }

            response.EnsureSuccessStatusCode();

            var declared = response.Content.Headers.ContentLength;
            if (declared is > MaxImageBytes)
                return null;

            await using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var buffer = new MemoryStream(declared is > 0 ? (int)declared.Value : 0);
            var chunk = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(chunk).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxImageBytes)
                    return null;

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        return null;
    }

    private static async Task<byte[]?> ReadFromDiskCacheAsync(string url)
    {
        try
        {
            var path = GetCachePath(url);
            return File.Exists(path)
                ? await File.ReadAllBytesAsync(path).ConfigureAwait(false)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task WriteToDiskCacheAsync(string url, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            await File.WriteAllBytesAsync(GetCachePath(url), bytes).ConfigureAwait(false);
            PruneDiskCacheIfNeeded();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only profile must not break icon loading: the in-memory cache still works.
        }
    }

    /// <summary>
    /// Keeps the icon cache bounded: once an hour the oldest files are removed until both the file count and the
    /// total size fit. Deleting a file another card is reading is harmless — that read already has its bytes.
    /// </summary>
    private static void PruneDiskCacheIfNeeded()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastPruneTicks);
        if (now - last < 60 * 60 * 1000)
            return;

        if (Interlocked.CompareExchange(ref _lastPruneTicks, now, last) != last)
            return;

        try
        {
            var directory = new DirectoryInfo(CacheDirectory);
            if (!directory.Exists)
                return;

            var files = directory.GetFiles()
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToList();

            long total = 0;
            for (var i = 0; i < files.Count; i++)
            {
                total += files[i].Length;
                if (i < MaxCacheFiles && total <= MaxCacheBytes)
                    continue;

                try
                {
                    files[i].Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use or read-only: the next pass tries again.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Pruning is best effort: a failed pass must not break icon loading.
        }
    }

    /// <summary>
    /// Reads only the format header. Unknown formats are allowed (the 20 MB body cap still applies); a known
    /// header with an absurd pixel count is refused before the decoder allocates the bitmap.
    /// </summary>
    internal static bool HasSafeDimensions(byte[] bytes)
    {
        var size = TryReadDimensions(bytes);
        return size is null || (long)size.Value.Width * size.Value.Height <= MaxDecodedPixels;
    }

    private static (int Width, int Height)? TryReadDimensions(byte[] bytes)
    {
        // PNG: signature + IHDR, width/height are big-endian at offsets 16/20.
        if (bytes.Length >= 24 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[12] == 'I' && bytes[13] == 'H' && bytes[14] == 'D' && bytes[15] == 'R')
        {
            return (ReadBigEndianInt32(bytes, 16), ReadBigEndianInt32(bytes, 20));
        }

        // GIF: "GIF8", logical screen width/height are little-endian at offsets 6/8.
        if (bytes.Length >= 10 &&
            bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8')
        {
            return (bytes[6] | bytes[7] << 8, bytes[8] | bytes[9] << 8);
        }

        // JPEG: walk the marker segments up to the first SOF (C0-CF except C4/C8/CC).
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            var offset = 2;
            while (offset + 9 < bytes.Length)
            {
                if (bytes[offset] != 0xFF)
                {
                    offset++;
                    continue;
                }

                var marker = bytes[offset + 1];
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    offset += 2;
                    continue;
                }

                var segmentLength = (bytes[offset + 2] << 8) | bytes[offset + 3];
                if (segmentLength < 2)
                    return null;

                var isStartOfFrame = marker >= 0xC0 && marker <= 0xCF &&
                                     marker is not (0xC4 or 0xC8 or 0xCC);
                if (isStartOfFrame)
                {
                    var height = (bytes[offset + 5] << 8) | bytes[offset + 6];
                    var width = (bytes[offset + 7] << 8) | bytes[offset + 8];
                    return (width, height);
                }

                offset += 2 + segmentLength;
            }
        }

        return null;
    }

    private static int ReadBigEndianInt32(byte[] bytes, int offset)
        => (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];

    /// <summary>
    /// Drops completed entries once the in-memory cache grows past the bound. A bitmap still referenced by a
    /// view stays alive through that reference; only the cache entry disappears.
    /// </summary>
    private static void TrimMemoryCache()
    {
        if (Cache.Count <= MaxCachedBitmaps)
            return;

        foreach (var key in Cache.Keys.Take(Cache.Count - MaxCachedBitmaps))
        {
            if (Cache.TryGetValue(key, out var task) && task.IsCompleted)
                Cache.TryRemove(key, out _);
        }
    }

    private static string GetCachePath(string url)
        => Path.Combine(CacheDirectory, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url))).ToUpperInvariant());
}
