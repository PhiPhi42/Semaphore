using Semaphore.Core.Sessions;
using Spectre.Console;

namespace Semaphore.Cli.Rendering;

/// <summary>Apparence du tableau des sessions.</summary>
/// <param name="Roomy">Bordure légère et marges de 2 (sinon : sans bordure, marges minimales, une ligne par session).</param>
/// <param name="Highlight">Ligne sélectionnée en couleur sur toute sa largeur (en plus de ▶).</param>
public sealed record TableStyle(bool Roomy, bool Highlight = false)
{
    public static readonly TableStyle Compact = new(false);
    /// <summary>Pour <c>sem ls</c> : bordure légère, marges de 2, pas d'espace entre les sessions.</summary>
    public static readonly TableStyle List = new(true);
    /// <summary>Pour le tableau de bord aéré.</summary>
    public static readonly TableStyle Dashboard = new(true, Highlight: true); // aéré : sections, bordures, surlignage ; une seule ligne par session (pas d'interligne)
}

/// <summary>
/// Tableau des sessions. Les colonnes facultatives (tokens, lieu, agents, dernière question) disparaissent quand la
/// largeur manque ; en mode compact, une ligne par session quelle que soit la largeur.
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
    private const int Padding = 1; // mode compact : espace à droite de chaque colonne

    /// <summary>Largeur minimale du terminal pour le mode aéré.</summary>
    public const int RoomyMinWidth = 100;

    private const int RoomyPad = 2;                       // marge intérieure de chaque côté d'une cellule
    private const int RoomyExtra = RoomyPad * 2 + 1;      // marges + une bordure verticale par colonne

    /// <summary>Colonnes retenues pour une largeur de terminal donnée.</summary>
    public sealed record Layout(int NameWidth, bool Id, bool Tokens, bool Place, bool Agents, int QuestionWidth, bool Roomy = false);

    public static Layout ComputeLayout(int terminalWidth, bool showId = false, bool roomy = false) =>
        roomy ? ComputeRoomy(terminalWidth, showId) : ComputeCompact(terminalWidth, showId);

    private static Layout ComputeCompact(int terminalWidth, bool showId)
    {
        var budget = Math.Max(40, terminalWidth - 1); // une colonne de marge : jamais d'écriture dans la dernière
        var used = NameMin + Padding + StateWidth + Padding + ContextWidth + Padding;

        bool Take(int width)
        {
            if (used + width + Padding > budget) return false;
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

    private static Layout ComputeRoomy(int terminalWidth, bool showId)
    {
        var budget = Math.Max(RoomyMinWidth - 1, terminalWidth - 1);
        var used = 1 + (NameMax + RoomyExtra) + (StateWidth + RoomyExtra) + (ContextWidth + RoomyExtra); // 1 = bordure de droite

        bool Take(int width)
        {
            if (used + width + RoomyExtra > budget) return false;
            used += width + RoomyExtra;
            return true;
        }

        var id = showId && Take(IdWidth);
        var tokens = Take(TokensWidth);
        var place = Take(PlaceWidth);
        var agents = Take(AgentsWidth);

        var remaining = budget - used;
        var question = remaining >= QuestionMin + RoomyExtra ? Math.Min(remaining - RoomyExtra, 70) : 0;
        return new Layout(NameMax, id, tokens, place, agents, question, Roomy: true);
    }

    /// <summary>Largeur utile du terminal (sortie redirigée : 160).</summary>
    public static int TerminalWidth() => Console.IsOutputRedirected ? 160 : Math.Max(40, Console.WindowWidth);

    /// <summary>Tableau pour <paramref name="sessions"/> ; <paramref name="selectedId"/> met une ligne en évidence.</summary>
    public static Table Build(IReadOnlyList<SessionView> sessions, int width, string? selectedId = null, bool showId = false, TableStyle? style = null)
    {
        style ??= TableStyle.Compact;
        var layout = ComputeLayout(width, showId, style.Roomy);
        var table = new Table().Border(style.Roomy ? TableBorder.Horizontal : TableBorder.None).BorderColor(Color.Grey);
        table.HideRowSeparators();

        var left = style.Roomy ? RoomyPad : 0;
        var right = style.Roomy ? RoomyPad : Padding;

        // Largeurs fixes : la mise en page ne bouge pas quand le contenu change. La marge est écrite dans la cellule
        // (et non dans le padding de Spectre) pour que le surlignage de la ligne sélectionnée soit continu.
        var columns = new List<(string Title, int Width, bool Right)> { ("session", layout.NameWidth, false) };
        if (layout.Id) columns.Add(("id", IdWidth, false));
        columns.Add(("état", StateWidth, false));
        if (layout.Place) columns.Add(("lieu", PlaceWidth, false));
        columns.Add(("contexte", ContextWidth, false));
        if (layout.Tokens) columns.Add((style.Roomy ? "tokens" : "tok.", TokensWidth, true));
        if (layout.Agents) columns.Add(("ag.", AgentsWidth, true));
        if (layout.QuestionWidth > 0) columns.Add(("dernière question", layout.QuestionWidth, false));

        foreach (var (title, w, isRight) in columns)
            table.AddColumn(new TableColumn(Cell($"[bold grey]{title}[/]", w, isRight, left, right, highlight: false))
                .NoWrap().Padding(new Padding(0)).Width(w + left + right));

        if (sessions.Count == 0)
        {
            table.AddRow("[grey]Aucune session.[/]");
            return table;
        }

        for (var i = 0; i < sessions.Count; i++)
        {
            var s = sessions[i];
            var selected = s.Id == selectedId;
            var highlight = selected && style.Highlight;
            var badge = ArtifactBadge(s);
            var name = Fmt.Safe(s.Name, layout.NameWidth - 2 - badge.Length);
            var badgeMarkup = badge.Length > 0 ? $"[cyan]{badge}[/]" : "";
            var cells = new List<(string Markup, int Width, bool Right)>
            {
                ((selected ? "[bold blue]▶[/] " : "  ") + (selected ? $"[bold]{name}[/]" : name) + badgeMarkup, layout.NameWidth, false)
            };
            if (layout.Id) cells.Add(($"[grey]{s.Id}[/]", IdWidth, false));
            cells.Add((Fmt.StateShort(s.State), StateWidth, false));
            if (layout.Place) cells.Add((Fmt.PlaceShort(s), PlaceWidth, false));
            cells.Add((Fmt.ContextCompact(s), ContextWidth, false));
            if (layout.Tokens) cells.Add((Fmt.TokensShort(s.Tokens.Fresh), TokensWidth, true));
            if (layout.Agents) cells.Add((Fmt.Agents(s), AgentsWidth, true));
            if (layout.QuestionWidth > 0)
                cells.Add((QuestionCell(s, layout.QuestionWidth), layout.QuestionWidth, false));

            table.AddRow(cells.Select(c => Cell(c.Markup, c.Width, c.Right, left, right, highlight)).ToArray());
        }
        return table;
    }

    /// <summary>Indicateur d'artefacts claude.ai de la session (« ◆2 »), précédé d'une espace ; vide s'il n'y en a pas. Quatre caractères au plus.</summary>
    public static string ArtifactBadge(SessionView s) =>
        s.Artifacts.Count == 0 ? "" : " ◆" + (s.Artifacts.Count > 9 ? "9+" : s.Artifacts.Count.ToString());

    /// <summary>Ce que la session attend (question à choix, permission, invite), en évidence, sinon sa dernière question.</summary>
    private static string QuestionCell(SessionView s, int width) =>
        s.AttentionSummary is { } attention ? $"[yellow]{Fmt.Safe(attention, width)}[/]"
        : s.LastQuestion is null ? "[grey]-[/]"
        : Fmt.Safe(s.LastQuestion, width);

    /// <summary>
    /// Contenu d'une cellule : marges, texte complété à la largeur de la colonne, et surlignage (texte uni, gras, sur fond bleu)
    /// pour la ligne sélectionnée.
    /// </summary>
    private static string Cell(string markup, int width, bool alignRight, int left, int right, bool highlight)
    {
        var plain = Markup.Remove(markup);
        var fill = new string(' ', Math.Max(0, width - plain.Length));
        if (highlight)
        {
            var text = alignRight ? fill + plain : plain + fill;
            return $"[bold white on blue]{Markup.Escape(new string(' ', left) + text + new string(' ', right))}[/]";
        }
        var body = alignRight ? fill + markup : markup + fill;
        return new string(' ', left) + body + new string(' ', right);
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
