using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Sessions;
using Semaphore.Core.Usage;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Semaphore.Cli.Dashboard;

/// <summary>Données affichées par le tableau de bord (instantané).</summary>
public sealed record DashboardView(
    IReadOnlyList<SessionView> All,
    UsageReport? Usage,
    string? SelectedId,
    string? Error,
    string? Warning,
    bool ShowAll,
    DensityMode Density,
    string ReturnShortcut,
    DateTimeOffset Now,
    bool Inner = false,
    RateLimitSnapshot? Plan = null);

/// <summary>
/// Rendu du tableau de bord, en deux densités : aérée (sections, bordures, marges, ligne sélectionnée surlignée) quand la taille du
/// terminal le permet, compacte (une ligne par session) sinon. Les lignes affichées ne dépassent jamais la hauteur du terminal.
/// </summary>
public sealed class DashboardRenderer
{
    private const int CompactSingleLineFooterWidth = 160;

    private int _scrollTop;

    /// <summary>Le dernier rendu était aéré (sert à la touche « d » qui force l'autre mode).</summary>
    public bool LastRoomy { get; private set; }

    private const int PanelGap = 2;

    private enum PanelMode { None, Side, Below }

    private sealed record PanelPlan(PanelMode Mode, IRenderable? Renderable, int Lines, int TableWidth);

    private readonly List<(int Line, string Id)> _hits = new();

    /// <summary>Lignes d'écran (à partir de 1) des sessions affichées au dernier rendu : sert à relier un clic à une session.</summary>
    public IReadOnlyList<(int Line, string Id)> HitMap => _hits;

    /// <summary>Session affichée à la ligne d'écran <paramref name="y"/> lors du dernier rendu, ou null.</summary>
    public string? SessionAtLine(int y)
    {
        foreach (var (line, id) in _hits)
            if (line == y) return id;
        return null;
    }

    public IRenderable Render(DashboardView v, int width, int height)
    {
        width = Math.Max(40, width);
        height = Math.Max(8, height);
        _hits.Clear();
        var sessions = SessionFilter.Visible(v.All, v.ShowAll);
        var selected = sessions.FirstOrDefault(s => s.Id == v.SelectedId);

        var status = StatusLines(v, sessions, width);
        var roomy = ChooseRoomy(v, sessions, selected, status.Count, width, height);
        LastRoomy = roomy;
        return roomy
            ? RenderRoomy(v, sessions, selected, status, width, height)
            : RenderCompact(v, sessions, selected, status, width, height);
    }

    /// <summary>
    /// Panneau de statistiques : à droite du tableau à partir de 130 colonnes (en aéré, seulement si le tableau garde 100 colonnes),
    /// sinon en dessous ; masqué en compact sous 100 colonnes.
    /// </summary>
    private static PanelPlan PlanPanel(DashboardView v, bool roomy, int width)
    {
        if (!roomy && width < 100) return new PanelPlan(PanelMode.None, null, 0, width);

        var side = width >= 130 && (!roomy || width - StatsPanel.SideWidth - PanelGap >= SessionTable.RoomyMinWidth);
        // Sous le tableau, trois colonnes côte à côte : barres et noms plus courts.
        var blocks = side ? StatsPanel.Build(v.Usage, v.Plan, v.Now) : StatsPanel.Build(v.Usage, v.Plan, v.Now, barWidth: 5, nameWidth: 12);
        var (renderable, lines) = side ? StatsPanel.Side(blocks) : StatsPanel.Stacked(blocks);
        return new PanelPlan(side ? PanelMode.Side : PanelMode.Below, renderable, lines, side ? width - StatsPanel.SideWidth - PanelGap : width);
    }

