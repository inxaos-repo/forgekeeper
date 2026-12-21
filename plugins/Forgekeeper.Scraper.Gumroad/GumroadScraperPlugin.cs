using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Forgekeeper.PluginSdk;
using Microsoft.Extensions.Logging;

namespace Forgekeeper.Scraper.Gumroad;

/// <summary>
/// Gumroad buyer-library scraper. Enumerates gumroad.com/library with a website session
/// cookie (GUMROAD_SESSION), then downloads every file on each purchase's content page
/// (gumroad.com/d/&lt;token&gt;). Gumroad's public/seller API and MCP do not expose buyer
/// downloads, so this uses the same pages the browser does.
///
/// The host (PluginHostService) owns DRY_RUN, NEW_ONLY, MAX_ITEMS, failed-ledger and
/// folder layout (sources/gumroad/&lt;creator&gt;/&lt;product&gt;/).
/// </summary>
public class GumroadScraperPlugin : ILibraryScraper
{
    internal const string BaseUrl = "https://gumroad.com";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    private readonly HttpMessageHandler? _handlerOverride;
    private HttpClient? _http;
    internal Func<TimeSpan, CancellationToken, Task> Delay = (t, ct) => Task.Delay(t, ct);
    /// <summary>Free bytes on the volume holding <paramref name="dir"/> (overridable for tests).</summary>
    internal Func<string, long> FreeSpace = dir =>
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
        catch { return long.MaxValue; }
    };

    public GumroadScraperPlugin() { }
    internal GumroadScraperPlugin(HttpMessageHandler handler) { _handlerOverride = handler; }

    public string SourceSlug => "gumroad";
    public string SourceName => "Gumroad";
    public string Description => "Syncs files from your Gumroad buyer library (purchases) using a website session cookie.";
    public string Version => "1.0.0";
    public bool RequiresBrowserAuth => false;

    public IReadOnlyList<PluginConfigField> ConfigSchema =>
    [
        new() { Key = "GUMROAD_SESSION", Label = "Gumroad Website Session", Type = PluginConfigFieldType.Secret, Required = true,
            HelpText = "Value of the remember_user_token cookie from a logged-in gumroad.com browser session, or a full Cookie header (remember_user_token=...; _gumroad_app_session=...)." },
        new() { Key = "DRY_RUN", Label = "Dry run (list only, no downloads)", Type = PluginConfigFieldType.Bool, DefaultValue = "true" },
        new() { Key = "NEW_ONLY", Label = "Only download purchases not already in the library", Type = PluginConfigFieldType.Bool, DefaultValue = "true" },
        new() { Key = "MAX_ITEMS", Label = "Max purchases per sync (0 = unlimited)", Type = PluginConfigFieldType.Number, DefaultValue = "25" },
        new() { Key = "DELAY_MS", Label = "Delay between requests (ms)", Type = PluginConfigFieldType.Number, DefaultValue = "2000" },
        new() { Key = "INCLUDE_ARCHIVED", Label = "Include archived purchases", Type = PluginConfigFieldType.Bool, DefaultValue = "true" },
        new() { Key = "EXTRACT_ARCHIVES", Label = "Extract downloaded .zip files", Type = PluginConfigFieldType.Bool, DefaultValue = "true" },
        new() { Key = "DELETE_ARCHIVES", Label = "Delete .zip after successful extraction", Type = PluginConfigFieldType.Bool, DefaultValue = "false" },
        new() { Key = "MIN_FREE_GB", Label = "Keep at least this much free space (GB)", Type = PluginConfigFieldType.Number, DefaultValue = "20" },
    ];

    // ── auth ────────────────────────────────────────────────────────────────

    public async Task<AuthResult> AuthenticateAsync(PluginContext context, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Cfg(context, "GUMROAD_SESSION")))
            return AuthResult.Failed("GUMROAD_SESSION is not set. Copy the remember_user_token cookie from a logged-in gumroad.com browser into the plugin config.");
        var (status, html) = await GetPageAsync(context, "/library", ct);
        if (status != HttpStatusCode.OK || GumroadParser.ExtractPage(html) is not { } page || !GumroadParser.IsLibraryPage(page.Component))
            return AuthResult.Failed($"Gumroad session rejected (HTTP {(int)status}); refresh GUMROAD_SESSION.");
        return AuthResult.Success("Gumroad session valid");
    }

    public Task<AuthResult> HandleAuthCallbackAsync(PluginContext context, IDictionary<string, string> callbackParams, CancellationToken ct = default)
        => Task.FromResult(AuthResult.Failed("Gumroad uses a session cookie; no callback flow."));

    public string? GetAdminPageHtml(PluginContext context) => null;

    // ── manifest ────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ScrapedModel>> FetchManifestAsync(PluginContext context, Stream? uploadedManifest = null, CancellationToken ct = default)
    {
        var entries = new List<GumroadLibraryEntry>();
        await CollectAsync(context, "/library", archived: false, entries, ct);
        if (IsTrue(Cfg(context, "INCLUDE_ARCHIVED", "true")))
            await CollectAsync(context, "/library?show_archived_only=true", archived: true, entries, ct, onlyIfArchived: true);

        var models = entries
            .GroupBy(e => e.PurchaseId).Select(g => g.First())
            .Select(e => new ScrapedModel
            {
                ExternalId = e.PurchaseId,
                Name = e.DisplayName,
                CreatorName = e.CreatorName,
                CreatorUsername = CreatorUsername(e.CreatorProfileUrl),
                Type = "3d-model",
                Acquisitions = [new ScrapedAcquisition { Source = "gumroad", Method = "purchase", Reference = e.PurchaseId }],
                Extra = new Dictionary<string, object>
                {
                    ["token"] = e.Token,
                    ["downloadUrl"] = e.DownloadUrl,
                    ["productName"] = e.ProductName,
                    ["variants"] = e.Variants.ToList(),
                    ["archived"] = e.Archived,
                    ["thumbnailUrl"] = e.ThumbnailUrl ?? "",
                    ["creatorProfileUrl"] = e.CreatorProfileUrl ?? "",
                },
            }).ToList();
        context.Logger.LogInformation("[gumroad] Library: {Count} downloadable purchases", models.Count);
        return models;
    }

    private async Task CollectAsync(PluginContext context, string path, bool archived, List<GumroadLibraryEntry> into, CancellationToken ct, bool onlyIfArchived = false)
    {
        int page = 1, pages = 1;
        do
        {
            var url = page == 1 ? path : path + (path.Contains('?') ? "&" : "?") + "page=" + page;
            var (status, html) = await GetPageAsync(context, url, ct);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new PluginAuthExpiredException("Gumroad session expired; refresh GUMROAD_SESSION.");
            if (status != HttpStatusCode.OK)
                throw new HttpRequestException($"Gumroad {url} returned HTTP {(int)status}");
            var pg = GumroadParser.ExtractPage(html);
            if (pg is null || !GumroadParser.IsLibraryPage(pg.Value.Component))
            {
                if (onlyIfArchived) return; // archived view not available: ignore
                throw new PluginAuthExpiredException("Gumroad did not return the library (logged out?); refresh GUMROAD_SESSION.");
            }
            var (entries, p, ps, archivedCount) = GumroadParser.ParseLibrary(pg.Value.Props, archived);
            if (onlyIfArchived && page == 1 && archivedCount == 0 && !archived) return;
            into.AddRange(entries);
            pages = Math.Max(ps, 1);
            page = p + 1;
            if (page <= pages) await Pace(context, ct);
        } while (page <= pages && page < 200);
    }

    // ── scrape ──────────────────────────────────────────────────────────────

    public async Task<ScrapeResult> ScrapeModelAsync(PluginContext context, ScrapedModel model, CancellationToken ct = default)
    {
        var dir = context.ModelDirectory ?? throw new InvalidOperationException("ModelDirectory not set by host");
        Directory.CreateDirectory(dir);
        var token = model.Extra?.TryGetValue("token", out var t) == true ? t?.ToString() : null;
        if (string.IsNullOrEmpty(token)) return ScrapeResult.Failure("No Gumroad download token for purchase " + model.ExternalId);

        var (status, html) = await GetPageAsync(context, "/d/" + token, ct);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return ScrapeResult.TokenExpired($"Gumroad /d/{token} HTTP {(int)status}");
        if (status != HttpStatusCode.OK) return ScrapeResult.Failure($"Gumroad /d/{token} HTTP {(int)status}");
        var page = GumroadParser.ExtractPage(html);
        if (page is null) return ScrapeResult.TokenExpired("Gumroad download page not readable (logged out?)");
        var purchase = GumroadParser.ParseDownloadPage(page.Value.Props);
        if (purchase.Files.Count == 0) return ScrapeResult.Skip("Purchase has no downloadable files");

        // Free-space guard: total download (x2 when extracting) + MIN_FREE_GB must fit.
        var extract = IsTrue(Cfg(context, "EXTRACT_ARCHIVES", "true"));
        long need = purchase.Files.Sum(f => f.Size ?? 0);
        if (extract) need += purchase.Files.Where(f => f.IsZip).Sum(f => f.Size ?? 0);
        long minFree = (long)(double.TryParse(Cfg(context, "MIN_FREE_GB", "20"), out var g) ? g : 20) * 1024L * 1024 * 1024;
        var free = FreeSpace(dir);
        if (free < need + minFree)
            return ScrapeResult.Failure($"Not enough free space: need {need / 1048576} MiB + {minFree / 1073741824} GiB reserve, have {free / 1048576} MiB");

        var files = new List<DownloadedFile>();
        var metaFiles = new List<Dictionary<string, object?>>();
        foreach (var f in purchase.Files)
        {
            ct.ThrowIfCancellationRequested();
            var dest = Path.Combine(dir, f.LocalName);
            var existing = new FileInfo(dest);
            if (!(existing.Exists && f.Size is > 0 && existing.Length == f.Size))
            {
                await Pace(context, ct);
                context.Progress.Report(new ScrapeProgress { Status = "downloading", CurrentItem = $"{model.Name}: {f.LocalName}" });
                var err = await DownloadAsync(context, f, dest, ct);
                if (err is not null)
                {
                    if (err.StartsWith("AUTH:")) return ScrapeResult.TokenExpired(err[5..]);
                    return ScrapeResult.Failure($"{f.LocalName}: {err}");
                }
            }
            var size = new FileInfo(dest).Length;
            string? extractedTo = null;
            if (extract && f.IsZip)
            {
                var target = Path.Combine(dir, GumroadParser.SafeFileName(Path.GetFileNameWithoutExtension(f.LocalName)));
                try
                {
                    var n = ExtractZip(dest, target);
                    extractedTo = Path.GetFileName(target);
                    context.Logger.LogInformation("[gumroad] Extracted {Zip}: {Count} entries", f.LocalName, n);
                    if (IsTrue(Cfg(context, "DELETE_ARCHIVES", "false"))) File.Delete(dest);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    context.Logger.LogWarning("[gumroad] Could not extract {Zip}: {Err} (kept archive)", f.LocalName, ex.Message);
                }
            }
            files.Add(new DownloadedFile { Filename = f.LocalName, LocalPath = dest, Size = size, IsArchive = f.IsZip });
            metaFiles.Add(new() { ["filename"] = f.LocalName, ["localPath"] = f.LocalName, ["size"] = size, ["fileId"] = f.Id, ["extractedTo"] = extractedTo });
        }

        await TryDownloadThumbnailAsync(context, model, dir, ct);
        var metaPath = Path.Combine(dir, "metadata.json");
        await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(BuildMetadata(model, purchase, token!, metaFiles),
            new JsonSerializerOptions { WriteIndented = true }), ct);
        return ScrapeResult.Ok(metaPath, files);
    }

    internal static Dictionary<string, object?> BuildMetadata(ScrapedModel model, GumroadPurchase p, string token, List<Dictionary<string, object?>> files)
    {
        var variants = model.Extra?.TryGetValue("variants", out var v) == true ? v : null;
        return new()
        {
            ["metadataVersion"] = 1,
            ["source"] = "gumroad",
            ["externalId"] = model.ExternalId,
            ["externalUrl"] = p.ProductUrl,
            ["name"] = model.Name,
            ["type"] = model.Type,
            ["creator"] = new Dictionary<string, object?>
            {
                ["displayName"] = p.SellerName ?? model.CreatorName,
                ["username"] = model.CreatorUsername,
                ["profileUrl"] = model.Extra?.TryGetValue("creatorProfileUrl", out var cp) == true ? cp : null,
            },
            ["dates"] = new Dictionary<string, object?> { ["addedToLibrary"] = p.CreatedAt, ["downloaded"] = DateTime.UtcNow },
            ["acquisition"] = new Dictionary<string, object?> { ["method"] = "purchase", ["orderId"] = p.PurchaseId ?? model.ExternalId },
            ["files"] = files,
            ["extra"] = new Dictionary<string, object?>
            {
                ["productId"] = p.ProductId,
                ["permalink"] = p.Permalink,
                ["variantId"] = p.VariantId,
                ["variants"] = variants,
                ["productName"] = p.ProductName,
                ["downloadPage"] = $"{BaseUrl}/d/{token}",
            },
        };
    }

    /// <summary>Extract with zip-slip protection. Returns entry count.</summary>
    internal static int ExtractZip(string zipPath, string targetDir)
    {
        var root = Path.GetFullPath(targetDir) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(zipPath);
        int n = 0;
        foreach (var e in zip.Entries)
        {
            var full = Path.GetFullPath(Path.Combine(targetDir, e.FullName));
            if (!full.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException($"Unsafe zip entry path: {e.FullName}");
            if (string.IsNullOrEmpty(e.Name)) { Directory.CreateDirectory(full); continue; }
            if (e.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (File.Exists(full) && new FileInfo(full).Length == e.Length) { n++; continue; }
            e.ExtractToFile(full, overwrite: true);
            n++;
        }
        return n;
    }

    // ── http ────────────────────────────────────────────────────────────────

    private HttpClient Http => _http ??= new HttpClient(_handlerOverride ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }, disposeHandler: _handlerOverride is null) { Timeout = Timeout.InfiniteTimeSpan };

    private static bool IsGumroadHost(Uri u) =>
        u.Host.Equals("gumroad.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".gumroad.com", StringComparison.OrdinalIgnoreCase)
        && !u.Host.StartsWith("files.", StringComparison.OrdinalIgnoreCase);

    /// <summary>Send with manual redirects; the session cookie only goes to gumroad.com (never the file CDN).</summary>
    private async Task<HttpResponseMessage> SendAsync(PluginContext context, Uri url, CancellationToken ct, HttpCompletionOption opt)
    {
        var cookie = GumroadParser.BuildCookieHeader(Cfg(context, "GUMROAD_SESSION"));
        for (var hop = 0; hop < 6; hop++)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*;q=0.8");
            if (IsGumroadHost(url)) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            var resp = await Http.SendAsync(req, opt, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
            {
                var next = loc.IsAbsoluteUri ? loc : new Uri(url, loc);
                resp.Dispose();
                if (IsGumroadHost(next) && next.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                url = next;
                continue;
            }
            return resp;
        }
        throw new HttpRequestException("Too many redirects");
    }

    private async Task<(HttpStatusCode, string)> GetPageAsync(PluginContext context, string path, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        using var resp = await SendAsync(context, new Uri(BaseUrl + path), cts.Token, HttpCompletionOption.ResponseContentRead);
        var body = resp.Content is null ? "" : await resp.Content.ReadAsStringAsync(cts.Token);
        return (resp.StatusCode, body);
    }

    /// <summary>Downloads to dest via a .part file. Returns null on success or an error ("AUTH:" prefix = session problem).</summary>
    private async Task<string?> DownloadAsync(PluginContext context, GumroadFile f, string dest, CancellationToken ct)
    {
        var part = dest + ".part";
        try
        {
            using var resp = await SendAsync(context, new Uri(new Uri(BaseUrl), f.DownloadPath), ct, HttpCompletionOption.ResponseHeadersRead);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && resp.RequestMessage?.RequestUri is { } ru && IsGumroadHost(ru))
                return $"AUTH:download HTTP {(int)resp.StatusCode}";
            if (!resp.IsSuccessStatusCode) return $"HTTP {(int)resp.StatusCode}";
            var ctype = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (ctype.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                return "AUTH:got an HTML page instead of the file (session expired?)";
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                await src.CopyToAsync(dst, 1 << 20, ct);
            var len = new FileInfo(part).Length;
            if (f.Size is > 0 && Math.Abs(len - f.Size.Value) > Math.Max(1024, f.Size.Value / 100))
            {
                File.Delete(part);
                return $"size mismatch: got {len}, expected ~{f.Size}";
            }
            File.Move(part, dest, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { /* best effort */ }
            return ex.Message;
        }
    }

    private async Task TryDownloadThumbnailAsync(PluginContext context, ScrapedModel model, string dir, CancellationToken ct)
    {
        try
        {
            var url = model.Extra?.TryGetValue("thumbnailUrl", out var u) == true ? u?.ToString() : null;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
            var imgDir = Path.Combine(dir, "images");
            if (Directory.Exists(imgDir) && Directory.EnumerateFiles(imgDir).Any()) return;
            using var resp = await SendAsync(context, uri, ct, HttpCompletionOption.ResponseContentRead);
            if (!resp.IsSuccessStatusCode) return;
            var ext = resp.Content.Headers.ContentType?.MediaType switch
            {
                "image/png" => ".png", "image/webp" => ".webp", "image/gif" => ".gif", _ => ".jpg",
            };
            Directory.CreateDirectory(imgDir);
            await File.WriteAllBytesAsync(Path.Combine(imgDir, "thumbnail" + ext), await resp.Content.ReadAsByteArrayAsync(ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.LogDebug("[gumroad] thumbnail skipped: {Err}", ex.Message);
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private Task Pace(PluginContext context, CancellationToken ct)
    {
        var ms = int.TryParse(Cfg(context, "DELAY_MS", "2000"), out var d) ? Math.Clamp(d, 0, 60000) : 2000;
        return ms > 0 ? Delay(TimeSpan.FromMilliseconds(ms), ct) : Task.CompletedTask;
    }

    private static string Cfg(PluginContext c, string key, string def = "") =>
        c.Config.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : def;

    private static bool IsTrue(string v) => v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("yes", StringComparison.OrdinalIgnoreCase);

    internal static string? CreatorUsername(string? profileUrl)
    {
        if (string.IsNullOrEmpty(profileUrl) || !Uri.TryCreate(profileUrl, UriKind.Absolute, out var u)) return null;
        var host = u.Host.ToLowerInvariant();
        if (host.EndsWith(".gumroad.com") && host != "app.gumroad.com") return host[..^".gumroad.com".Length];
        var seg = u.AbsolutePath.Trim('/');
        return seg.Length > 0 ? seg.Split('/')[0] : null;
    }
}
