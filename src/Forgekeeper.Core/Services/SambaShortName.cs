using System.Text;

namespace Forgekeeper.Core.Services;

/// <summary>
/// Samba's 8.3 short names (<c>mangling method = hash2</c>, <c>mangle prefix = 1</c>, both defaults). Samba shows a name
/// this way when Windows can't use it, e.g. a trailing space: <c>"Unsupported "</c> is <c>UWJAGP~Y</c>. The code is
/// calculated from the name alone, so it can be worked out here without asking Samba.
/// </summary>
/// <remarks>Port of source3/smbd/mangle_hash2.c. The expected values in the tests come from Samba 4.12.2.</remarks>
public static class SambaShortName
{
    private const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const int MaxHashedBytes = 255;

    // Samba's own list; it lets COM5+ and LPT4+ through.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "LPT1", "LPT2", "LPT3",
    };

    /// <summary>True when Samba shows a short name instead of <paramref name="name"/> (after any character mapping).</summary>
    public static bool IsNeeded(string name)
    {
        if (name.Length == 0) return false;
        if (name[^1] is ' ' or '.') return true;
        if (name.Any(c => c < 32 || "*\\/?<>|\":".Contains(c))) return true;
        var dot = name.IndexOf('.');
        return Reserved.Contains(dot < 0 ? name : name[..dot]);
    }

    /// <summary>The short name Samba gives to <paramref name="name"/> (after any character mapping).</summary>
    public static string Create(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        // A plain extension of 1 to 3 characters is kept and left out of the hash.
        var stem = name;
        var extension = "";
        var dot = name.LastIndexOf('.');
        if (dot >= 0 && name.Length - dot - 1 is >= 1 and <= 3 && name[(dot + 1)..].All(IsShortNameChar))
        {
            stem = name[..dot];
            extension = "." + name[(dot + 1)..].ToUpperInvariant();
        }

        var hash = Hash(stem);
        var code = new char[8];
        code[0] = IsShortNameChar(name[0]) ? char.ToUpperInvariant(name[0]) : '_';
        code[6] = '~';
        code[7] = Digits[(int)(hash % 36)];
        for (var i = 5; i >= 1; i--)
        {
            hash /= 36;
            code[i] = Digits[(int)(hash % 36)];
        }
        return new string(code) + extension;
    }

    /// <summary>True when <paramref name="name"/> has the form of a short name, e.g. <c>V22JNZ~M</c> or <c>AHY9U3~9.TXT</c>.</summary>
    public static bool LooksLikeShortName(string name)
        => name.Length is >= 8 and <= 12
           && name[6] == '~'
           && Digits.Contains(char.ToUpperInvariant(name[7]))
           && (name.Length == 8 || (name[8] == '.' && name.Length > 9));

    private static uint Hash(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s.ToUpperInvariant());
        var value = 0xa6b93095u;
        unchecked
        {
            foreach (var b in bytes.AsSpan(0, Math.Min(bytes.Length, MaxHashedBytes)))
            {
                value *= 0x01000193u;
                value ^= (uint)(sbyte)b; // Samba hashes signed chars
            }
        }
        return value & 0x7fffffffu;
    }

    private static bool IsShortNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '$' or '~';
}