    /// <summary>Côte à côte : tableau à gauche, panneau à droite (alignés en haut).</summary>
    private static IRenderable SideBySide(IRenderable left, PanelPlan panel)
    {
        var grid = new Grid()
            .AddColumn(new GridColumn().NoWrap().Padding(new Padding(0, 0, PanelGap, 0)).Width(panel.TableWidth + PanelGap))
            .AddColumn(new GridColumn().NoWrap().Padding(new Padding(0)).Width(StatsPanel.SideWidth));
        grid.AddRow(left, panel.Renderable!);
        return grid;
    }

    // ---- choix de la densité ---------------------------------------------------------------------------------------

    private static bool ChooseRoomy(DashboardView v, IReadOnlyList<SessionView> sessions, SessionView? selected, int statusLines, int width, int height)
    {
        if (width < SessionTable.RoomyMinWidth || v.Density == DensityMode.Compact) return false;
        if (v.Density == DensityMode.Roomy) return true;
        var panel = PlanPanel(v, roomy: true, width);
        return RoomyLines(sessions, HasNeeds(selected), statusLines,
                   HelpLines(width, height, v.Inner, v.ShowAll, v.All.Count - sessions.Count, v.ReturnShortcut).Count,
                   panel.Mode == PanelMode.Side ? panel.Lines : 0, panel.Mode == PanelMode.Below ? panel.Lines : 0) <= height - 1;
    }

    private static bool HasNeeds(SessionView? s) => AttentionText(s) != null;

    /// <summary>Ce que la session sélectionnée attend : question à choix ou permission (avec le rappel de la touche r), sinon l'action attendue signalée par le démon.</summary>
    internal static string? AttentionText(SessionView? s)
    {
        if (s is null) return null;
        if (s.AttentionSummary is { } summary) return summary + (ReplyFlow.CanReply(s) ? "   (r : répondre)" : "");
        return s is { State: SessionState.WaitingInput, Needs: not null } ? s.Needs : null;
    }

    /// <summary>Nombre de lignes d'un rendu aéré pour ces sessions (en-tête, sections, tableaux, panneaux, pied de page).</summary>
    public static int RoomyLines(IReadOnlyList<SessionView> window, bool needsPanel, int statusLines, int footerKeyLines,
        int sidePanelLines = 0, int belowPanelLines = 0)
    {
        var active = window.Count(s => s.State != SessionState.Finished);
        var finished = window.Count - active;
        var sectionLines = 0;
        var sections = 0;
        // titre de section (1) + tableau : bordure haute, en-têtes, trait, n lignes (une par session, sans interligne), bordure basse
        if (active > 0 || window.Count == 0) { sectionLines += Math.Max(active, 1) + 5; sections++; }
        if (finished > 0) { sectionLines += finished + 5; sections++; }
        if (sections == 2) sectionLines += 1; // ligne vide entre les sections

        var lines = 3 + Math.Max(sectionLines, sidePanelLines); // titre, usage, ligne vide ; le panneau de droite peut être plus haut
        if (belowPanelLines > 0) lines += 1 + belowPanelLines;  // ligne vide + panneau sous le tableau
        if (needsPanel) lines += 4;                              // ligne vide + panneau de 3 lignes
        lines += statusLines + (statusLines > 0 ? 1 : 0);        // lignes d'état précédées d'une ligne vide
        return lines + 2 + footerKeyLines;                       // ligne vide + trait + touches
    }

    // ---- rendu aéré ------------------------------------------------------------------------------------------------

