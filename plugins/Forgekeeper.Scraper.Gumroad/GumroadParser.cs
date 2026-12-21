using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Forgekeeper.Scraper.Gumroad;

/// <summary>One purchase from the buyer library (gumroad.com/library).</summary>
internal sealed record GumroadLibraryEntry(
    string PurchaseId,
    string ProductName,
    string CreatorName,
    string? CreatorProfileUrl,
    string DownloadUrl,
    string? ThumbnailUrl,
    IReadOnlyList<string> Variants,
    bool Archived)
{
    /// <summary>The /d/&lt;token&gt; token (download page id).</summary>
    public string Token => GumroadParser.TokenFromDownloadUrl(DownloadUrl) ?? PurchaseId;

    /// <summary>Display name including variant (multi-version purchases get their own folder).</summary>
    public string DisplayName => Variants.Count == 0 ? ProductName : $"{ProductName} ({string.Join(", ", Variants)})";
}

/// <summary>One downloadable file on a purchase's content page.</summary>
internal sealed record GumroadFile(string Id, string FileName, string? Extension, long? Size, string DownloadPath)
{
    public string LocalName
    {
        get
        {
            var name = FileName;
            if (!string.IsNullOrWhiteSpace(Extension) &&
                !name.EndsWith("." + Extension, StringComparison.OrdinalIgnoreCase))
                name += "." + Extension.ToLowerInvariant();
            return GumroadParser.SafeFileName(name);
        }
    }

    public bool IsZip => LocalName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
}

internal sealed record GumroadPurchase(
    string? PurchaseId,
    string? ProductId,
    string? Permalink,
    string? VariantId,
    DateTime? CreatedAt,
    string? ProductUrl,
    string? SellerName,
    string? ProductName,
    IReadOnlyList<GumroadFile> Files);

/// <summary>
/// Pure parsing helpers for Gumroad's Inertia pages. Gumroad renders buyer pages as an
/// Inertia app: the full page props are an HTML-escaped JSON blob in
/// <c>&lt;div id="app" data-page="..."&gt;</c>.
/// </summary>
internal static class GumroadParser
{
    private static readonly Regex DataPageRx = new("data-page=\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex TokenRx = new(@"/d/([A-Za-z0-9_-]+)", RegexOptions.Compiled);

    /// <summary>Returns (component, props) or null when the HTML is not an Inertia page (e.g. login).</summary>
    public static (string Component, JsonElement Props)? ExtractPage(string html)
    {
        var m = DataPageRx.Match(html);
        if (!m.Success) return null;
        var json = WebUtility.HtmlDecode(m.Groups[1].Value);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var component = root.TryGetProperty("component", out var c) ? c.GetString() ?? "" : "";
        if (!root.TryGetProperty("props", out var props)) return null;
        return (component, props.Clone());
    }

    public static bool IsLibraryPage(string component) =>
        component.Contains("Library", StringComparison.OrdinalIgnoreCase);

    public static (List<GumroadLibraryEntry> Entries, int Page, int Pages, int ArchivedCount) ParseLibrary(JsonElement props, bool archived = false)
    {
        var list = new List<GumroadLibraryEntry>();
        if (props.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in results.EnumerateArray())
            {
                if (!r.TryGetProperty("purchase", out var pu) || pu.ValueKind != JsonValueKind.Object) continue;
                if (!r.TryGetProperty("product", out var pr) || pr.ValueKind != JsonValueKind.Object) continue;
                var id = Str(pu, "id");
                var dl = Str(pu, "download_url");
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(dl)) continue; // not downloadable (e.g. membership w/o files)
                string creator = "Unknown Creator";
                string? profile = null;
                if (pr.TryGetProperty("creator", out var cr) && cr.ValueKind == JsonValueKind.Object)
                {
                    creator = Str(cr, "name") ?? creator;
                    profile = Str(cr, "profile_url");
                }
                var variants = new List<string>();
                if (pu.TryGetProperty("variants", out var v))
                {
                    if (v.ValueKind == JsonValueKind.Array)
                        variants.AddRange(v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.ToString()).Where(s => !string.IsNullOrWhiteSpace(s))!);
                    else if (v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                        variants.Add(v.GetString()!);
                }
                var isArch = archived || (pu.TryGetProperty("is_archived", out var a) && a.ValueKind == JsonValueKind.True);
                list.Add(new GumroadLibraryEntry(id!, Str(pr, "name") ?? id!, creator.Trim(), profile, dl!,
                    Str(pr, "thumbnail_url"), variants, isArch));
            }
        }
        int page = 1, pages = 1, archivedCount = 0;
        if (props.TryGetProperty("pagination", out var pg) && pg.ValueKind == JsonValueKind.Object)
        {
            page = Int(pg, "page") ?? 1;
            pages = Int(pg, "pages") ?? 1;
        }
        archivedCount = Int(props, "archived_count") ?? 0;
        return (list, page, pages, archivedCount);
    }

    public static GumroadPurchase ParseDownloadPage(JsonElement props)
    {
        string? pid = null, prodId = null, permalink = null, variant = null, url = null, seller = null, pname = null;
        DateTime? created = null;
        if (props.TryGetProperty("purchase", out var pu) && pu.ValueKind == JsonValueKind.Object)
        {
            pid = Str(pu, "id");
            prodId = Str(pu, "product_id");
            permalink = Str(pu, "product_permalink");
            variant = Str(pu, "variant_id");
            url = Str(pu, "product_long_url");
            seller = Str(pu, "seller_name");
            pname = Str(pu, "product_name");
            if (DateTime.TryParse(Str(pu, "created_at"), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var dt))
                created = dt;
        }
        var files = new List<GumroadFile>();
        if (props.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
            content.TryGetProperty("content_items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var i in items.EnumerateArray())
            {
                if (Str(i, "type") != "file") continue;
                var id = Str(i, "id");
                var path = Str(i, "download_url");
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(path)) continue;
                long? size = i.TryGetProperty("file_size", out var fs) && fs.ValueKind == JsonValueKind.Number ? fs.GetInt64() : null;
                files.Add(new GumroadFile(id!, Str(i, "file_name") ?? id!, Str(i, "extension"), size, path!));
            }
        }
        return new GumroadPurchase(pid, prodId, permalink, variant, created, url, seller, pname, files);
    }

    public static string? TokenFromDownloadUrl(string url)
    {
        var m = TokenRx.Match(url);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// GUMROAD_SESSION may be a full Cookie header ("a=b; c=d") or the bare value of
    /// <c>remember_user_token</c> (or <c>_gumroad_app_session</c>, if it contains "--").
    /// </summary>
    public static string BuildCookieHeader(string session)
    {
        var s = session.Trim();
        if (s.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) s = s[7..].Trim();
        if (s.Contains('=') && (s.Contains(';') || Regex.IsMatch(s, @"^[A-Za-z_][A-Za-z0-9_]*=")))
            return s;
        return "remember_user_token=" + s;
    }

    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) || char.IsControl(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
        if (cleaned is "" or "." or "..") cleaned = "file";
        return cleaned.Length > 180 ? cleaned[..180] : cleaned;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.ToString(),
            _ => null,
        } : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
