using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Core.Sql.Grammar;

public enum WindowFrameMode
{
    Rows,
    Range,
    Groups
}

public enum WindowFrameBoundKind
{
    UnboundedPreceding,
    Preceding,
    CurrentRow,
    Following,
    UnboundedFollowing
}

public enum WindowFrameExclusion
{
    None,
    CurrentRow,
    Group,
    Ties,
    NoOthers
}

public sealed record WindowFrameBound(WindowFrameBoundKind Kind, int? Offset)
{
    public string ToSql() => Kind switch
    {
        WindowFrameBoundKind.UnboundedPreceding => "UNBOUNDED PRECEDING",
        WindowFrameBoundKind.Preceding => $"{Offset!.Value.ToString(CultureInfo.InvariantCulture)} PRECEDING",
        WindowFrameBoundKind.CurrentRow => "CURRENT ROW",
        WindowFrameBoundKind.Following => $"{Offset!.Value.ToString(CultureInfo.InvariantCulture)} FOLLOWING",
        WindowFrameBoundKind.UnboundedFollowing => "UNBOUNDED FOLLOWING",
        _ => throw new InvalidOperationException($"Unsupported bound kind: {Kind}")
    };
}

public sealed record WindowFrameClause(
    WindowFrameMode Mode,
    WindowFrameBound Start,
    WindowFrameBound End,
    WindowFrameExclusion Exclusion)
{
    public string ToSql()
    {
        string modeText = Mode.ToString().ToUpperInvariant();
        var sb = new StringBuilder($"{modeText} BETWEEN {Start.ToSql()} AND {End.ToSql()}");
        string? excl = Exclusion switch
        {
            WindowFrameExclusion.CurrentRow => "EXCLUDE CURRENT ROW",
            WindowFrameExclusion.Group => "EXCLUDE GROUP",
            WindowFrameExclusion.Ties => "EXCLUDE TIES",
            WindowFrameExclusion.NoOthers => "EXCLUDE NO OTHERS",
            _ => null
        };

        if (excl is not null)
        {
            sb.Append(' ').Append(excl);
        }

        return sb.ToString();
    }
}

public sealed record WindowOrderItem(string Expression, bool Descending, bool? NullsFirst)
{
    public string ToSql()
    {
        var sb = new StringBuilder(Expression);
        sb.Append(Descending ? " DESC" : " ASC");
        if (NullsFirst.HasValue)
        {
            sb.Append(NullsFirst.Value ? " NULLS FIRST" : " NULLS LAST");
        }

        return sb.ToString();
    }
}

public sealed record WindowOverSpec(
    string? BaseWindowName,
    IReadOnlyList<string> PartitionBy,
    IReadOnlyList<WindowOrderItem> OrderBy,
    WindowFrameClause? Frame)
{
    public string ToSql()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(BaseWindowName))
        {
            parts.Add(BaseWindowName);
        }

        if (PartitionBy.Count > 0)
        {
            parts.Add("PARTITION BY " + string.Join(", ", PartitionBy));
        }

        if (OrderBy.Count > 0)
        {
            parts.Add("ORDER BY " + string.Join(", ", OrderBy.Select(o => o.ToSql())));
        }

        if (Frame is not null)
        {
            parts.Add(Frame.ToSql());
        }

        return $"OVER ({string.Join(" ", parts)})";
    }
}

