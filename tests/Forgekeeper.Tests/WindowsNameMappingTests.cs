using System.Net;
using System.Text.Json;
using Forgekeeper.Core.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Forgekeeper.Tests;

/// <summary>Names Windows can't use (#116): character mapping, Samba short names, and back.</summary>
public class WindowsNameMappingTests
{
    private const string Unc = @"\\samba.k8s.inxaos.com\warehousepool\3d printing";
    private const string Warlord = "/library/sources/mmf/Dungeon Classics/Vampire Warlord | PRESUPPORTED | Curse of the Vampire Lord";

    /// <summary>The value deployed in inxaos-flux, for Samba's catia:mappings and Library__WindowsCharMap.</summary>
    internal const string Spec = "0x22:0xff02,0x2a:0xff0a,0x3a:0x2236,0x3c:0xff1c,0x3e:0xff1e,0x3f:0xfe56,0x5c:0xff3c,0x7c:0xa6";

    internal static WindowsCharMap Map(string spec = Spec)
    {
        Assert.True(WindowsCharMap.TryParse(spec, out var map, out var error), error);
        return map;
    }

    [Fact]
    public void Pipe_becomes_the_lookalike_samba_shows()
        => Assert.Equal(Unc + "\\sources\\mmf\\Dungeon Classics\\Vampire Warlord \u00a6 PRESUPPORTED \u00a6 Curse of the Vampire Lord",
            LibraryPathMapper.ToWindowsPath(Warlord, "/library", Unc, Map()));

    [Theory]
    [InlineData("\u0022", "\uff02")]
    [InlineData("*", "\uff0a")]
    [InlineData(":", "\u2236")]
    [InlineData("<", "\uff1c")]
    [InlineData(">", "\uff1e")]
    [InlineData("?", "\ufe56")]
    [InlineData("\\", "\uff3c")]
    [InlineData("|", "\u00a6")]
    public void Each_illegal_character_maps_and_maps_back(string onDisk, string onWindows)
    {
        var linux = $"/library/x{onDisk}y/part{onDisk}1.stl";
        var windows = $"{Unc}\\x{onWindows}y\\part{onWindows}1.stl";
        Assert.Equal(windows, LibraryPathMapper.ToWindowsPath(linux, "/library", Unc, Map(), shortNames: true));
        Assert.Equal(linux, LibraryPathMapper.ToLinuxPath(windows, "/library", Unc, Map()));
    }

    [Theory]
    [InlineData("/library/Plain Folder (2024) - ok/plain file.stl", @"\Plain Folder (2024) - ok\plain file.stl")]
    [InlineData("/library/Ünïcode “quoted”/é.stl", @"\Ünïcode “quoted”\é.stl")]
    public void Names_without_illegal_characters_are_unchanged(string linux, string rest)
    {
        Assert.Equal(Unc + rest, LibraryPathMapper.ToWindowsPath(linux, "/library", Unc, Map(), shortNames: true));
        Assert.Equal(linux, LibraryPathMapper.ToLinuxPath(Unc + rest, "/library", Unc, Map()));
    }

    [Fact]
    public void Without_settings_paths_are_as_before()
        => Assert.Equal(Unc + @"\a | b", LibraryPathMapper.ToWindowsPath("/library/a | b", "/library", Unc));

