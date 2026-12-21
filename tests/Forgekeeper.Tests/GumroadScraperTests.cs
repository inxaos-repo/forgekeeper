using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Forgekeeper.PluginSdk;
using Forgekeeper.Scraper.Gumroad;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Forgekeeper.Tests;

/// <summary>Gumroad buyer-library plugin: parsing, auth detection, downloads, extraction, metadata.</summary>
public class GumroadScraperTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fk-gumroad-" + Guid.NewGuid().ToString("N"));
    public GumroadScraperTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class Route(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        { Requests.Add(r); var resp = f(r); resp.RequestMessage ??= r; return Task.FromResult(resp); }
    }

    private sealed class Tokens : ITokenStore
    {
        public Task<string?> GetTokenAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SaveTokenAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteTokenAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }

    private PluginContext Ctx(Dictionary<string, string>? cfg = null) => new()
    {
        SourceDirectory = _dir,
        ModelDirectory = Path.Combine(_dir, "Creator", "Product"),
        Config = cfg ?? new Dictionary<string, string> { ["GUMROAD_SESSION"] = "tok123", ["DELAY_MS"] = "0", ["MIN_FREE_GB"] = "0" },
        HttpClient = new HttpClient(),
        Logger = NullLogger.Instance,
        TokenStore = new Tokens(),
        Progress = new Progress<ScrapeProgress>(),
    };

    private static string Page(string component, object props) =>
        $"<html><body><div id=\"app\" data-page=\"{WebUtility.HtmlEncode(JsonSerializer.Serialize(new { component, props, url = "/x" }))}\"></div></body></html>";

    private static HttpResponseMessage Html(string html) =>
        new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static object LibraryProps(int page = 1, int pages = 1) => new
    {
        results = new object[]
        {
            new { product = new { name = "ARCS Towers", creator = new { name = "David Sheff Models", profile_url = "https://davidsheff.gumroad.com" }, thumbnail_url = "https://public-files.gumroad.com/t.png" },
                  purchase = new { id = "P1==", is_archived = false, download_url = "https://gumroad.com/d/aaa111", variants = "" } },
            new { product = new { name = "Supply Outpost", creator = new { name = "Oikos Dizajn", profile_url = "https://gumroad.com/oikos" } },
                  purchase = new { id = "P2==", is_archived = false, download_url = "https://gumroad.com/d/bbb222", variants = new[] { "STL + Supports" } } },
            new { product = new { name = "No files", creator = new { name = "X" } }, purchase = new { id = "P3", download_url = (string?)null } },
        },
        pagination = new { page, pages, count = 2 },
        archived_count = 0,
    };

    [Fact]
    public void ParseLibrary_ReadsPurchasesVariantsAndSkipsNonDownloadable()
    {
        var page = GumroadParser.ExtractPage(Page("Library/Index", LibraryProps()))!.Value;
        Assert.Equal("Library/Index", page.Component);
        var (entries, p, ps, _) = GumroadParser.ParseLibrary(page.Props);
        Assert.Equal(2, entries.Count);
        Assert.Equal("aaa111", entries[0].Token);
        Assert.Equal("ARCS Towers", entries[0].DisplayName);
        Assert.Equal("Supply Outpost (STL + Supports)", entries[1].DisplayName);
        Assert.Equal((1, 1), (p, ps));
    }

    [Theory]
    [InlineData("abc", "remember_user_token=abc")]
    [InlineData("remember_user_token=abc; _gumroad_guid=x", "remember_user_token=abc; _gumroad_guid=x")]
    [InlineData("Cookie: remember_user_token=abc", "remember_user_token=abc")]
    public void BuildCookieHeader_AcceptsBareTokenOrHeader(string input, string expected) =>
        Assert.Equal(expected, GumroadParser.BuildCookieHeader(input));

    [Theory]
    [InlineData("https://davidsheff.gumroad.com", "davidsheff")]
    [InlineData("https://gumroad.com/oikos", "oikos")]
    [InlineData(null, null)]
    public void CreatorUsername_FromProfileUrl(string? url, string? expected) =>
        Assert.Equal(expected, GumroadScraperPlugin.CreatorUsername(url));

    [Fact]
    public async Task FetchManifest_FollowsPaginationAndSendsCookieToGumroadOnly()
    {
        var handler = new Route(r => r.RequestUri!.Query.Contains("page=2")
            ? Html(Page("Library/Index", new { results = Array.Empty<object>(), pagination = new { page = 2, pages = 2 } }))
            : Html(Page("Library/Index", LibraryProps(1, 2))));
        var plugin = new GumroadScraperPlugin(handler);
        var models = await plugin.FetchManifestAsync(Ctx());
        Assert.Equal(2, models.Count);
        Assert.Equal("P1==", models[0].ExternalId);
        Assert.Equal("David Sheff Models", models[0].CreatorName);
        Assert.Equal("aaa111", models[0].Extra!["token"]);
        Assert.Contains(handler.Requests, r => r.RequestUri!.Query.Contains("page=2"));
        Assert.All(handler.Requests, r => Assert.Equal("remember_user_token=tok123", string.Join("", r.Headers.GetValues("Cookie"))));
    }

    [Fact]
    public async Task FetchManifest_LoginRedirectMeansAuthExpired()
    {
        var plugin = new GumroadScraperPlugin(new Route(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://gumroad.com/login?next=%2Flibrary");
            return r;
        }));
        await Assert.ThrowsAsync<PluginAuthExpiredException>(() => plugin.FetchManifestAsync(Ctx()));
        var auth = await plugin.AuthenticateAsync(Ctx());
        Assert.False(auth.Authenticated);
    }

    [Fact]
    public async Task Authenticate_FailsWithoutSession()
    {
        var plugin = new GumroadScraperPlugin(new Route(_ => Html("")));
        var auth = await plugin.AuthenticateAsync(Ctx(new Dictionary<string, string>()));
        Assert.False(auth.Authenticated);
        Assert.Contains("GUMROAD_SESSION", auth.Message);
    }

    private static byte[] MakeZip(params (string name, string body)[] entries)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (n, b) in entries) using (var w = new StreamWriter(z.CreateEntry(n).Open())) w.Write(b);
        return ms.ToArray();
    }

    private static object DownloadProps(long zipSize, long stlSize) => new
    {
        purchase = new { id = "P1==", product_id = "prod1", product_permalink = "arcs", variant_id = (string?)null, created_at = "2025-05-01T10:00:00Z",
                         product_long_url = "https://davidsheff.gumroad.com/l/arcs", seller_name = "David Sheff Models", product_name = "ARCS Towers" },
        content = new
        {
            content_items = new object[]
            {
                new { type = "file", id = "F1", file_name = "Towers", extension = "ZIP", file_size = zipSize, download_url = "/r/aaa111/product_files?product_file_ids%5B%5D=F1" },
                new { type = "file", id = "F2", file_name = "bonus.stl", extension = "STL", file_size = stlSize, download_url = "/r/aaa111/product_files?product_file_ids%5B%5D=F2" },
                new { type = "link", id = "L1", url = "https://example.com" },
            },
        },
    };

    [Fact]
    public async Task ScrapeModel_DownloadsViaCdnRedirect_ExtractsZip_WritesMetadata()
    {
        var zip = MakeZip(("Towers/tower.stl", "solid t"), ("__MACOSX/._x", "junk"));
        var stl = Encoding.ASCII.GetBytes("solid bonus");
        var handler = new Route(r =>
        {
            var u = r.RequestUri!;
            if (u.AbsolutePath == "/d/aaa111") return Html(Page("UrlRedirects/DownloadPage", DownloadProps(zip.Length, stl.Length)));
            if (u.AbsolutePath.StartsWith("/r/aaa111"))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://files.gumroad.com/signed/" + (u.Query.Contains("F1") ? "z" : "s"));
                return redirect;
            }
            if (u.Host == "files.gumroad.com")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(u.AbsolutePath.EndsWith("z") ? zip : stl) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var plugin = new GumroadScraperPlugin(handler);
        var ctx = Ctx();
        var model = new ScrapedModel { ExternalId = "P1==", Name = "ARCS Towers", CreatorName = "David Sheff Models",
            Extra = new() { ["token"] = "aaa111", ["variants"] = new List<string>() } };

        var res = await plugin.ScrapeModelAsync(ctx, model);

        Assert.True(res.Success, res.Error);
        Assert.Equal(2, res.Files.Count);
        Assert.True(File.Exists(Path.Combine(ctx.ModelDirectory!, "Towers.zip")));
        Assert.True(File.Exists(Path.Combine(ctx.ModelDirectory!, "Towers", "Towers", "tower.stl")));
        Assert.False(Directory.Exists(Path.Combine(ctx.ModelDirectory!, "Towers", "__MACOSX")));
        Assert.True(File.Exists(Path.Combine(ctx.ModelDirectory!, "bonus.stl")));
        // CDN never receives the session cookie
        Assert.All(handler.Requests.Where(r => r.RequestUri!.Host == "files.gumroad.com"), r => Assert.False(r.Headers.Contains("Cookie")));

        using var meta = JsonDocument.Parse(File.ReadAllText(res.MetadataFile!));
        Assert.Equal("gumroad", meta.RootElement.GetProperty("source").GetString());
        Assert.Equal("P1==", meta.RootElement.GetProperty("externalId").GetString());
        Assert.Equal("https://davidsheff.gumroad.com/l/arcs", meta.RootElement.GetProperty("externalUrl").GetString());
        Assert.Equal("prod1", meta.RootElement.GetProperty("extra").GetProperty("productId").GetString());

        // Re-run is idempotent: files already present with the right size are not re-downloaded.
        var before = handler.Requests.Count(r => r.RequestUri!.Host == "files.gumroad.com");
        var again = await plugin.ScrapeModelAsync(ctx, model);
        Assert.True(again.Success);
        Assert.Equal(before, handler.Requests.Count(r => r.RequestUri!.Host == "files.gumroad.com"));
    }

    [Fact]
    public async Task ScrapeModel_HtmlInsteadOfFile_IsAuthExpired()
    {
        var handler = new Route(r => r.RequestUri!.AbsolutePath == "/d/aaa111"
            ? Html(Page("UrlRedirects/DownloadPage", DownloadProps(10, 10)))
            : Html("<html>please log in</html>"));
        var res = await new GumroadScraperPlugin(handler).ScrapeModelAsync(Ctx(),
            new ScrapedModel { ExternalId = "P1==", Name = "x", Extra = new() { ["token"] = "aaa111" } });
        Assert.True(res.AuthExpired);
    }

    [Fact]
    public async Task ScrapeModel_RefusesWhenDiskTooFull()
    {
        var handler = new Route(_ => Html(Page("UrlRedirects/DownloadPage", DownloadProps(5_000_000_000, 10))));
        var plugin = new GumroadScraperPlugin(handler) { FreeSpace = _ => 1_000_000_000 };
        var res = await plugin.ScrapeModelAsync(Ctx(),
            new ScrapedModel { ExternalId = "P1==", Name = "x", Extra = new() { ["token"] = "aaa111" } });
        Assert.False(res.Success);
        Assert.Contains("free space", res.Error);
        Assert.Single(handler.Requests); // only the content page was fetched
    }

    [Fact]
    public void ExtractZip_RejectsZipSlip()
    {
        var zipPath = Path.Combine(_dir, "evil.zip");
        File.WriteAllBytes(zipPath, MakeZip(("../../escape.txt", "x")));
        Assert.Throws<InvalidDataException>(() => GumroadScraperPlugin.ExtractZip(zipPath, Path.Combine(_dir, "out")));
    }

    [Fact]
    public void ConfigSchema_DefaultsToDryRunAndMaxItems25()
    {
        var schema = new GumroadScraperPlugin().ConfigSchema.ToDictionary(f => f.Key);
        Assert.Equal("true", schema["DRY_RUN"].DefaultValue);
        Assert.Equal("25", schema["MAX_ITEMS"].DefaultValue);
        Assert.Equal("true", schema["NEW_ONLY"].DefaultValue);
        Assert.Equal(PluginConfigFieldType.Secret, schema["GUMROAD_SESSION"].Type);
    }
}
