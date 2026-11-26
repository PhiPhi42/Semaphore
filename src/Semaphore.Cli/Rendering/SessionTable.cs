using Semaphore.Core.Sessions;
using Spectre.Console;

namespace Semaphore.Cli.Rendering;

/// <summary>
/// Tableau des sessions : une ligne par session quelle que soit la largeur. Les colonnes facultatives
/// (tokens, lieu, agents, dernière question) disparaissent quand la largeur manque.
/// </summary>
public static class SessionTable
{
    private const int NameMin = 16;
    private const int NameMax = 28;
    private const int StateWidth = 10;
    private const int ContextWidth = 10;
    private const int IdWidth = 8;
    private const int PlaceWidth = 8;
    private const int TokensWidth = 5;
    private const int AgentsWidth = 5;
    private const int QuestionMin = 14;
    private const int Padding = 1; // espace à droite de chaque colonne

    /// <summary>Colonnes retenues pour une largeur de terminal donnée.</summary>
    public sealed record Layout(int NameWidth, bool Id, bool Tokens, bool Place, bool Agents, int QuestionWidth);

    public static Layout ComputeLayout(int terminalWidth, bool showId = false)
    {
        var budget = Math.Max(40, terminalWidth - 1); // une colonne de marge : jamais d'écriture dans la dernière
        var used = NameMin + Padding + StateWidth + Padding + ContextWidth + Padding;

        bool Fits(int width) => used + width + Padding <= budget;
        bool Take(int width)
        {
            if (!Fits(width)) return false;
            used += width + Padding;
            return true;
        }

        var id = showId && Take(IdWidth);
        var tokens = Take(TokensWidth);
        var place = Take(PlaceWidth);
        var agents = Take(AgentsWidth);

        var remaining = budget - used;
        var question = 0;
        if (remaining >= QuestionMin + Padding)
        {
            question = Math.Min(remaining - Padding, 70);
            used += question + Padding;
        }
        var name = Math.Clamp(NameMin + (budget - used), NameMin, NameMax);
        return new Layout(name, id, tokens, place, agents, question);
    }

    /// <summary>Largeur utile du terminal (sortie redirigée : 160).</summary>
    public static int TerminalWidth() => Console.IsOutputRedirected ? 160 : Math.Max(40, Console.WindowWidth);

    /// <summary>Tableau pour <paramref name="sessions"/> ; <paramref name="selectedId"/> met une ligne en évidence.</summary>
    public static Table Build(IReadOnlyList<SessionView> sessions, int width, string? selectedId = null, bool showId = false)
    {
        var layout = ComputeLayout(width, showId);
        var table = new Table().Border(TableBorder.None).HideRowSeparators();

        // Largeurs fixes (contenu + 1 espace à droite) : la mise en page ne bouge pas quand le contenu change.
        TableColumn Col(string title, int width, bool right = false)
        {
            var c = new TableColumn($"[grey]{title}[/]").NoWrap().Padding(new Padding(0, 0, Padding, 0)).Width(width + Padding);
            return right ? c.RightAligned() : c;
        }

        table.AddColumn(Col("session", layout.NameWidth));
        if (layout.Id) table.AddColumn(Col("id", IdWidth));
        table.AddColumn(Col("état", StateWidth));
        if (layout.Place) table.AddColumn(Col("lieu", PlaceWidth));
        table.AddColumn(Col("contexte", ContextWidth));
        if (layout.Tokens) table.AddColumn(Col("tok.", TokensWidth, right: true));
        if (layout.Agents) table.AddColumn(Col("ag.", AgentsWidth, right: true));
        if (layout.QuestionWidth > 0) table.AddColumn(Col("dernière question", layout.QuestionWidth));

        if (sessions.Count == 0)
        {
            table.AddRow("[grey]Aucune session.[/]");
            return table;
        }

        foreach (var s in sessions)
        {
            var selected = s.Id == selectedId;
            var name = Fmt.Safe(s.Name, layout.NameWidth - 2);
            var cells = new List<string> { (selected ? "[bold blue]▶[/] " : "  ") + (selected ? $"[bold]{name}[/]" : name) };
            if (layout.Id) cells.Add($"[grey]{s.Id}[/]");
            cells.Add(Fmt.StateShort(s.State));
            if (layout.Place) cells.Add(Fmt.PlaceShort(s));
            cells.Add(Fmt.ContextCompact(s));
            if (layout.Tokens) cells.Add(Fmt.TokensShort(s.Tokens.Fresh));
            if (layout.Agents) cells.Add(Fmt.Agents(s));
            if (layout.QuestionWidth > 0)
                cells.Add(s.LastQuestion is null ? "[grey]-[/]" : Fmt.Safe(s.LastQuestion, layout.QuestionWidth));
            table.AddRow(cells.ToArray());
        }
        return table;
    }

    /// <summary>
    /// Fenêtre de défilement : renvoie le premier index à afficher pour que la sélection reste visible
    /// (<paramref name="top"/> est conservé tant que possible pour éviter les sauts).
    /// </summary>
    public static int ScrollTop(int count, int selectedIndex, int visibleRows, int top)
    {
        if (visibleRows <= 0 || count <= visibleRows) return 0;
        top = Math.Clamp(top, 0, count - visibleRows);
        if (selectedIndex < 0) return top;
        if (selectedIndex < top) top = selectedIndex;
        else if (selectedIndex >= top + visibleRows) top = selectedIndex - visibleRows + 1;
        return Math.Clamp(top, 0, count - visibleRows);
    }
}
