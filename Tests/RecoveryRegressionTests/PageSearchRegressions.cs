#nullable enable
using TeletextRecoveReese.Core;

internal static class PageSearchRegressions
{
    public static void Run()
    {
        var page = new TeletextPage();
        void Write(int row, int column, string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                Cell cell = page.Grid[column + i, row];
                cell.Character = text[i];
                page.Grid[column + i, row] = cell;
            }
        }
        Write(3, 2, "Vijesti iz Zagreba");
        Write(10, 0, "VIJESTI");
        Write(10, 20, "vijesti");
        // X/26 turns 'c' into 'č'.
        Write(12, 4, "Vrucina");
        Cell enhanced = page.Grid[7, 12];
        enhanced.EnhancementText = "č";
        page.Grid[7, 12] = enhanced;
        Cell mosaic = page.Grid[0, 20];
        mosaic.Character = 'V';
        mosaic.IsMosaic = true;
        page.Grid[0, 20] = mosaic;

        IReadOnlyList<TeletextTextMatch> matches = TeletextPageSearch.Find(page, "vijesti");
        if (matches.Count != 3 || matches[0] != new TeletextTextMatch(3, 2, 7)
            || matches[1] != new TeletextTextMatch(10, 0, 7) || matches[2] != new TeletextTextMatch(10, 20, 7))
            throw new Exception("Case-insensitive page search found the wrong matches.");
        if (TeletextPageSearch.Find(page, "VIJESTI", matchCase: true).Count != 1)
            throw new Exception("Match case was ignored.");
        if (TeletextPageSearch.Find(page, "vrucina").Count != 1
            || TeletextPageSearch.Find(page, "vručina").Count != 1
            || TeletextPageSearch.Find(page, "vrucina", matchDiacritics: true).Count != 0)
            throw new Exception("X/26 characters or diacritic matching are wrong.");
        if (TeletextPageSearch.Find(page, "V", matchCase: true).Any(match => match.Row == 20))
            throw new Exception("A mosaic cell was matched as text.");
        Console.WriteLine("PASS: find in page matches shown text, case and diacritics");
    }
}