public static class WindowOverSpecParser
{
    public static bool TryParseOver(string input, out WindowOverSpec? spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        try
        {
            spec = ParseOver(input);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static WindowOverSpec ParseOver(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new FormatException("OVER specification cannot be empty.");
        }

        string trimmed = input.Trim();
        if (!trimmed.StartsWith("OVER", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("Window specification must start with OVER.");
        }

        string afterOver = trimmed[4..].Trim();
        if (afterOver.Length < 2 || afterOver[0] != '(' || afterOver[^1] != ')')
        {
            throw new FormatException("OVER specification must be enclosed in parentheses.");
        }

        string body = afterOver[1..^1].Trim();
        if (body.Length == 0)
        {
            return new WindowOverSpec(null, Array.Empty<string>(), Array.Empty<WindowOrderItem>(), null);
        }

        int partitionIdx = FindTopLevelPhrase(body, "PARTITION BY");
        int orderIdx = FindTopLevelPhrase(body, "ORDER BY");
        int frameIdx = FindFirstFrameKeyword(body);

        int firstClause = new[] { partitionIdx, orderIdx, frameIdx }.Where(i => i >= 0).DefaultIfEmpty(body.Length).Min();
        string? baseName = firstClause > 0 ? body[..firstClause].Trim() : null;
        if (baseName is not null && baseName.Length == 0)
        {
            baseName = null;
        }

        IReadOnlyList<string> partitionBy = Array.Empty<string>();
        if (partitionIdx >= 0)
        {
            int end = new[] { orderIdx, frameIdx }.Where(i => i > partitionIdx).DefaultIfEmpty(body.Length).Min();
            string partText = body[(partitionIdx + "PARTITION BY".Length)..end].Trim();
            partitionBy = SplitTopLevelComma(partText);
        }

        IReadOnlyList<WindowOrderItem> orderBy = Array.Empty<WindowOrderItem>();
        if (orderIdx >= 0)
        {
            int end = frameIdx > orderIdx ? frameIdx : body.Length;
            string orderText = body[(orderIdx + "ORDER BY".Length)..end].Trim();
            orderBy = SplitTopLevelComma(orderText).Select(ParseOrderItem).ToList();
        }

        WindowFrameClause? frame = frameIdx >= 0 ? ParseFrame(body[frameIdx..].Trim()) : null;
        var spec = new WindowOverSpec(baseName, partitionBy, orderBy, frame);
        IReadOnlyList<string> errors = Validate(spec);
        if (errors.Count > 0)
        {
            throw new FormatException(errors[0]);
        }

        return spec;
    }

    public static WindowFrameClause ParseFrame(string frameText)
    {
        if (string.IsNullOrWhiteSpace(frameText))
        {
            throw new FormatException("Window frame clause cannot be empty.");
        }

        string trimmed = frameText.Trim();
        int spaceIdx = trimmed.IndexOf(' ');
        if (spaceIdx < 0)
        {
            throw new FormatException($"Incomplete frame clause '{trimmed}'.");
        }

        string modeToken = trimmed[..spaceIdx].ToUpperInvariant();
        WindowFrameMode mode = modeToken switch
        {
            "ROWS" => WindowFrameMode.Rows,
            "RANGE" => WindowFrameMode.Range,
            "GROUPS" => WindowFrameMode.Groups,
            _ => throw new FormatException($"Unknown window frame mode '{modeToken}'.")
        };

        string rest = trimmed[(spaceIdx + 1)..].Trim();
        WindowFrameExclusion exclusion = WindowFrameExclusion.None;
        int exclIdx = rest.IndexOf("EXCLUDE ", StringComparison.OrdinalIgnoreCase);
        if (exclIdx >= 0)
        {
            string exclText = rest[(exclIdx + "EXCLUDE ".Length)..].Trim().ToUpperInvariant();
            exclusion = exclText switch
            {
                "CURRENT ROW" => WindowFrameExclusion.CurrentRow,
                "GROUP" => WindowFrameExclusion.Group,
                "TIES" => WindowFrameExclusion.Ties,
                "NO OTHERS" => WindowFrameExclusion.NoOthers,
                _ => throw new FormatException($"Unknown frame exclusion '{exclText}'.")
            };

            rest = rest[..exclIdx].Trim();
        }

        if (rest.StartsWith("BETWEEN ", StringComparison.OrdinalIgnoreCase))
        {
            string boundsText = rest["BETWEEN ".Length..].Trim();
            int andIdx = boundsText.IndexOf(" AND ", StringComparison.OrdinalIgnoreCase);
            if (andIdx < 0)
            {
                throw new FormatException("Frame BETWEEN clause is missing AND.");
            }

            WindowFrameBound start = ParseBound(boundsText[..andIdx].Trim());
            WindowFrameBound end = ParseBound(boundsText[(andIdx + 5)..].Trim());
            return new WindowFrameClause(mode, start, end, exclusion);
        }

        WindowFrameBound singleStart = ParseBound(rest);
        return new WindowFrameClause(mode, singleStart, new WindowFrameBound(WindowFrameBoundKind.CurrentRow, null), exclusion);
    }

    public static IReadOnlyList<string> Validate(WindowOverSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var errors = new List<string>();
        if (spec.Frame is null)
        {
            return errors;
        }

        WindowFrameClause frame = spec.Frame;
        if (frame.Start.Kind == WindowFrameBoundKind.UnboundedFollowing)
        {
            errors.Add("Frame start cannot be UNBOUNDED FOLLOWING.");
        }

        if (frame.End.Kind == WindowFrameBoundKind.UnboundedPreceding)
        {
            errors.Add("Frame end cannot be UNBOUNDED PRECEDING.");
        }

        if (frame.Start.Kind == WindowFrameBoundKind.CurrentRow && frame.End.Kind == WindowFrameBoundKind.Preceding)
        {
            errors.Add("Frame start CURRENT ROW cannot precede a PRECEDING end bound.");
        }

        if (frame.Start.Kind == WindowFrameBoundKind.Following && frame.End.Kind == WindowFrameBoundKind.CurrentRow)
        {
            errors.Add("Frame start FOLLOWING cannot precede CURRENT ROW.");
        }

        if (frame.Start.Kind == WindowFrameBoundKind.Following && frame.End.Kind == WindowFrameBoundKind.Preceding)
        {
            errors.Add("Frame start FOLLOWING cannot precede a PRECEDING end bound.");
        }

        if (frame.Mode == WindowFrameMode.Range &&
            (frame.Start.Offset.HasValue || frame.End.Offset.HasValue) &&
            spec.OrderBy.Count != 1)
        {
            errors.Add("RANGE frame with numeric offset requires exactly one ORDER BY column.");
        }

        return errors;
    }

    private static WindowFrameBound ParseBound(string text)
    {
        string upper = text.ToUpperInvariant();
        if (upper == "UNBOUNDED PRECEDING")
        {
            return new WindowFrameBound(WindowFrameBoundKind.UnboundedPreceding, null);
        }

        if (upper == "UNBOUNDED FOLLOWING")
        {
            return new WindowFrameBound(WindowFrameBoundKind.UnboundedFollowing, null);
        }

        if (upper == "CURRENT ROW")
        {
            return new WindowFrameBound(WindowFrameBoundKind.CurrentRow, null);
        }

        string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int offset))
        {
            if (parts[1].Equals("PRECEDING", StringComparison.OrdinalIgnoreCase))
            {
                return new WindowFrameBound(WindowFrameBoundKind.Preceding, offset);
            }

            if (parts[1].Equals("FOLLOWING", StringComparison.OrdinalIgnoreCase))
            {
                return new WindowFrameBound(WindowFrameBoundKind.Following, offset);
            }
        }

        throw new FormatException($"Invalid window frame bound '{text}'.");
    }

