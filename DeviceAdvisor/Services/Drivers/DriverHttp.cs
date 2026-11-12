using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.Services.Drivers;

/// <summary>
/// The one HTTP client every Driver Finder source uses: HTTPS only, a browser-like User-Agent (several vendor
/// support APIs refuse obvious bots), gzip/deflate/brotli, a disk cache for catalogs, and cab extraction through the
/// in-box expand.exe. Nothing here sends user data; callers build URLs from model / hardware ids only.
/// </summary>
public static class DriverHttp
{
    public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = Create(TimeSpan.FromSeconds(60));
    private static readonly HttpClient LongClient = Create(TimeSpan.FromMinutes(45));

    private static HttpClient Create(TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            AutomaticDecompression = DecompressionMethods.All
        };
        var c = new HttpClient(handler) { Timeout = timeout };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        return c;
    }

    /// <summary>%LocalAppData%\DeviceAdvisor\DriverFinder</summary>
    public static string Root => Path.Combine(AppPaths.Root, "DriverFinder");

    public static string CacheDir => Path.Combine(Root, "Cache");
    public static string DownloadDir => Path.Combine(Root, "Downloads");

    private static void RequireHttps(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Driver Finder only talks to vendors over HTTPS: " + url);
    }

    private static HttpRequestMessage Build(HttpMethod method, string url, IDictionary<string, string>? headers, HttpContent? body)
    {
        RequireHttps(url);
        var req = new HttpRequestMessage(method, url) { Content = body };
        if (headers is not null)
            foreach (var (k, v) in headers)
                if (!req.Headers.TryAddWithoutValidation(k, v)) req.Content?.Headers.TryAddWithoutValidation(k, v);
        return req;
    }

    /// <summary>GET a string. Throws HttpRequestException with the status code on a non-success answer.</summary>
    public static async Task<string> GetStringAsync(string url, CancellationToken ct, IDictionary<string, string>? headers = null)
    {
        using var req = Build(HttpMethod.Get, url, headers, null);
        using var res = await Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        await EnsureOk(res, url).ConfigureAwait(false);
        return await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>POST a form or JSON body and read the answer as a string.</summary>
    public static async Task<string> PostStringAsync(string url, HttpContent body, CancellationToken ct, IDictionary<string, string>? headers = null)
    {
        using var req = Build(HttpMethod.Post, url, headers, body);
        using var res = await Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        await EnsureOk(res, url).ConfigureAwait(false);
        return await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public static HttpContent Form(params (string Key, string Value)[] fields) =>
        new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    public static HttpContent Json(string json) => new StringContent(json, Encoding.UTF8, "application/json");

    /// <summary>
    /// Returns a local copy of <paramref name="url"/> under the cache, downloading it when missing or older than
    /// <paramref name="ttl"/>. When the download fails and a stale copy exists, the stale copy is returned (and
    /// <c>stale</c> is true) so a flaky vendor CDN does not blank the report.
    /// </summary>
    public static async Task<(string Path, bool Stale)> GetCachedFileAsync(string url, string cacheName, TimeSpan ttl, CancellationToken ct,
        IProgress<string>? progress = null, IDictionary<string, string>? headers = null)
    {
        Directory.CreateDirectory(CacheDir);
        var path = Path.Combine(CacheDir, SafeName(cacheName));
        if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < ttl && new FileInfo(path).Length > 0)
            return (path, false);
        try
        {
            await DownloadAsync(url, path, ct, progress, headers).ConfigureAwait(false);
            return (path, false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            Log.Warn("app-drivers", $"Catalog refresh failed, using the cached copy of {cacheName}: {ex.Message}");
            return (path, true);
        }
    }

    /// <summary>Cached string variant of <see cref="GetCachedFileAsync"/> for JSON/XML answers.</summary>
    public static async Task<string> GetCachedStringAsync(string url, string cacheName, TimeSpan ttl, CancellationToken ct,
        IDictionary<string, string>? headers = null)
    {
        var (path, _) = await GetCachedFileAsync(url, cacheName, ttl, ct, null, headers).ConfigureAwait(false);
        return await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>Streams a URL to a file (via a .part file, renamed when complete), reporting progress every ~1 MB.</summary>
    public static async Task DownloadAsync(string url, string destination, CancellationToken ct, IProgress<string>? progress = null,
        IDictionary<string, string>? headers = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var part = destination + ".part";
        using var req = Build(HttpMethod.Get, url, headers, null);
        using var res = await LongClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureOk(res, url).ConfigureAwait(false);
        // A redirect must not leave HTTPS.
        if (res.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("The download was redirected off HTTPS to " + final);
        var total = res.Content.Headers.ContentLength ?? 0;
        var name = Path.GetFileName(destination);
        await using (var src = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
        {
            var buffer = new byte[1 << 16];
            long done = 0, lastReport = 0;
            var sw = Stopwatch.StartNew();
            int n;
            while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
                if (progress is not null && done - lastReport >= 1 << 20)
                {
                    lastReport = done;
                    var rate = sw.Elapsed.TotalSeconds > 0 ? done / sw.Elapsed.TotalSeconds : 0;
                    progress.Report(total > 0
                        ? $"Downloading {name}: {Fmt.Bytes(done)} of {Fmt.Bytes(total)} ({done * 100 / total}%) · {Fmt.Bytes((long)rate)}/s"
                        : $"Downloading {name}: {Fmt.Bytes(done)} · {Fmt.Bytes((long)rate)}/s");
                }
            }
        }
        if (File.Exists(destination)) File.Delete(destination);
        File.Move(part, destination);
    }

    /// <summary>The final URL after redirects, without downloading the body (HEAD, falling back to a ranged GET).</summary>
    public static async Task<Uri?> ResolveAsync(string url, CancellationToken ct)
    {
        RequireHttps(url);
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var res = await Client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (res.IsSuccessStatusCode) return res.RequestMessage?.RequestUri;
        }
        catch (HttpRequestException)
        {
        }
        using var get = new HttpRequestMessage(HttpMethod.Get, url);
        get.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
        using var r2 = await Client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        return r2.IsSuccessStatusCode ? r2.RequestMessage?.RequestUri : null;
    }

    /// <summary>Extracts a .cab with the in-box expand.exe into <paramref name="destDir"/> (created fresh).</summary>
    public static async Task<string> ExtractCabAsync(string cabPath, string destDir, CancellationToken ct, string filter = "*")
    {
        if (Directory.Exists(destDir)) Directory.Delete(destDir, true);
        Directory.CreateDirectory(destDir);
        var expand = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "expand.exe");
        var psi = new ProcessStartInfo(expand, $"\"{cabPath}\" -F:{filter} \"{destDir}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("expand.exe could not be started.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"expand.exe failed ({p.ExitCode}) on {Path.GetFileName(cabPath)}: {(await stderr).Trim()} {(await stdout).Trim()}".Trim());
        return destDir;
    }

    /// <summary>True when <paramref name="url"/> is HTTPS and its host matches one of the allowed hosts (exact, or ".suffix").</summary>
    public static bool IsAllowedHost(string url, IEnumerable<string> allowed)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return false;
        var host = u.Host.ToLowerInvariant();
        foreach (var a in allowed)
        {
            var rule = a.ToLowerInvariant();
            if (rule.StartsWith('.') ? host.EndsWith(rule, StringComparison.Ordinal) || host == rule[1..] : host == rule) return true;
        }
        return false;
    }

    public static string SafeName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name) sb.Append(bad.Contains(ch) ? '_' : ch);
        return sb.ToString();
    }

    private static async Task EnsureOk(HttpResponseMessage res, string url)
    {
        if (res.IsSuccessStatusCode) return;
        string snippet = "";
        try
        {
            snippet = (await res.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
            if (snippet.Length > 160) snippet = snippet[..160] + "…";
        }
        catch
        {
        }
        throw new HttpRequestException($"HTTP {(int)res.StatusCode} {res.ReasonPhrase} from {new Uri(url).Host}" + (snippet.Length > 0 ? ": " + snippet : ""), null, res.StatusCode);
    }
}
