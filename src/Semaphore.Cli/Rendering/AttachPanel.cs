using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Semaphore.Cli.Dashboard;
using Semaphore.Core;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Usage;
using Spectre.Console;
using Spectre.Console.Rendering;

using SpectreMarkup = Spectre.Console.Markup;

namespace Semaphore.Cli.Rendering;

/// <summary>
/// Panneau d'attache (backend natif) : deux lignes en bas du terminal.
/// Ligne 1 : onglets numérotés des sessions du groupe (même ordre que <c>Ctrl+b n</c>/<c>p</c>/<c>1</c>…<c>9</c>), la courante en évidence (couleurs de la barre tmux),
/// avec une pastille d'état. Ligne 2 : la session courante (action attendue, nom, modèle, contexte, agents, forfait 5 h et 7 j, rappel des raccourcis),
/// dont les éléments disparaissent par priorité quand la largeur manque. Le rendu est du texte avec séquences SGR, sans retour à la ligne ni positionnement.
/// En mode usage (<c>Ctrl+b u</c>), les blocs de <see cref="StatsPanel"/> (forfait avec heure de réinitialisation, modèles, agents sur 7 jours) sont ajoutés
/// au-dessus de ces deux lignes, côte à côte comme sous le tableau du tableau de bord ; moins de colonnes si la largeur manque (agents d'abord, puis modèles).
/// </summary>
public sealed class AttachPanel : IAttachPanel
{
    private const string Reset = "\u001b[0m";
    private const string CurrentTab = "\u001b[1;38;5;235;48;5;180m"; // comme la fenêtre courante de la barre tmux (fg 235, bg 180, gras)
    private const string Grey = "38;5;245";
    private const int BarCells = 5;
    private const int NeedsMaxCells = 80;

    private readonly Func<IReadOnlyCollection<string>, IReadOnlyList<SessionView>> _views;
    private readonly RateLimitStore _rates;
    private readonly PreferencesStore _preferences;
    private readonly TimeProvider _time;
    private readonly Func<UsageReport?>? _usage;
    private readonly OffscreenRenderer? _offscreen;
    private readonly object _computeGate = new(); // calcul de l'usage (plusieurs secondes) : jamais tenu par le rendu
    private readonly object _renderGate = new();  // rendu hors écran (non réentrant) : rapide
    private volatile UsageReport? _usageReport;   // dernier rapport connu, publié pour les lecteurs sans attendre le calcul
    private DateTimeOffset _usageAt = DateTimeOffset.MinValue;

    /// <summary>Âge toléré du rapport d'usage : son calcul parcourt les transcriptions, il est refait au plus une fois par minute.</summary>
    public static readonly TimeSpan UsageMaxAge = TimeSpan.FromSeconds(60);

    /// <param name="views">Vues des sessions hébergées dans les fenêtres données (<see cref="SessionCatalog.LoadForTargets"/>) ; fonction paresseuse : le catalogue
    /// dépend du backend qui contient ce panneau.</param>
    /// <param name="usage">Calcul de l'usage global (l'index incrémental du tableau de bord) ; appelé seulement en mode usage.</param>
    /// <param name="offscreen">Rendu hors écran des blocs (markup Spectre vers lignes ANSI) ; sans lui, le mode usage n'affiche que les deux lignes.</param>
    public AttachPanel(Func<IReadOnlyCollection<string>, IReadOnlyList<SessionView>> views, RateLimitStore rates, PreferencesStore preferences, TimeProvider time,
        Func<UsageReport?>? usage = null, OffscreenRenderer? offscreen = null)
    {
        _usage = usage;
        _offscreen = offscreen;
        _views = views;
        _rates = rates;
        _preferences = preferences;
        _time = time;
    }

    public bool Enabled
    {
        get => _preferences.Load().AttachPanel;
        set => _preferences.Update(p => p with { AttachPanel = value });
    }

    public bool MouseCapture
    {
        get => _preferences.Load().AttachMouse;
        set => _preferences.Update(p => p with { AttachMouse = value });
    }

    public bool UsageMode
    {
        get => _preferences.Load().AttachPanelUsage;
        set => _preferences.Update(p => p with { AttachPanelUsage = value });
    }

