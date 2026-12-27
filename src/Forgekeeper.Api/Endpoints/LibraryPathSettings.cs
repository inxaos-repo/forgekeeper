using Forgekeeper.Core.Services;

namespace Forgekeeper.Api.Endpoints;

/// <summary>
/// Library path settings: <c>Library:LinuxRoot</c> (default: first <c>Storage:BasePaths</c>) and
/// <c>Library:WindowsPathPrefix</c> (env <c>Library__WindowsPathPrefix</c>).
/// <c>Library:EnableExplorerProtocol</c> (env <c>Library__EnableExplorerProtocol</c>, default <c>false</c>) gates the
/// unsupported <c>forgekeeper-open://</c> Explorer links and <c>file://</c> links. When off, the API leaves those URLs
/// null and the UI hides the Explorer / file:// buttons.
/// <c>Library:WindowsCharMap</c> (env <c>Library__WindowsCharMap</c>) must equal Samba's <c>catia:mappings</c>.
/// <c>Library:SambaShortNames</c> (env <c>Library__SambaShortNames</c>, default <c>false</c>) uses Samba's short name for
/// names Windows still can't open, such as one ending in a space.
/// </summary>
public sealed record LibraryPathSettings(string LinuxRoot, string? WindowsPathPrefix, IReadOnlyList<string> AllowedRoots, bool EnableExplorerProtocol = false,
    WindowsCharMap? CharMap = null, string? CharMapError = null, bool ShortNames = false)
{
    public static LibraryPathSettings From(IConfiguration config)
    {
        var basePaths = config.GetSection("Storage:BasePaths").Get<string[]>() ?? [];
        var root = config["Library:LinuxRoot"];
        if (string.IsNullOrWhiteSpace(root)) root = basePaths.FirstOrDefault() ?? "/library";
        var prefix = config["Library:WindowsPathPrefix"];
        var allowed = basePaths.Append(root).Distinct().ToList();
        var explorer = config.GetValue("Library:EnableExplorerProtocol", false);
        WindowsCharMap.TryParse(config["Library:WindowsCharMap"], out var charMap, out var charMapError);
        return new LibraryPathSettings(root, string.IsNullOrWhiteSpace(prefix) ? null : prefix, allowed, explorer, charMap, charMapError,
            config.GetValue("Library:SambaShortNames", false));
    }

    public string? ToWindows(string? linuxPath) => LibraryPathMapper.ToWindowsPath(linuxPath, LinuxRoot, WindowsPathPrefix, CharMap, ShortNames);

    /// <summary>Container path for a Windows path that came from this library, or null if it isn't one.</summary>
    public string? ToLinux(string? windowsPath)
    {
        var path = LibraryPathMapper.ToLinuxPath(windowsPath, LinuxRoot, WindowsPathPrefix, CharMap);
        return path is not null && ShortNames ? LibraryPathMapper.ResolveShortNames(path, LinuxRoot, CharMap) : path;
    }
}
