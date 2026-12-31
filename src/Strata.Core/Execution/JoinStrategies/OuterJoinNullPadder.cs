using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.JoinStrategies;

public enum OuterJoinKind
{
    Inner,
    LeftOuter,
    RightOuter,
    FullOuter
}

public sealed record OuterJoinPaddingStats(
    int InnerMatches,
    int LeftNullPadded,
    int RightNullPadded,
    int TotalOutputRows);

public sealed class OuterJoinNullPadder
{
    private readonly int _leftWidth;
    private readonly int _rightWidth;
    private readonly OuterJoinKind _joinKind;
    private readonly bool _includeMatchIndicator;
    private readonly object?[] _leftNullTemplate;
    private readonly object?[] _rightNullTemplate;

    private int _innerMatches;
    private int _leftNullPadded;
    private int _rightNullPadded;

    public OuterJoinNullPadder(
        int leftWidth,
        int rightWidth,
        OuterJoinKind joinKind,
        bool includeMatchIndicator = false,
        object?[]? leftDefaults = null,
        object?[]? rightDefaults = null)
    {
        if (leftWidth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(leftWidth), "Left width cannot be negative.");
        }

        if (rightWidth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rightWidth), "Right width cannot be negative.");
        }

        if (joinKind is not (OuterJoinKind.Inner or OuterJoinKind.LeftOuter or OuterJoinKind.RightOuter or OuterJoinKind.FullOuter))
        {
            throw new ArgumentOutOfRangeException(nameof(joinKind), joinKind, "Unsupported outer join kind.");
        }

        _leftWidth = leftWidth;
        _rightWidth = rightWidth;
        _joinKind = joinKind;
        _includeMatchIndicator = includeMatchIndicator;
        _leftNullTemplate = BuildTemplate(leftWidth, leftDefaults, nameof(leftDefaults));
        _rightNullTemplate = BuildTemplate(rightWidth, rightDefaults, nameof(rightDefaults));
    }

    public int OutputWidth => _leftWidth + _rightWidth + (_includeMatchIndicator ? 1 : 0);

    public OuterJoinKind JoinKind => _joinKind;

    public bool IncludeMatchIndicator => _includeMatchIndicator;

    public object?[] CombineMatch(object?[] leftRow, object?[] rightRow)
    {
        ArgumentNullException.ThrowIfNull(leftRow);
        ArgumentNullException.ThrowIfNull(rightRow);
        ValidateRowWidth(leftRow, _leftWidth, nameof(leftRow));
        ValidateRowWidth(rightRow, _rightWidth, nameof(rightRow));

        var output = new object?[OutputWidth];
        Array.Copy(leftRow, 0, output, 0, _leftWidth);
        Array.Copy(rightRow, 0, output, _leftWidth, _rightWidth);
        if (_includeMatchIndicator)
        {
            output[^1] = true;
        }

        _innerMatches++;
        return output;
    }

    public object?[]? TryPadUnmatchedLeft(object?[] leftRow)
    {
        ArgumentNullException.ThrowIfNull(leftRow);
        ValidateRowWidth(leftRow, _leftWidth, nameof(leftRow));

        if (_joinKind is not (OuterJoinKind.LeftOuter or OuterJoinKind.FullOuter))
        {
            return null;
        }

        var output = new object?[OutputWidth];
        Array.Copy(leftRow, 0, output, 0, _leftWidth);
        Array.Copy(_rightNullTemplate, 0, output, _leftWidth, _rightWidth);
        if (_includeMatchIndicator)
        {
            output[^1] = false;
        }

        _rightNullPadded++;
        return output;
    }

    public object?[]? TryPadUnmatchedRight(object?[] rightRow)
    {
        ArgumentNullException.ThrowIfNull(rightRow);
        ValidateRowWidth(rightRow, _rightWidth, nameof(rightRow));

        if (_joinKind is not (OuterJoinKind.RightOuter or OuterJoinKind.FullOuter))
        {
            return null;
        }

        var output = new object?[OutputWidth];
        Array.Copy(_leftNullTemplate, 0, output, 0, _leftWidth);
        Array.Copy(rightRow, 0, output, _leftWidth, _rightWidth);
        if (_includeMatchIndicator)
        {
            output[^1] = false;
        }

        _leftNullPadded++;
        return output;
    }

    public List<object?[]> PadAllUnmatchedRight(
        IReadOnlyList<object?[]> rightRows,
        IReadOnlySet<int> matchedRightIndices)
    {
        ArgumentNullException.ThrowIfNull(rightRows);
        ArgumentNullException.ThrowIfNull(matchedRightIndices);

        var results = new List<object?[]>();
        if (_joinKind is not (OuterJoinKind.RightOuter or OuterJoinKind.FullOuter))
        {
            return results;
        }

        for (int i = 0; i < rightRows.Count; i++)
        {
            if (matchedRightIndices.Contains(i))
            {
                continue;
            }

            object?[]? padded = TryPadUnmatchedRight(rightRows[i]);
            if (padded is not null)
            {
                results.Add(padded);
            }
        }

        return results;
    }

    public object?[] BuildNullTemplate(bool forRightSide)
    {
        object?[] source = forRightSide ? _rightNullTemplate : _leftNullTemplate;
        var copy = new object?[source.Length];
        Array.Copy(source, copy, source.Length);
        return copy;
    }

    public List<object?[]> ProjectWithPadding(
        IReadOnlyList<object?[]> leftRows,
        IReadOnlyList<object?[]> rightRows,
        IReadOnlyList<(int LeftIndex, int RightIndex)> matchedPairs)
    {
        ArgumentNullException.ThrowIfNull(leftRows);
        ArgumentNullException.ThrowIfNull(rightRows);
        ArgumentNullException.ThrowIfNull(matchedPairs);

        var matchedLeft = new HashSet<int>();
        var matchedRight = new HashSet<int>();
        var output = new List<object?[]>(matchedPairs.Count);

        for (int i = 0; i < matchedPairs.Count; i++)
        {
            (int li, int ri) = matchedPairs[i];
            if (li < 0 || li >= leftRows.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(matchedPairs), $"Left index {li} is out of range.");
            }

            if (ri < 0 || ri >= rightRows.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(matchedPairs), $"Right index {ri} is out of range.");
            }

            matchedLeft.Add(li);
            matchedRight.Add(ri);
            output.Add(CombineMatch(leftRows[li], rightRows[ri]));
        }

        if (_joinKind is OuterJoinKind.LeftOuter or OuterJoinKind.FullOuter)
        {
            for (int i = 0; i < leftRows.Count; i++)
            {
                if (!matchedLeft.Contains(i))
                {
                    object?[]? padded = TryPadUnmatchedLeft(leftRows[i]);
                    if (padded is not null)
                    {
                        output.Add(padded);
                    }
                }
            }
        }

        if (_joinKind is OuterJoinKind.RightOuter or OuterJoinKind.FullOuter)
        {
            output.AddRange(PadAllUnmatchedRight(rightRows, matchedRight));
        }

        return output;
    }

    public OuterJoinPaddingStats GetStats()
    {
        return new OuterJoinPaddingStats(
            _innerMatches,
            _leftNullPadded,
            _rightNullPadded,
            _innerMatches + _leftNullPadded + _rightNullPadded);
    }

    public void ResetStats()
    {
        _innerMatches = 0;
        _leftNullPadded = 0;
        _rightNullPadded = 0;
    }

    private static object?[] BuildTemplate(int width, object?[]? defaults, string paramName)
    {
        if (defaults is null)
        {
            return new object?[width];
        }

        if (defaults.Length != width)
        {
            throw new ArgumentException($"Defaults length ({defaults.Length}) must match side width ({width}).", paramName);
        }

        var copy = new object?[width];
        Array.Copy(defaults, copy, width);
        return copy;
    }

    private static void ValidateRowWidth(object?[] row, int expectedWidth, string paramName)
    {
        if (row.Length != expectedWidth)
        {
            throw new ArgumentException($"Row length ({row.Length}) does not match expected width ({expectedWidth}).", paramName);
        }
    }
}