    public AttachPanelInfo Collect(IReadOnlyList<HostedSession> sessions, string target, CancellationToken cancellation, bool includeUsage = false)
    {
        cancellation.ThrowIfCancellationRequested();
        var shown = AttachNavigation.Tabs(sessions, target).Select(s => s.Target).ToList(); // seules les sessions des onglets sont lues
        var views = shown.Count == 0 ? [] : _views(shown);
        if (includeUsage) RefreshUsage(cancellation);
        return new AttachPanelInfo(sessions, views, _rates.Load(), _usageReport); // hors mode usage : le dernier rapport connu, jamais de calcul
    }

    // Calcul coûteux (transcriptions, même index incrémental que le tableau de bord) : au plus une fois par minute, et seulement en mode usage. Un échec compte
    // comme une tentative (sinon recalcul à chaque collecte) et garde le rapport précédent. Le rendu n'attend jamais ce calcul (verrous distincts).
    private void RefreshUsage(CancellationToken cancellation)
    {
        lock (_computeGate)
        {
            var now = _time.GetUtcNow();
            if (_usage is null || (_usageAt != DateTimeOffset.MinValue && now - _usageAt < UsageMaxAge)) return; // dernière tentative récente (réussie ou non)
            cancellation.ThrowIfCancellationRequested();
            _usageAt = now;
            try
            {
                _usageReport = _usage() ?? _usageReport;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // cosmétique : le rapport précédent (s'il y en a un) est gardé jusqu'à la prochaine tentative
            }
        }
    }

    public AttachPanelFrame RenderFrame(AttachPanelInfo info, string target, int columns, bool usage = false, bool usageRefused = false)
    {
        lock (_renderGate) return ComposeFrame(info, target, columns, _time.GetUtcNow(), usage, usageRefused, _offscreen);
    }

    /// <summary>Les lignes du panneau (voir <see cref="RenderFrame"/>).</summary>
    public IReadOnlyList<string> Render(AttachPanelInfo info, string target, int columns, bool usage = false, bool usageRefused = false) =>
        RenderFrame(info, target, columns, usage, usageRefused).Lines;

    /// <summary>
    /// Les lignes du panneau pour un terminal de <paramref name="columns"/> colonnes (chacune occupe au plus <c>columns − 1</c> colonnes) : deux lignes, ou
    /// <see cref="AttachPanelLayout.UsageRows"/> en mode <paramref name="usage"/> (les deux lignes sont alors les dernières).
    /// </summary>
    public static IReadOnlyList<string> Compose(AttachPanelInfo info, string target, int columns, DateTimeOffset now, bool usage = false, bool usageRefused = false,
        OffscreenRenderer? offscreen = null) => ComposeFrame(info, target, columns, now, usage, usageRefused, offscreen).Lines;

    /// <summary>Les lignes du panneau et la carte de ses zones cliquables (onglet tableau de bord, onglets de session ; colonnes en cellules).</summary>
    public static AttachPanelFrame ComposeFrame(AttachPanelInfo info, string target, int columns, DateTimeOffset now, bool usage = false, bool usageRefused = false,
        OffscreenRenderer? offscreen = null)
    {
        var width = Math.Max(1, columns - 1);
        var tabs = AttachNavigation.Tabs(info.Sessions, target);
        var current = info.Sessions.FirstOrDefault(s => s.Target == target || s.Id == target);
        var currentView = current is null
            ? info.Views.FirstOrDefault(v => v.TmuxTarget == target || v.TmuxPaneId == target)
            : ViewOf(info.Views, current);
        List<string> lines = [];
        if (usage) lines.AddRange(UsageArea(info, width, now, offscreen));
        var (tabsLine, zones) = TabsLine(tabs, info.Views, current, width, rowIndex: lines.Count);
        lines.Add(tabsLine);
        lines.Add(DetailLine(info, current, currentView, target, width, now, usageRefused));
        return new AttachPanelFrame(lines, zones);
    }

    // ---- Mode usage : séparateur puis blocs (forfait, modèles, agents) ----