    private IRenderable RenderRoomy(DashboardView v, IReadOnlyList<SessionView> sessions, SessionView? selected, List<IRenderable> status, int width, int height)
    {
        var keys = HelpLines(width, height, v.Inner, v.ShowAll, v.All.Count - sessions.Count, v.ReturnShortcut);
        var needsPanel = HasNeeds(selected);
        var panel = PlanPanel(v, roomy: true, width);
        var limit = height - 1; // une ligne de marge : jamais de défilement du terminal
        var index = sessions.ToList().FindIndex(s => s.Id == v.SelectedId);

        int Fit(int top)
        {
            for (var m = sessions.Count - top; m > 1; m--)
                if (RoomyLines(sessions.Skip(top).Take(m).ToList(), needsPanel, status.Count, keys.Count,
                        panel.Mode == PanelMode.Side ? panel.Lines : 0, panel.Mode == PanelMode.Below ? panel.Lines : 0) <= limit) return m;
            return 1;
        }

        var capacity = Fit(_scrollTop);
        _scrollTop = SessionTable.ScrollTop(sessions.Count, index, capacity, _scrollTop);
        capacity = Fit(_scrollTop);
        if (index >= _scrollTop + capacity) _scrollTop = index - capacity + 1; // la sélection reste visible
        var page = sessions.Skip(_scrollTop).Take(capacity).ToList();

        var lines = new List<IRenderable>
        {
            TitleLine(v, width, sessions.Count > capacity ? $"[{_scrollTop + 1}-{_scrollTop + page.Count}/{sessions.Count}]" : null),
            UsageLine(v),
            Blank()
        };

        // Les sections (titres + tableaux) : positions d'écran mémorisées au passage pour relier un clic à une session.
        var left = new List<IRenderable>();
        var line = 4; // lignes 1 à 3 : titre, usage, ligne vide
        void AddSection(string title, List<SessionView> rows)
        {
            left.Add(new Markup(title));
            left.Add(SessionTable.Build(rows, panel.TableWidth, v.SelectedId, style: TableStyle.Dashboard));
            var tableStart = line + 1;
            for (var i = 0; i < rows.Count; i++) _hits.Add((tableStart + 3 + i, rows[i].Id)); // bordure, en-têtes, trait, puis une ligne par session
            line = tableStart + Math.Max(rows.Count, 1) + 4; // bordure haute, en-têtes, trait, n lignes, bordure basse
        }

        var active = page.Where(s => s.State != SessionState.Finished).ToList();
        var finished = page.Where(s => s.State == SessionState.Finished).ToList();
        if (active.Count > 0 || page.Count == 0)
            AddSection($"[bold]Sessions actives[/] [grey]({sessions.Count(s => s.State != SessionState.Finished)})[/]", active);
        if (finished.Count > 0)
        {
            if (active.Count > 0) { left.Add(Blank()); line++; }
            AddSection($"[bold]Terminées[/] [grey]({sessions.Count(s => s.State == SessionState.Finished)})[/]", finished);
        }

        lines.Add(panel.Mode == PanelMode.Side ? SideBySide(new Rows(left), panel) : new Rows(left));
        if (panel.Mode == PanelMode.Below)
        {
            lines.Add(Blank());
            lines.Add(panel.Renderable!);
        }

        if (needsPanel)
        {
            lines.Add(Blank());
            lines.Add(new Panel(new Markup($"[yellow]{Fmt.Safe(selected!.Name, 30)}[/] attend : {Fmt.Safe(AttentionText(selected), width - 12 - Math.Min(30, selected.Name.Length))}"))
                .Header(" Demande en attente ").RoundedBorder().BorderColor(Color.Yellow).Expand());
        }

        if (status.Count > 0) lines.Add(Blank());
        lines.AddRange(status);
        lines.Add(Blank());
        lines.Add(new Rule().RuleStyle(Style.Parse("grey")));
        lines.AddRange(keys.Select(k => (IRenderable)new Markup(k)));
        return new Rows(lines);
    }

    private static IRenderable TitleLine(DashboardView v, int width, string? position)
    {
        var left = $"Sémaphore {AppInfo.Version}";
        var right = (position != null ? position + "   " : "") + v.Now.ToLocalTime().ToString("HH:mm");
        var gap = Math.Max(2, width - 1 - left.Length - right.Length);
        return new Markup($"[bold]Sémaphore[/] [grey]{AppInfo.Version}[/]{new string(' ', gap)}[grey]{Markup.Escape(right)}[/]");
    }

