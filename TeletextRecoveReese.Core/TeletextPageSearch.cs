using System.Globalization;
using System.Text;

namespace TeletextRecoveReese.Core;

public readonly record struct TeletextTextMatch(int Row, int Column, int Length);

/// <summary>Finds text as it is shown on a page, one row at a time.</summary>
public static class TeletextPageSearch
{
    private static readonly CompareInfo Compare = CultureInfo.InvariantCulture.CompareInfo;

    public static IReadOnlyList<TeletextTextMatch> Find(
        TeletextPage page, string query, bool matchCase = false, bool matchDiacritics = false)
    {
        var matches = new List<TeletextTextMatch>();
        if (string.IsNullOrEmpty(query)) return matches;
        CompareOptions options = (matchCase ? CompareOptions.None : CompareOptions.IgnoreCase)
            | (matchDiacritics ? CompareOptions.None : CompareOptions.IgnoreNonSpace);

        for (int row = 0; row < TeletextLayout.Rows; row++)
        {
            string text = RowText(page, row);
            int start = 0;
            while (start < text.Length)
            {
                int index = Compare.IndexOf(text.AsSpan(start), query, options, out int length);
                if (index < 0 || length == 0) break;
                matches.Add(new TeletextTextMatch(row, start + index, length));
                start += index + length;
            }
        }
        return matches;
    }

    /// <summary>One character per column: X/26 text, the G0 character, or a space for mosaics.</summary>
    public static string RowText(TeletextPage page, int row)
    {
        var text = new StringBuilder(TeletextLayout.Columns);
        for (int column = 0; column < TeletextLayout.Columns; column++)
        {
            Cell cell = page.Grid[column, row];
            char character = cell.EnhancementText is { Length: > 0 } enhancement
                ? enhancement.Normalize(NormalizationForm.FormC)[0]
                : cell.IsMosaic || char.IsControl(cell.Character) ? ' ' : cell.Character;
            text.Append(character);
        }
        return text.ToString();
    }
}
