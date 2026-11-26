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
    bool Inner = false);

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

    public IRenderable Render(DashboardView v, int width, int height)
    {
        width = Math.Max(40, width);
        height = Math.Max(8, height);
        var sessions = SessionFilter.Visible(v.All, v.ShowAll);
        var selected = sessions.FirstOrDefault(s => s.Id == v.SelectedId);

        var status = StatusLines(v, sessions, width);
        var roomy = ChooseRoomy(v, sessions, selected, status.Count, width, height);
        LastRoomy = roomy;
        return roomy
            ? RenderRoomy(v, sessions, selected, status, width, height)
            : RenderCompact(v, sessions, selected, status, width, height);
    }

    // ---- choix de la densité ---------------------------------------------------------------------------------------

    private static bool ChooseRoomy(DashboardView v, IReadOnlyList<SessionView> sessions, SessionView? selected, int statusLines, int width, int height)
    {
        if (width < SessionTable.RoomyMinWidth || v.Density == DensityMode.Compact) return false;
        if (v.Density == DensityMode.Roomy) return true;
        return RoomyLines(sessions, HasNeeds(selected), statusLines, FooterKeyLines(width, v.ReturnShortcut, v.Inner).Count) <= height - 1;
    }

    private static bool HasNeeds(SessionView? s) => s is { State: SessionState.WaitingInput, Needs: not null };

    /// <summary>Nombre de lignes d'un rendu aéré pour ces sessions (en-tête, sections, tableaux, panneau, pied de page).</summary>
    public static int RoomyLines(IReadOnlyList<SessionView> window, bool needsPanel, int statusLines, int footerKeyLines)
    {
        var active = window.Count(s => s.State != SessionState.Finished);
        var finished = window.Count - active;
        var lines = 3; // titre, usage, ligne vide
        var sections = 0;
        // titre de section (1) + tableau : bordure haute, en-têtes, trait, n lignes + (n-1) traits, bordure basse
        if (active > 0 || window.Count == 0) { lines += 2 * Math.Max(active, 1) + 4; sections++; }
        if (finished > 0) { lines += 2 * finished + 4; sections++; }
        if (sections == 2) lines += 1; // ligne vide entre les sections
        if (needsPanel) lines += 4;    // ligne vide + panneau de 3 lignes
        lines += statusLines + (statusLines > 0 ? 1 : 0); // lignes d'état précédées d'une ligne vide
        return lines + 2 + footerKeyLines; // ligne vide + trait + touches
    }

    // ---- rendu aéré ------------------------------------------------------------------------------------------------

    private IRenderable RenderRoomy(DashboardView v, IReadOnlyList<SessionView> sessions, SessionView? selected, List<IRenderable> status, int width, int height)
    {
        var keys = FooterKeyLines(width, v.ReturnShortcut, v.Inner);
        var needsPanel = HasNeeds(selected);
        var limit = height - 1; // une ligne de marge : jamais de défilement du terminal
        var index = sessions.ToList().FindIndex(s => s.Id == v.SelectedId);

        int Fit(int top)
        {
            for (var m = sessions.Count - top; m > 1; m--)
                if (RoomyLines(sessions.Skip(top).Take(m).ToList(), needsPanel, status.Count, keys.Count) <= limit) return m;
            return Math.Max(1, Math.Min(1, sessions.Count - top));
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

        var active = page.Where(s => s.State != SessionState.Finished).ToList();
        var finished = page.Where(s => s.State == SessionState.Finished).ToList();
        if (active.Count > 0 || page.Count == 0)
        {
            lines.Add(new Markup($"[bold]Sessions actives[/] [grey]({sessions.Count(s => s.State != SessionState.Finished)})[/]"));
            lines.Add(SessionTable.Build(active, width, v.SelectedId, style: TableStyle.Dashboard));
        }
        if (finished.Count > 0)
        {
            if (active.Count > 0) lines.Add(Blank());
            lines.Add(new Markup($"[bold]Terminées[/] [grey]({sessions.Count(s => s.State == SessionState.Finished)})[/]"));
            lines.Add(SessionTable.Build(finished, width, v.SelectedId, style: TableStyle.Dashboard));
        }

        if (needsPanel)
        {
            lines.Add(Blank());
            lines.Add(new Panel(new Markup($"[yellow]{Fmt.Safe(selected!.Name, 30)}[/] attend : {Fmt.Safe(selected.Needs, width - 12 - Math.Min(30, selected.Name.Length))}"))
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
            footer.Add(new Markup($"[yellow]{Fmt.Safe($"▶ {selected!.Name} attend : {selected.Needs}", width - 1)}[/]"));
        footer.AddRange(CompactKeyLines(v, sessions, width).Select(k => (IRenderable)new Markup(k)));

        // Lignes disponibles pour les sessions : hauteur - en-tête - titres de colonnes - pied de page - 1 de marge.
        var rows = Math.Max(1, height - 1 - 1 - footer.Count - 1);
        var index = sessions.ToList().FindIndex(s => s.Id == v.SelectedId);
        _scrollTop = SessionTable.ScrollTop(sessions.Count, index, rows, _scrollTop);
        var page = sessions.Skip(_scrollTop).Take(rows).ToList();

        var position = sessions.Count > rows ? $"  [grey][[{_scrollTop + 1}-{_scrollTop + page.Count}/{sessions.Count}]][/]" : "";
        var wide = width >= 126;
        var usage = v.Usage is null
            ? "[grey]usage : -[/]"
            : wide ? DetailRenderer.UsageLine(v.Usage) + "  [grey](hors cache lu)[/]" : DetailRenderer.UsageLineCompact(v.Usage);
        var header = new Markup($"[bold]Sémaphore[/] [grey]{AppInfo.Version} {v.Now.ToLocalTime():HH:mm}[/]  {usage}{position}");

        var lines = new List<IRenderable> { header, SessionTable.Build(page, width, v.SelectedId) };
        lines.AddRange(footer);
        return new Rows(lines);
    }

    private static IEnumerable<string> CompactKeyLines(DashboardView v, IReadOnlyList<SessionView> sessions, int width)
    {
        var hidden = v.All.Count - sessions.Count;
        var hide = v.ShowAll ? "h masquer les vides" : hidden > 0 ? $"h vides (+{hidden})" : "h vides";
        var back = $"retour : {v.ReturnShortcut}";
        string Line(string text) => $"[grey]{Fmt.Safe(text, width - 1)}[/]";

        if (width >= CompactSingleLineFooterWidth)
        {
            yield return Line($"↑↓ choisir  ⏎ basculer ({back})  n nouvelle  v détail  c /compact  x /clear  a agents  s envoyer  f fermer  {hide}  d densité  {Quit(v.Inner)}");
            yield break;
        }
        yield return Line($"↑↓ choisir  ⏎ basculer ({back})  v détail  {Quit(v.Inner)}");
        yield return Line("n nouvelle  s envoyer  c /compact  x /clear  f fermer  a agents");
        yield return Line($"{hide}  d densité");
    }

    // ---- lignes d'état et pied de page -----------------------------------------------------------------------------

    private static List<IRenderable> StatusLines(DashboardView v, IReadOnlyList<SessionView> sessions, int width)
    {
        var lines = new List<IRenderable>();
        var waiting = sessions.Where(s => s.State == SessionState.WaitingInput).Select(s => s.Name).ToList();
        if (waiting.Count > 0)
            lines.Add(new Markup($"[yellow]{Fmt.Safe("◆ " + string.Join(", ", waiting) + " : réponse attendue (s)", width - 1)}[/]"));
        if (v.Error != null)
            lines.Add(new Markup($"[yellow]{Fmt.Safe("⚠ Rafraîchissement impossible (dernier état gardé) : " + v.Error, width - 1)}[/]"));
        if (v.Warning != null)
            lines.Add(new Markup($"[yellow]{Fmt.Safe("⚠ " + v.Warning, width - 1)}[/]"));
        return lines;
    }

    /// <summary>Touches groupées par thème (aéré) : la touche en couleur, le libellé atténué ; deux lignes si besoin.</summary>
    // Dans la fenêtre 0 : q détache le client (tout continue de tourner), Q quitte le tableau de bord.
    private static string Quit(bool inner) => inner ? "q détacher  Q quitter" : "q quitter";

    public static List<string> FooterKeyLines(int width, string returnShortcut, bool inner = true)
    {
        static string K(string key) => $"[cyan]{Markup.Escape(key)}[/]";
        var groups = new List<(string Markup, int Plain)>
        {
            ($"[grey]Naviguer[/] {K("↑↓")} {K("⏎")} {K("v")} {K("a")}", "Naviguer ↑↓ ⏎ v a".Length),
            ($"[grey]Agir[/] {K("n")} {K("s")} {K("c")} {K("x")} {K("f")}", "Agir n s c x f".Length),
            ($"[grey]Afficher[/] {K("h")} {K("d")}", "Afficher h d".Length),
            (inner ? $"{K("q")} [grey]détacher[/]  {K("Q")} [grey]quitter[/]" : $"{K("q")} [grey]quitter[/]",
                inner ? "q détacher  Q quitter".Length : "q quitter".Length)
        };
        const string sep = "   [grey]│[/]   ";
        const int sepLen = 7;

        var lines = new List<string>();
        var current = "";
        var currentLen = 0;
        foreach (var (markup, plain) in groups)
        {
            if (current.Length > 0 && currentLen + sepLen + plain > width - 1)
            {
                lines.Add(current);
                current = "";
                currentLen = 0;
            }
            current += (current.Length > 0 ? sep : "") + markup;
            currentLen += (currentLen > 0 ? sepLen : 0) + plain;
        }
        lines.Add(current);
        lines.Add($"[grey]⏎ basculer · retour : [/][cyan]{Markup.Escape(returnShortcut)}[/] [grey](tableau de bord)[/]");
        return lines;
    }
}
