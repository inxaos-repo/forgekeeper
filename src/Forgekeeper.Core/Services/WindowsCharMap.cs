using System.Globalization;

namespace Forgekeeper.Core.Services;

/// <summary>
/// Character mapping between names on disk and the names a Windows client sees over Samba.
/// Uses the same format as Samba's <c>catia:mappings</c> (<c>0xDISK:0xWINDOWS,...</c>), so one value can be
/// copied to both sides. Example: <c>0x7c:0xa6</c> shows <c>|</c> as <c>¦</c>.
/// </summary>
/// <remarks>
/// Like Samba, this maps single characters inside a name, never the <c>/</c> separator. Names ending in a dot or a
/// space, and reserved names such as <c>CON</c>, can't be fixed by a character mapping; Samba still shortens those.
/// </remarks>
public sealed class WindowsCharMap
{
    public static readonly WindowsCharMap Empty = new([], null);

    private readonly Dictionary<char, char> _toWindows;
    private readonly Dictionary<char, char> _toDisk;

    private WindowsCharMap(Dictionary<char, char> toWindows, string? spec)
    {
        _toWindows = toWindows;
        _toDisk = toWindows.ToDictionary(kv => kv.Value, kv => kv.Key);
        Spec = spec;
    }

    /// <summary>The configured value, or null when no mapping is active.</summary>
    public string? Spec { get; }

    public bool IsEmpty => _toWindows.Count == 0;

    /// <summary>True when a backslash inside a Linux name has a Windows lookalike.</summary>
    public bool MapsBackslash => _toWindows.ContainsKey('\\');

    /// <summary>Name on disk to the name Windows sees.</summary>
    public string ToWindows(string name) => Translate(name, _toWindows);

    /// <summary>Name Windows sees to the name on disk.</summary>
    public string ToDisk(string name) => Translate(name, _toDisk);

    /// <summary>
    /// Parses a <c>catia:mappings</c> value. An empty value gives <see cref="Empty"/>. On a bad value, returns false,
    /// sets <paramref name="error"/> and gives <see cref="Empty"/>: a half-applied mapping would not match Samba.
    /// </summary>
    public static bool TryParse(string? spec, out WindowsCharMap map, out string? error)
    {
        map = Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(spec)) return true;

        var pairs = new Dictionary<char, char>();
        var targets = new HashSet<char>();
        foreach (var entry in spec.Split(',', StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split(':');
            if (parts.Length != 2 || !TryParseHex(parts[0], out var disk) || !TryParseHex(parts[1], out var windows))
            {
                error = $"'{entry}' is not 0xDISK:0xWINDOWS";
                return false;
            }
            if (disk == '/' || windows is '/' or '\\')
            {
                error = $"'{entry}' maps a path separator";
                return false;
            }
            if (!pairs.TryAdd(disk, windows) || !targets.Add(windows))
            {
                error = $"'{entry}' repeats a character, so the mapping can't be reversed";
                return false;
            }
        }
        if (targets.Any(pairs.ContainsKey))
        {
            error = "a character is on both sides, so the mapping can't be reversed";
            return false;
        }

        map = new WindowsCharMap(pairs, spec.Trim());
        return true;
    }

    private static bool TryParseHex(string s, out char c)
    {
        c = '\0';
        s = s.Trim();
        if (!s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return false;
        if (!ushort.TryParse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)) return false;
        if (v == 0 || char.IsSurrogate((char)v)) return false;
        c = (char)v;
        return true;
    }

    private static string Translate(string s, Dictionary<char, char> table)
    {
        if (table.Count == 0 || !s.Any(table.ContainsKey)) return s;
        return string.Create(s.Length, (s, table), static (span, state) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = state.table.TryGetValue(state.s[i], out var mapped) ? mapped : state.s[i];
        });
    }
}