    private static IEnumerable<string> UsageArea(AttachPanelInfo info, int width, DateTimeOffset now, OffscreenRenderer? offscreen)
    {
        const string title = "── Usage ";
        yield return $"\u001b[38;5;240m{title}{new string('─', Math.Max(0, width - Cells(title)))}{Reset}"; // séparée de la session par une ligne discrète

        var rows = new List<string>();
        if (offscreen is not null)
        {
            // Mêmes blocs et mêmes largeurs de barres que sous le tableau du tableau de bord (« trois colonnes »), limités à la hauteur du panneau.
            // Trois modèles et trois agents au plus (puis « autres ») : titre comprise, la ligne « autres » tient dans la hauteur et les parts restent cohérentes.
            var blocks = StatsPanel.Build(info.Usage, info.Limits, now, barWidth: 5, nameWidth: 12, topModels: 3, topAgents: 3);
            var columns = new[] { blocks.Plan, blocks.Models, blocks.Agents }.Select(b => (IReadOnlyList<string>)b.Take(AttachPanelLayout.UsageBlockRows).ToList()).ToList();
            var widths = columns.Select(c => c.Max(l => Cells(SpectreMarkup.Remove(l)))).ToList();
            var shown = 3; // moins de colonnes si la largeur manque : agents d'abord, puis modèles ; le forfait reste
            while (shown > 1 && widths.Take(shown).Sum() + 2 * (shown - 1) > width) shown--;

            var grid = new Grid();
            for (var i = 0; i < shown; i++) grid.AddColumn(new GridColumn().NoWrap().PadRight(i == shown - 1 ? 0 : 2));
            grid.AddRow(columns.Take(shown).Select(c => (IRenderable)new SpectreMarkup(string.Join('\n', c))).ToArray());
            rows.AddRange(offscreen.Render(grid, width, AttachPanelLayout.UsageBlockRows));
        }
        for (var i = 0; i < AttachPanelLayout.UsageBlockRows; i++) yield return i < rows.Count ? rows[i] : "";
    }

    // ---- Ligne 1 : onglets ----

    private sealed record Tab(string Number, string Name, char Dot, string DotCode, bool IsCurrent);

    private static SessionView? ViewOf(IReadOnlyList<SessionView> views, HostedSession session) =>
        views.Where(v => v.TmuxTarget == session.Target)
            .OrderByDescending(v => v.Alive).ThenByDescending(v => v.UpdatedAt ?? v.StartedAt).FirstOrDefault();

    private static string NameOf(HostedSession session, SessionView? view) =>
        Clean(view?.Name is { Length: > 0 } name ? name : session.DisplayName is { Length: > 0 } display ? display : session.Title);

    private static Tab MakeTab(int index, HostedSession session, IReadOnlyList<SessionView> views, bool isCurrent)
    {
        var view = ViewOf(views, session);
        var state = session.Exited ? SessionState.Finished : view?.State ?? SessionState.Idle;
        var (dot, code) = state switch
        {
            SessionState.Running => ('●', isCurrent ? "1;38;5;22" : "32"),
            SessionState.WaitingInput => ('?', isCurrent ? "1;97;41" : "1;30;43"), // l'information utile : à faire ressortir
            SessionState.Finished => ('✓', isCurrent ? "38;5;238" : Grey),
            _ => ('○', isCurrent ? "38;5;238" : Grey)
        };
        var name = NameOf(session, view);
        return new Tab(index <= 9 ? index.ToString(CultureInfo.InvariantCulture) : "·", name.Length == 0 ? Clean(session.Target) : name, dot, code, isCurrent);
    }

    // Ex. « 1 cymanage ● » : un espace de part et d'autre ; la courante sur fond clair.
    private static (string Text, int Cells) Part(Tab tab, int maxName)
    {
        var name = Fit(tab.Name, maxName);
        var cells = 1 + 1 + 1 + Cells(name) + 1 + 1 + 1;
        var text = tab.IsCurrent
            ? $"{CurrentTab} {tab.Number} {name} \u001b[{tab.DotCode}m{tab.Dot}{CurrentTab} {Reset}"
            : $" \u001b[{Grey}m{tab.Number}{Reset} {name} \u001b[{tab.DotCode}m{tab.Dot}{Reset} ";
        return (text, cells);
    }