    private static WindowOrderItem ParseOrderItem(string item)
    {
        string working = item.Trim();
        bool? nullsFirst = null;
        if (working.EndsWith(" NULLS FIRST", StringComparison.OrdinalIgnoreCase))
        {
            nullsFirst = true;
            working = working[..^" NULLS FIRST".Length].TrimEnd();
        }
        else if (working.EndsWith(" NULLS LAST", StringComparison.OrdinalIgnoreCase))
        {
            nullsFirst = false;
            working = working[..^" NULLS LAST".Length].TrimEnd();
        }

        bool desc = false;
        if (working.EndsWith(" DESC", StringComparison.OrdinalIgnoreCase))
        {
            desc = true;
            working = working[..^5].TrimEnd();
        }
        else if (working.EndsWith(" ASC", StringComparison.OrdinalIgnoreCase))
        {
            working = working[..^4].TrimEnd();
        }

        if (working.Length == 0)
        {
            throw new FormatException("ORDER BY expression cannot be empty.");
        }

        return new WindowOrderItem(working, desc, nullsFirst);
    }

    private static int FindFirstFrameKeyword(string text)
    {
        int rows = FindTopLevelPhrase(text, "ROWS");
        int range = FindTopLevelPhrase(text, "RANGE");
        int groups = FindTopLevelPhrase(text, "GROUPS");
        int min = new[] { rows, range, groups }.Where(i => i >= 0).DefaultIfEmpty(-1).Min();
        return min;
    }

    private static int FindTopLevelPhrase(string text, string phrase)
    {
        int depth = 0;
        for (int i = 0; i <= text.Length - phrase.Length; i++)
        {
            char c = text[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0 &&
                (i == 0 || !char.IsLetterOrDigit(text[i - 1])) &&
                (i + phrase.Length == text.Length || !char.IsLetterOrDigit(text[i + phrase.Length])) &&
                string.Compare(text, i, phrase, 0, phrase.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static IReadOnlyList<string> SplitTopLevelComma(string text)
    {
        var result = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == ',' && depth == 0)
            {
                string part = text[start..i].Trim();
                if (part.Length == 0)
                {
                    throw new FormatException("Window clause contains an empty item.");
                }

                result.Add(part);
                start = i + 1;
            }
        }

        string tail = text[start..].Trim();
        if (tail.Length == 0)
        {
            throw new FormatException("Window clause contains an empty item.");
        }

        result.Add(tail);
        return result;
    }
}