    private static IRenderable UsageLine(DashboardView v)
    {
        if (v.Usage is null) return new Markup("[grey]usage : -[/]");
        string Part(string label, UsageWindow w) => $"[grey]{label}[/]  [bold]{Fmt.Tokens(w.Total.Fresh)}[/]";
        const string sep = "   [grey]·[/]   ";
        return new Markup($"{Part("5 h", v.Usage.Last5Hours)}{sep}{Part("jour", v.Usage.Today)}{sep}{Part("semaine", v.Usage.Last7Days)}   [grey](hors cache lu)[/]");
    }

    private static IRenderable Blank() => new Markup(" ");

    // ---- rendu compact ---------------------------------------------------------------------------------------------

    private IRenderable RenderCompact(DashboardView v, IReadOnlyList<SessionView> sessions, SessionView? selected, List<IRenderable> status, int width, int height)
    {
        var footer = new List<IRenderable>(status);
        if (HasNeeds(selected))
            footer.Add(new Markup($"[yellow]{Fmt.Safe($"▶ {selected!.Name} attend : {AttentionText(selected)}", width - 1)}[/]"));
        footer.AddRange(HelpLines(width, height, v.Inner, v.ShowAll, v.All.Count - sessions.Count, v.ReturnShortcut).Select(k => (IRenderable)new Markup(k)));

        // Lignes disponibles : hauteur - en-tête - pied de page - 1 de marge ; le tableau y prend 1 ligne de titres + les sessions.
        var available = height - 1 - footer.Count - 1;
        var panel = PlanPanel(v, roomy: false, width);
        // Un panneau trop haut pour le terminal est masqué plutôt que de rogner les sessions.
        if (panel.Mode == PanelMode.Side && panel.Lines > available) panel = new PanelPlan(PanelMode.None, null, 0, width);
        if (panel.Mode == PanelMode.Below && available - panel.Lines - 1 < Math.Min(3, sessions.Count) + 1) panel = new PanelPlan(PanelMode.None, null, 0, width);
        if (panel.Mode == PanelMode.Below) available -= panel.Lines + 1;

        var rows = Math.Max(1, available - 1);
        var index = sessions.ToList().FindIndex(s => s.Id == v.SelectedId);
        _scrollTop = SessionTable.ScrollTop(sessions.Count, index, rows, _scrollTop);
        var page = sessions.Skip(_scrollTop).Take(rows).ToList();
        for (var i = 0; i < page.Count; i++) _hits.Add((3 + i, page[i].Id)); // ligne 1 : en-tête ; ligne 2 : titres de colonnes

        var position = sessions.Count > rows ? $"  [grey][[{_scrollTop + 1}-{_scrollTop + page.Count}/{sessions.Count}]][/]" : "";
        var wide = width >= 126;
        var usage = v.Usage is null
            ? "[grey]usage : -[/]"
            : wide ? DetailRenderer.UsageLine(v.Usage) + "  [grey](hors cache lu)[/]" : DetailRenderer.UsageLineCompact(v.Usage);
        var header = new Markup($"[bold]Sémaphore[/] [grey]{AppInfo.Version} {v.Now.ToLocalTime():HH:mm}[/]  {usage}{position}");

        var table = SessionTable.Build(page, panel.TableWidth, v.SelectedId);
        var lines = new List<IRenderable> { header, panel.Mode == PanelMode.Side ? SideBySide(table, panel) : table };
        if (panel.Mode == PanelMode.Below)
        {
            lines.Add(Blank());
            lines.Add(panel.Renderable!);
        }
        lines.AddRange(footer);
        return new Rows(lines);
    }

    // ---- lignes d'état et pied de page -----------------------------------------------------------------------------