    // Onglet du tableau de bord, toujours le premier et toujours visible (même quand les onglets sont tronqués) : « 0 ⌂ tableau », cohérent avec Ctrl+b 0.
    private const string DashboardLabel = "tableau";
    private static readonly string DashboardTab = $" \u001b[{Grey}m0{Reset} \u001b[{Grey}m⌂{Reset} {DashboardLabel} ";
    private static readonly int DashboardCells = 1 + 1 + 1 + 1 + 1 + DashboardLabel.Length + 1;

    // Onglets : celui du tableau de bord puis ceux des sessions ; renvoie aussi la carte des zones cliquables (colonnes en cellules, ligne = rowIndex).
    private static (string Line, IReadOnlyList<PanelZone> Zones) TabsLine(IReadOnlyList<HostedSession> sessions, IReadOnlyList<SessionView> views, HostedSession? current,
        int width, int rowIndex)
    {
        List<PanelZone> zones = [new PanelZone(rowIndex, 0, DashboardCells, PanelZoneKind.Dashboard)];
        if (sessions.Count == 0) return (DashboardTab, zones);
        var tabs = sessions.Select((s, i) => MakeTab(i + 1, s, views, current is not null && s.Id == current.Id)).ToList();

        (string, IReadOnlyList<PanelZone>) Build(IReadOnlyList<(string Text, int Cells)> parts, int first, string lead, string tail)
        {
            var line = new StringBuilder(DashboardTab).Append(lead);
            var column = DashboardCells + Cells(StripSgr(lead));
            for (var i = 0; i < parts.Count; i++)
            {
                line.Append(parts[i].Text);
                zones.Add(new PanelZone(rowIndex, column, column + parts[i].Cells, PanelZoneKind.Session, sessions[first + i].Target));
                column += parts[i].Cells;
            }
            return (line.Append(tail).ToString(), zones);
        }

        for (var max = 24; max >= 6; max -= 2)
        {
            var parts = tabs.Select(t => Part(t, max)).ToList();
            if (DashboardCells + parts.Sum(p => p.Cells) <= width) return Build(parts, 0, "", "");
        }

        // Trop d'onglets : une fenêtre autour de la courante, avec « ‹ » / « › » pour ce qui est caché ; l'onglet du tableau de bord reste en tête.
        var small = tabs.Select(t => Part(t, 6)).ToList();
        var index = Math.Max(0, tabs.FindIndex(t => t.IsCurrent));
        int low = index, high = index, used = DashboardCells + small[index].Cells + 2; // 2 colonnes réservées aux repères
        while (true)
        {
            var grew = false;
            if (high + 1 < small.Count && used + small[high + 1].Cells <= width)
            {
                used += small[++high].Cells;
                grew = true;
            }
            if (low > 0 && used + small[low - 1].Cells <= width)
            {
                used += small[--low].Cells;
                grew = true;
            }
            if (!grew) break;
        }
        return Build(small.GetRange(low, high - low + 1), low, low > 0 ? $"\u001b[{Grey}m‹{Reset}" : "", high < small.Count - 1 ? $"\u001b[{Grey}m›{Reset}" : "");
    }

    private static string StripSgr(string text) => Regex.Replace(text, "\u001b\\[[0-9;]*m", "");

    // ---- Ligne 2 : session courante ----

    private sealed class Segment(string key, string text, int cells, string? shortText = null, int shortCells = 0, string? raw = null,
        IReadOnlyList<(string Text, int Cells)>? alternatives = null)
    {
        /// <summary>Versions de plus en plus courtes, utilisées l'une après l'autre quand la largeur manque (étape « :short »).</summary>
        internal Queue<(string Text, int Cells)> Alternatives { get; } =
            new(alternatives ?? (shortText is null ? [] : [(shortText, shortCells)]));

        /// <summary>Texte brut de l'action attendue, pour pouvoir le tronquer.</summary>
        internal string? Raw { get; } = raw;
        internal string Key { get; } = key;
        internal string Text { get; set; } = text;
        internal int Cells { get; set; } = cells;
        internal bool Dropped { get; set; }
    }