    [Fact]
    public void Drive_prefix_keeps_its_colon()
        => Assert.StartsWith(@"W:\3d printing\", LibraryPathMapper.ToWindowsPath("/library/a:b", "/library", @"W:\3d printing", Map()));

    [Theory]
    [InlineData(@"\\other\share\x")]
    [InlineData(@"\\samba.k8s.inxaos.com\warehousepool\3d printing 2\x")]
    [InlineData(@"\\samba.k8s.inxaos.com\warehousepool\3d printing\..\x")]
    [InlineData("/library/x")]
    [InlineData("")]
    public void Reverse_refuses_paths_outside_the_prefix(string windows)
        => Assert.Null(LibraryPathMapper.ToLinuxPath(windows, "/library", Unc, Map()));

    [Fact]
    public void Reverse_accepts_explorer_quotes_and_other_case()
        => Assert.Equal("/library/a|b", LibraryPathMapper.ToLinuxPath("\"" + Unc.ToUpperInvariant() + "\\a\u00a6b\"", "/library", Unc, Map()));

    [Theory]
    [InlineData("7c:a6")]
    [InlineData("0x7c")]
    [InlineData("0x7c:0xa6,")]
    [InlineData("0x7c:0x1f4a9")]
    [InlineData("0x2f:0xa6")]
    [InlineData("0x7c:0x5c")]
    [InlineData("0x7c:0xa6,0x7c:0xa7")]
    [InlineData("0x7c:0xa6,0x3a:0xa6")]
    [InlineData("0x7c:0xa6,0xa6:0xa7")]
    public void Bad_mapping_is_rejected_as_a_whole(string spec)
    {
        Assert.False(WindowsCharMap.TryParse(spec, out var map, out var error));
        Assert.True(map.IsEmpty);
        Assert.NotNull(error);
    }

    // Expected values were listed by Samba 4.12.2 (dperson/samba:amd64) for folders with these names.
    [Theory]
    [InlineData("Vampire Warlord | PRESUPPORTED | Curse of the Vampire Lord", "V22JNZ~M")]
    [InlineData("Unsupported ", "UWJAGP~Y")]
    [InlineData("UNSUPPORTED2 ", "UL6A29~O")]
    [InlineData("Bat \u00a6 x ", "BP5J15~Y")]
    [InlineData("dot.", "DUZIB7~O")]
    [InlineData("file.stl ", "FVQT60~2")]
    [InlineData("name.tar ", "NFCYHX~H")]
    [InlineData("v1.stl.", "VAEH9V~3")]
    [InlineData(".hidden ", "_VFYOC~3")]
    [InlineData("aux.txt", "AHY9U3~9.TXT")]
    [InlineData("CON", "CSHOFG~F")]
    [InlineData("ctrl\u0001x", "CFHPW0~L")]
    [InlineData("éclair ", "_RJGEZ~O")]
    [InlineData("Ünï “q” ", "_SH5ZZ~Q")]
    [InlineData("日本 語 ", "_LTZ9X~V")]
    public void Short_names_match_samba(string name, string expected)
    {
        Assert.True(SambaShortName.IsNeeded(name));
        Assert.Equal(expected, SambaShortName.Create(name));
        Assert.True(SambaShortName.LooksLikeShortName(expected));
    }

    [Theory]
    [InlineData("Plain")]
    [InlineData(" lead")]
    [InlineData("a..b")]
    [InlineData("x. y")]
    [InlineData("CON x")]
    [InlineData("COM5")]
    [InlineData("LPT4")]
    [InlineData("NULL")]
    [InlineData("a \u00a6 b")]
    public void Samba_shows_these_names_in_full(string name) => Assert.False(SambaShortName.IsNeeded(name));

    [Fact]
    public void Trailing_space_folder_uses_the_short_name_only_when_enabled()
    {
        const string linux = "/library/Bat | P/Unsupported /a.stl";
        Assert.Equal(Unc + "\\Bat \u00a6 P\\UWJAGP~Y\\a.stl", LibraryPathMapper.ToWindowsPath(linux, "/library", Unc, Map(), shortNames: true));
        Assert.Equal(Unc + "\\Bat \u00a6 P\\Unsupported \\a.stl", LibraryPathMapper.ToWindowsPath(linux, "/library", Unc, Map()));
        Assert.EndsWith("\\UWJAGP~Y", LibraryPathMapper.ToWindowsPath("/library/M/Unsupported ", "/library", Unc, Map(), shortNames: true));
    }
}

public class WindowsNameTestFactory : OpenFileTestFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Library:WindowsCharMap"] = WindowsNameMappingTests.Spec,
            ["Library:SambaShortNames"] = "true",
        }));
    }
}

public class WindowsNameEndpointTests(WindowsNameTestFactory factory) : IClassFixture<WindowsNameTestFactory>
{
    private const string Unc = @"\\samba.k8s.inxaos.com\warehousepool\3d printing";
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Detail_maps_windows_paths_and_keeps_real_paths()
    {
        var dir = Path.Combine(factory.Root, "Warlord | PRE", "Unsupported ");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "a|b.stl"), "solid x");
        var (modelId, variantId) = await OpenFileEndpointTests.Seed(factory, dir, "a|b.stl", "a|b.stl");

        var json = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/models/{modelId}")).RootElement;
        Assert.Equal(dir, json.GetProperty("basePath").GetString());
        Assert.Equal(Unc + "\\Warlord \u00a6 PRE\\UWJAGP~Y", json.GetProperty("windowsBasePath").GetString());
        var v = json.GetProperty("variants")[0];
        Assert.Equal(Path.Combine(dir, "a|b.stl"), v.GetProperty("absolutePath").GetString());
        Assert.Equal(Unc + "\\Warlord \u00a6 PRE\\UWJAGP~Y\\a\u00a6b.stl", v.GetProperty("windowsPath").GetString());

        // Files are still served from the real path.
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/v1/variants/{variantId}/download")).StatusCode);
    }

    [Fact]
    public async Task Browse_accepts_a_copied_windows_path()
    {
        var dir = Path.Combine(factory.Root, "Browse | me", "Unsupported ");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "in.stl"), "x");

        var windows = Unc + "\\Browse \u00a6 me\\UWJAGP~Y";
        var json = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/files/browse?path={Uri.EscapeDataString(windows)}")).RootElement;
        Assert.Equal(dir, json.GetProperty("currentPath").GetString());
        Assert.Contains(json.GetProperty("entries").EnumerateArray(), e => e.GetProperty("name").GetString() == "in.stl");
    }

    [Fact]
    public async Task Browse_refuses_a_windows_path_that_climbs_out()
    {
        var res = await _client.GetAsync($"/api/v1/files/browse?path={Uri.EscapeDataString(Unc + @"\..\..\etc")}");
        Assert.NotEqual(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Path_mapping_reports_the_character_map()
    {
        var json = JsonDocument.Parse(await _client.GetStringAsync("/api/v1/files/path-mapping")).RootElement;
        Assert.Equal(WindowsNameMappingTests.Spec, json.GetProperty("windowsCharMap").GetString());
        Assert.True(json.GetProperty("sambaShortNames").GetBoolean());
    }
}
