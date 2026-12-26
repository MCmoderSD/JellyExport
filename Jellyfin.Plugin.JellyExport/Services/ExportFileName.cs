using System.Text;

namespace Jellyfin.Plugin.JellyExport.Services;

/// <summary>Turns a title into a download file name (without extension) that is valid on Windows and Linux.</summary>
public static class ExportFileName
{
    private const int MaxBytes = 200;

    public static string Sanitize(string? name)
    {
        var replaced = new StringBuilder();
        foreach (var c in name ?? string.Empty)
        {
            // Listed explicitly: Path.GetInvalidFileNameChars() only knows '/' on Linux.
            if (c is '/' or '\\' or '|' or ':')
            {
                replaced.Append('-');
            }
            else if (c is not ('<' or '>' or '"' or '?' or '*') && !char.IsControl(c))
            {
                replaced.Append(c);
            }
        }

        var result = new StringBuilder();
        var bytes = 0;
        foreach (var rune in replaced.ToString().Trim().TrimStart('.').EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > MaxBytes)
            {
                break;
            }

            result.Append(rune);
        }

        var trimmed = result.ToString().TrimEnd('.', ' ');
        if (trimmed.Length == 0)
        {
            return "export";
        }

        return IsReservedOnWindows(trimmed.Split('.')[0].TrimEnd()) ? "_" + trimmed : trimmed;
    }

    private static bool IsReservedOnWindows(string stem)
    {
        var upper = stem.ToUpperInvariant();
        return upper is "CON" or "PRN" or "AUX" or "NUL"
            || (upper.Length == 4 && upper[..3] is "COM" or "LPT" && char.IsAsciiDigit(upper[3]));
    }
}