    // Ordre de suppression quand la largeur manque : forfait 7 j, forfait 5 h, agents, modèle, puis le rappel est raccourci, le contexte perd ses tokens,
    // l'action attendue est tronquée ; le rappel puis le contexte disparaissent en dernier.
    private static readonly string[] Steps =
        ["limit7", "limit5", "usagehint", "agents", "model", "hint:short", "hint:short", "context:short", "needs:trunc", "hint", "context"];

    private static string DetailLine(AttachPanelInfo info, HostedSession? session, SessionView? view, string target, int width, DateTimeOffset now,
        bool usageRefused = false)
    {
        var segments = new List<Segment>();

        if (Clean(view?.Needs) is { Length: > 0 } needs)
        {
            var fit = Fit(needs, NeedsMaxCells);
            segments.Add(new Segment("needs", NeedsText(fit), 2 + Cells(fit), raw: needs));
        }

        if (ModelName(view?.Model) is { Length: > 0 } model) segments.Add(new Segment("model", model, Cells(model)));

        if (view is not null) segments.Add(ContextSegment(view));

        if (view is { AgentsTotal: > 0 })
        {
            var total = view.AgentsTotal.ToString(CultureInfo.InvariantCulture);
            var active = view.AgentsActive.ToString(CultureInfo.InvariantCulture);
            var color = view.AgentsActive > 0 ? "36" : Grey;
            segments.Add(new Segment("agents", $"\u001b[{Grey}magents{Reset} \u001b[{color}m{active}{Reset}\u001b[{Grey}m/{total}{Reset}",
                "agents ".Length + active.Length + 1 + total.Length));
        }

        AddLimit(segments, "limit5", "5 h", info.Limits?.FiveHour, now);
        AddLimit(segments, "limit7", "7 j", info.Limits?.SevenDay, now);

        if (usageRefused) // mode usage voulu mais terminal trop bas : indication brève
        {
            const string refused = "u : fenêtre trop basse";
            segments.Add(new Segment("usagehint", $"\u001b[33m{refused}{Reset}", Cells(refused)));
        }

        // Rappel explicite : Ctrl+b est un préfixe, la commande vient ensuite. Versions plus courtes quand la largeur manque.
        const string hint = "Ctrl+b puis : 0 tableau · n/p · d quitter · u usage · s masquer · m souris", hintMedium = "Ctrl+b puis : 0 tableau · n/p · d quitter",
            hintShort = "Ctrl+b d : quitter";
        segments.Add(new Segment("hint", $"\u001b[{Grey}m{hint}{Reset}", Cells(hint), alternatives:
            [($"\u001b[{Grey}m{hintMedium}{Reset}", Cells(hintMedium)), ($"\u001b[{Grey}m{hintShort}{Reset}", Cells(hintShort))]));

        // Ordre d'affichage = ordre de création : action attendue, modèle, contexte, agents, forfait 5 h, 7 j, rappel. Le nom de la session n'y est plus : l'onglet courant le montre.
        foreach (var step in Steps)
        {
            if (Total(segments) <= width) break;
            Apply(segments, step, width);
        }

        var line = new StringBuilder(" ");
        var first = true;
        foreach (var segment in segments.Where(s => !s.Dropped))
        {
            if (!first) line.Append($" \u001b[{Grey}m·{Reset} ");
            line.Append(segment.Text);
            first = false;
        }
        return line.ToString();
    }

    private static int Total(List<Segment> segments)
    {
        var shown = segments.Where(s => !s.Dropped).ToList();
        return 1 + shown.Sum(s => s.Cells) + Math.Max(0, shown.Count - 1) * 3; // espace de tête, séparateurs « · »
    }

    private static void Apply(List<Segment> segments, string step, int width)
    {
        var parts = step.Split(':');
        var segment = segments.FirstOrDefault(s => s.Key == parts[0] && !s.Dropped);
        if (segment is null) return;
        if (parts.Length == 1)
        {
            segment.Dropped = true;
        }
        else if (parts[1] == "short")
        {
            if (!segment.Alternatives.TryDequeue(out var shorter)) return;
            (segment.Text, segment.Cells) = shorter;
        }
        else // tronquer l'action attendue pour qu'elle tienne, sans descendre sous 12 colonnes
        {
            var excess = Total(segments) - width;
            var keep = Math.Max(12, segment.Cells - 2 - excess);
            if (keep >= segment.Cells - 2) return;
            var fit = Fit(segment.Raw ?? "", keep);
            segment.Text = NeedsText(fit);
            segment.Cells = 2 + Cells(fit);
        }
    }