    private static List<IRenderable> StatusLines(DashboardView v, IReadOnlyList<SessionView> sessions, int width)
    {
        var lines = new List<IRenderable>();
        var waiting = sessions.Where(s => s.IsWaitingForAnswer).Select(s => s.Name).ToList();
        if (waiting.Count > 0)
            lines.Add(new Markup($"[yellow]{Fmt.Safe("◆ " + string.Join(", ", waiting) + " : réponse attendue (r répondre · s envoyer)", width - 1)}[/]"));
        if (v.Error != null)
            lines.Add(new Markup($"[yellow]{Fmt.Safe("⚠ Rafraîchissement impossible (dernier état gardé) : " + v.Error, width - 1)}[/]"));
        if (v.Warning != null)
            lines.Add(new Markup($"[yellow]{Fmt.Safe("⚠ " + v.Warning, width - 1)}[/]"));
        return lines;
    }

    /// <summary>Hauteur en dessous de laquelle l'aide se réduit à une ligne (« ? aide »).</summary>
    public const int CollapsedHelpBelowHeight = 20;

    private const int HelpLabelWidth = 10;
    private const int HelpItemGap = 4;

    private static readonly (string Key, string Label)[] NavigateItems =
        [("↑↓", "choisir une session"), ("⏎", "ouvrir la session"), ("v", "détail"), ("a", "agents"), ("o", "artefacts")];

    private static readonly (string Key, string Label)[] ActItems =
        [("n", "nouvelle session"), ("s", "envoyer un message"), ("r", "répondre"), ("c", "compacter (/compact)"), ("x", "vider (/clear)"), ("f", "fermer la session")];

    /// <summary>
    /// Aide explicite des touches, groupée par thème en colonnes alignées : la touche en couleur, son action en clair et atténuée.
    /// Un groupe qui ne tient pas passe à la ligne sans jamais couper une paire touche + libellé. Sous
    /// <see cref="CollapsedHelpBelowHeight"/> lignes, l'aide se réduit à « ? aide » (la touche ? affiche l'aide complète).
    /// </summary>
    public static List<string> HelpLines(int width, int height, bool inner, bool showAll, int hidden, string returnShortcut)
    {
        static string K(string key) => $"[cyan]{Markup.Escape(key)}[/]";
        if (height < CollapsedHelpBelowHeight)
            return [$"{K("?")} [grey]aide[/]   {K("⏎")} [grey]ouvrir[/]   {K("q")} [grey]{(inner ? "détacher" : "quitter")}[/]"];

        var hide = showAll ? "masquer les sessions vides" : hidden > 0 ? $"sessions vides (+{hidden})" : "sessions vides";
        var groups = new List<(string Name, (string Key, string Label)[] Items)>
        {
            ("Naviguer", NavigateItems),
            ("Agir", ActItems),
            ("Afficher", [("h", hide), ("d", "densité aérée/compacte")])
        };
        groups.Add(inner
            ? ("tmux", [(returnShortcut, "revenir ici"), ("Ctrl+b n/p", "session suivante/précédente"),
                        ("q", "quitter sans rien arrêter"), ("Q", "fermer le tableau de bord")])
            : ("Quitter", [("q", "quitter le tableau de bord")]));

        var lines = new List<string>();
        foreach (var (name, items) in groups)
        {
            var current = $"[grey]{name.PadRight(HelpLabelWidth)}[/]";
            var currentLen = HelpLabelWidth;
            var first = true;
            foreach (var (key, label) in items)
            {
                var plain = key.Length + 1 + label.Length;
                if (!first && currentLen + HelpItemGap + plain > width - 1)
                {
                    lines.Add(current);
                    current = new string(' ', HelpLabelWidth); // suite alignée sous la première colonne
                    currentLen = HelpLabelWidth;
                    first = true;
                }
                current += (first ? "" : new string(' ', HelpItemGap)) + $"{K(key)} [grey]{Markup.Escape(label)}[/]";
                currentLen += (first ? 0 : HelpItemGap) + plain;
                first = false;
            }
            lines.Add(current);
        }
        return lines;
    }
}
