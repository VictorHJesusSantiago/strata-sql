using System;
using System.Globalization;
using System.Text;

namespace Strata.Cli.Formatting;

public enum AnsiColorMode
{
    None,
    Standard16,
    Extended256,
    TrueColor
}

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static RgbColor FromHex(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        string cleaned = hex.Trim();
        if (cleaned.StartsWith('#'))
        {
            cleaned = cleaned[1..];
        }

        if (cleaned.Length == 3)
        {
            cleaned = string.Concat(cleaned[0], cleaned[0], cleaned[1], cleaned[1], cleaned[2], cleaned[2]);
        }

        if (cleaned.Length != 6 ||
            !byte.TryParse(cleaned.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(cleaned.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(cleaned.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            throw new FormatException($"Invalid hex color '{hex}'. Expected #RGB or #RRGGBB.");
        }

        return new RgbColor(r, g, b);
    }
}

public enum SemanticTokenStyle
{
    Keyword,
    Identifier,
    StringLiteral,
    NumericLiteral,
    Comment,
    NullValue,
    Error,
    Warning,
    Success,
    Info,
    Muted
}

public sealed class ColorAnsiPaletteHelper
{
    private const string ResetCode = "\x1b[0m";

    private static readonly (RgbColor Color, int SgrFg)[] StandardPalette =
    [
        (new(0, 0, 0), 30),
        (new(128, 0, 0), 31),
        (new(0, 128, 0), 32),
        (new(128, 128, 0), 33),
        (new(0, 0, 128), 34),
        (new(128, 0, 128), 35),
        (new(0, 128, 128), 36),
        (new(192, 192, 192), 37),
        (new(128, 128, 128), 90),
        (new(255, 0, 0), 91),
        (new(0, 255, 0), 92),
        (new(255, 255, 0), 93),
        (new(0, 0, 255), 94),
        (new(255, 0, 255), 95),
        (new(0, 255, 255), 96),
        (new(255, 255, 255), 97)
    ];

    public AnsiColorMode Mode { get; }

    public ColorAnsiPaletteHelper(AnsiColorMode mode = AnsiColorMode.TrueColor)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported ANSI color mode.");
        }

        Mode = mode;
    }

    public static AnsiColorMode DetectColorMode(
        bool isOutputRedirected,
        string? noColorEnv,
        string? termEnv,
        string? colorTermEnv)
    {
        if (isOutputRedirected || !string.IsNullOrEmpty(noColorEnv))
        {
            return AnsiColorMode.None;
        }

        if (string.Equals(termEnv, "dumb", StringComparison.OrdinalIgnoreCase))
        {
            return AnsiColorMode.None;
        }

        if (!string.IsNullOrEmpty(colorTermEnv) &&
            (colorTermEnv.Contains("truecolor", StringComparison.OrdinalIgnoreCase) ||
             colorTermEnv.Contains("24bit", StringComparison.OrdinalIgnoreCase)))
        {
            return AnsiColorMode.TrueColor;
        }

        if (!string.IsNullOrEmpty(termEnv) && termEnv.Contains("256color", StringComparison.OrdinalIgnoreCase))
        {
            return AnsiColorMode.Extended256;
        }

        return AnsiColorMode.Standard16;
    }

    public string Foreground(string text, RgbColor color, bool bold = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Mode == AnsiColorMode.None || text.Length == 0)
        {
            return text;
        }

        string boldPrefix = bold ? "1;" : string.Empty;
        string code = Mode switch
        {
            AnsiColorMode.TrueColor => $"\x1b[{boldPrefix}38;2;{color.R};{color.G};{color.B}m",
            AnsiColorMode.Extended256 => $"\x1b[{boldPrefix}38;5;{RgbToAnsi256(color)}m",
            AnsiColorMode.Standard16 => $"\x1b[{boldPrefix}{RgbToAnsi16(color)}m",
            _ => string.Empty
        };

        return $"{code}{text}{ResetCode}";
    }

    public string Background(string text, RgbColor color)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Mode == AnsiColorMode.None || text.Length == 0)
        {
            return text;
        }

        string code = Mode switch
        {
            AnsiColorMode.TrueColor => $"\x1b[48;2;{color.R};{color.G};{color.B}m",
            AnsiColorMode.Extended256 => $"\x1b[48;5;{RgbToAnsi256(color)}m",
            AnsiColorMode.Standard16 => $"\x1b[{RgbToAnsi16(color) + 10}m",
            _ => string.Empty
        };

        return $"{code}{text}{ResetCode}";
    }

    public string Style(string text, SemanticTokenStyle tokenStyle)
    {
        ArgumentNullException.ThrowIfNull(text);
        return tokenStyle switch
        {
            SemanticTokenStyle.Keyword => Foreground(text, new(86, 156, 214), bold: true),
            SemanticTokenStyle.Identifier => Foreground(text, new(220, 220, 220)),
            SemanticTokenStyle.StringLiteral => Foreground(text, new(206, 145, 120)),
            SemanticTokenStyle.NumericLiteral => Foreground(text, new(181, 206, 168)),
            SemanticTokenStyle.Comment => Italic(Foreground(text, new(106, 153, 85))),
            SemanticTokenStyle.NullValue => Dim(Foreground(text, new(140, 140, 140))),
            SemanticTokenStyle.Error => Foreground(text, new(244, 71, 71), bold: true),
            SemanticTokenStyle.Warning => Foreground(text, new(255, 198, 109), bold: true),
            SemanticTokenStyle.Success => Foreground(text, new(78, 201, 176), bold: true),
            SemanticTokenStyle.Info => Foreground(text, new(100, 181, 246)),
            SemanticTokenStyle.Muted => Dim(Foreground(text, new(128, 128, 128))),
            _ => throw new ArgumentOutOfRangeException(nameof(tokenStyle), tokenStyle, "Unsupported semantic token style.")
        };
    }

    public string Bold(string text) => WrapSgr(text, 1);
    public string Dim(string text) => WrapSgr(text, 2);
    public string Italic(string text) => WrapSgr(text, 3);
    public string Underline(string text) => WrapSgr(text, 4);

    private string WrapSgr(string text, int code)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Mode == AnsiColorMode.None || text.Length == 0)
        {
            return text;
        }

        return $"\x1b[{code}m{text}{ResetCode}";
    }

    public static int RgbToAnsi256(RgbColor color)
    {
        if (color.R == color.G && color.G == color.B)
        {
            if (color.R < 8)
            {
                return 16;
            }

            if (color.R > 248)
            {
                return 231;
            }

            return 232 + (int)Math.Round(((color.R - 8) / 247.0) * 24.0);
        }

        int r = (int)Math.Round((color.R / 255.0) * 5.0);
        int g = (int)Math.Round((color.G / 255.0) * 5.0);
        int b = (int)Math.Round((color.B / 255.0) * 5.0);
        return 16 + (36 * r) + (6 * g) + b;
    }

    public static int RgbToAnsi16(RgbColor color)
    {
        int bestCode = 37;
        int bestDist = int.MaxValue;

        for (int i = 0; i < StandardPalette.Length; i++)
        {
            RgbColor candidate = StandardPalette[i].Color;
            int dr = color.R - candidate.R;
            int dg = color.G - candidate.G;
            int db = color.B - candidate.B;
            int dist = (dr * dr) + (dg * dg) + (db * db);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestCode = StandardPalette[i].SgrFg;
            }
        }

        return bestCode;
    }

    public static string StripAnsi(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        StringBuilder sb = new(input.Length);
        int i = 0;
        while (i < input.Length)
        {
            int escapeLen = MatchAnsiEscapeLength(input, i);
            if (escapeLen > 0)
            {
                i += escapeLen;
                continue;
            }

            sb.Append(input[i]);
            i++;
        }

        return sb.ToString();
    }

    public static int VisibleLength(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        int length = 0;
        int i = 0;
        while (i < input.Length)
        {
            int escapeLen = MatchAnsiEscapeLength(input, i);
            if (escapeLen > 0)
            {
                i += escapeLen;
                continue;
            }

            length++;
            i++;
        }

        return length;
    }

    public static string TruncateVisible(string input, int maxWidth, string ellipsis = "…")
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(ellipsis);

        if (maxWidth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWidth), maxWidth, "Max width cannot be negative.");
        }

        if (maxWidth == 0)
        {
            return string.Empty;
        }

        int totalVisible = VisibleLength(input);
        if (totalVisible <= maxWidth)
        {
            return input;
        }

        int ellipsisWidth = VisibleLength(ellipsis);
        int contentBudget = maxWidth > ellipsisWidth ? maxWidth - ellipsisWidth : 0;
        StringBuilder sb = new(input.Length);
        int visibleCount = 0;
        bool sawEscape = false;
        int i = 0;

        while (i < input.Length)
        {
            int escapeLen = MatchAnsiEscapeLength(input, i);
            if (escapeLen > 0)
            {
                sb.Append(input, i, escapeLen);
                sawEscape = true;
                i += escapeLen;
                continue;
            }

            if (visibleCount >= contentBudget)
            {
                break;
            }

            sb.Append(input[i]);
            visibleCount++;
            i++;
        }

        if (maxWidth <= ellipsisWidth)
        {
            sb.Append(ellipsis.AsSpan(0, Math.Min(maxWidth, ellipsis.Length)));
        }
        else
        {
            sb.Append(ellipsis);
        }

        if (sawEscape)
        {
            sb.Append(ResetCode);
        }

        return sb.ToString();
    }

    internal static int MatchAnsiEscapeLength(string text, int startIndex)
    {
        if (startIndex >= text.Length || text[startIndex] != '\x1b')
        {
            return 0;
        }

        if (startIndex + 1 >= text.Length || text[startIndex + 1] != '[')
        {
            return 0;
        }

        int idx = startIndex + 2;
        while (idx < text.Length)
        {
            char c = text[idx];
            if (c >= 0x40 && c <= 0x7E)
            {
                return (idx - startIndex) + 1;
            }

            idx++;
        }

        return 0;
    }
}