    private static string NeedsText(string text) => $"\u001b[1;33m◆ {text}{Reset}";

    private static Segment ContextSegment(SessionView view)
    {
        if (view.ContextTokens <= 0 || view.ContextMax <= 0)
        {
            var empty = $"\u001b[{Grey}m{new string('░', BarCells)} -{Reset}";
            return new Segment("context", empty, BarCells + 2);
        }
        var pct = view.ContextPercent;
        var filled = Math.Clamp((int)Math.Round(pct / 100d * BarCells), 0, BarCells);
        var bar = $"\u001b[{SgrColor(Fmt.PercentColor(pct))}m{new string('█', filled)}\u001b[{Grey}m{new string('░', BarCells - filled)}{Reset}";
        var percent = $"{Math.Round(pct).ToString("0", CultureInfo.InvariantCulture)} %";
        var tokens = $"{Tokens(view.ContextTokens)}/{Tokens(view.ContextMax)}";
        return new Segment("context", $"{bar} {percent} {tokens}", BarCells + 1 + percent.Length + 1 + tokens.Length,
            $"{bar} {percent}", BarCells + 1 + percent.Length);
    }

    private static void AddLimit(List<Segment> segments, string key, string label, RateWindow? window, DateTimeOffset now)
    {
        if (window is null || window.ResetsAt is { } reset && reset <= now) return; // fenêtre échue : la valeur enregistrée est périmée
        var percent = $"{Math.Round(window.UsedPercentage).ToString("0", CultureInfo.InvariantCulture)} %";
        segments.Add(new Segment(key, $"\u001b[{Grey}m{label}{Reset} \u001b[{SgrColor(Fmt.PercentColor(window.UsedPercentage))}m{percent}{Reset}",
            label.Length + 1 + percent.Length));
    }

    private static string SgrColor(string spectre) => spectre switch { "red" => "31", "yellow" => "33", _ => "32" };

    // « 1,0M » devient « 1M » ; « 340k » reste tel quel.
    private static string Tokens(long n) => Fmt.TokensShort(n).Replace(",0M", "M").Replace(",0k", "k");

    // « claude-opus-4-5-20251101 » devient « opus-4-5 ».
    private static string ModelName(string? model) =>
        string.IsNullOrWhiteSpace(model) ? "" : Regex.Replace(Clean(model).Replace("claude-", ""), @"-\d{8}$", "");

    // ---- Texte et largeur ----

    /// <summary>Texte sur une ligne, sans caractères de contrôle (un nom de session peut venir d'une transcription).</summary>
    private static string Clean(string? text) => Fmt.Truncate(text, int.MaxValue);

    /// <summary>Largeur en colonnes du terminal : 2 pour les caractères larges (CJK, émojis), 0 pour les accents combinés.</summary>
    public static int Cells(string text)
    {
        var cells = 0;
        foreach (var rune in text.EnumerateRunes()) cells += RuneCells(rune);
        return cells;
    }

    private static int RuneCells(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format) return 0;
        var v = rune.Value;
        return v is (>= 0x1100 and <= 0x115F) or (>= 0x2E80 and <= 0xA4CF) or (>= 0xAC00 and <= 0xD7A3) or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE30 and <= 0xFE6F) or (>= 0xFF00 and <= 0xFF60) or (>= 0xFFE0 and <= 0xFFE6) or (>= 0x1F300 and <= 0x1FAFF) or (>= 0x20000 and <= 0x3FFFD)
            ? 2
            : 1;
    }

    /// <summary>Tronque à <paramref name="max"/> colonnes au plus, avec « … ».</summary>
    public static string Fit(string text, int max)
    {
        if (Cells(text) <= max) return text;
        var kept = new StringBuilder();
        var cells = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var w = RuneCells(rune);
            if (cells + w > max - 1) break;
            kept.Append(rune.ToString());
            cells += w;
        }
        return max <= 0 ? "" : kept + "…";
    }
}
