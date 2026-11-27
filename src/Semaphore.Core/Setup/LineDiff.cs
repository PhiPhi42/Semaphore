
namespace Semaphore.Core.Setup;

/// <summary>Différence ligne à ligne (plus longue sous-suite commune) avec quelques lignes de contexte, pour <c>sem setup --dry-run</c>.</summary>
public static class LineDiff
{
    private const int Context = 2;
    private const long MaxCells = 4_000_000;

    /// <summary>Lignes préfixées « + » (ajoutée), « - » (supprimée) ou « ␠␠ » (contexte), « … » entre deux blocs ; vide si les textes sont identiques.</summary>
    public static IReadOnlyList<string> Compute(string before, string after)
    {
        var a = Split(before);
        var b = Split(after);
        if (a.SequenceEqual(b)) return [];

        var ops = (long)a.Length * b.Length > MaxCells ? Naive(a, b) : Lcs(a, b);

        var keep = new bool[ops.Count];
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind == ' ') continue;
            for (var j = Math.Max(0, i - Context); j <= Math.Min(ops.Count - 1, i + Context); j++) keep[j] = true;
        }

        var lines = new List<string>();
        var skipped = false;
        for (var i = 0; i < ops.Count; i++)
        {
            if (!keep[i])
            {
                skipped = true;
                continue;
            }
            if (skipped && lines.Count > 0) lines.Add("…");
            skipped = false;
            lines.Add($"{ops[i].Kind} {ops[i].Text}".TrimEnd());
        }
        return lines;
    }

    private static string[] Split(string text) => text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

    private static List<(char Kind, string Text)> Lcs(string[] a, string[] b)
    {
        var table = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                table[i, j] = a[i] == b[j] ? table[i + 1, j + 1] + 1 : Math.Max(table[i + 1, j], table[i, j + 1]);

        var ops = new List<(char, string)>();
        int x = 0, y = 0;
        while (x < a.Length && y < b.Length)
        {
            if (a[x] == b[y]) { ops.Add((' ', a[x])); x++; y++; }
            else if (table[x + 1, y] >= table[x, y + 1]) ops.Add(('-', a[x++]));
            else ops.Add(('+', b[y++]));
        }
        while (x < a.Length) ops.Add(('-', a[x++]));
        while (y < b.Length) ops.Add(('+', b[y++]));
        return ops;
    }

    // Très gros fichiers : préfixe et suffixe communs, tout le reste remplacé.
    private static List<(char Kind, string Text)> Naive(string[] a, string[] b)
    {
        var start = 0;
        while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
        var endA = a.Length;
        var endB = b.Length;
        while (endA > start && endB > start && a[endA - 1] == b[endB - 1]) { endA--; endB--; }
        var ops = new List<(char, string)>();
        for (var i = 0; i < start; i++) ops.Add((' ', a[i]));
        for (var i = start; i < endA; i++) ops.Add(('-', a[i]));
        for (var i = start; i < endB; i++) ops.Add(('+', b[i]));
        for (var i = endA; i < a.Length; i++) ops.Add((' ', a[i]));
        return ops;
    }

    /// <summary>Texte du diff, une ligne par élément.</summary>
    public static string Format(IReadOnlyList<string> lines) => string.Join('\n', lines);
}
