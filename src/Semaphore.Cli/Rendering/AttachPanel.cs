using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Semaphore.Core;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Usage;

namespace Semaphore.Cli.Rendering;

/// <summary>
/// Panneau d'attache (backend natif) : deux lignes en bas du terminal.
/// Ligne 1 : onglets numérotés des sessions du groupe (même ordre que <c>Ctrl+b n</c>/<c>p</c>/<c>1</c>…<c>9</c>), la courante en évidence (couleurs de la barre tmux),
/// avec une pastille d'état. Ligne 2 : la session courante (action attendue, nom, modèle, contexte, agents, forfait 5 h et 7 j, rappel des raccourcis),
/// dont les éléments disparaissent par priorité quand la largeur manque. Le rendu est du texte avec séquences SGR, sans retour à la ligne ni positionnement.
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

    /// <param name="views">Vues des sessions hébergées dans les fenêtres données (<see cref="SessionCatalog.LoadForTargets"/>) ; fonction paresseuse : le catalogue
    /// dépend du backend qui contient ce panneau.</param>
    public AttachPanel(Func<IReadOnlyCollection<string>, IReadOnlyList<SessionView>> views, RateLimitStore rates, PreferencesStore preferences, TimeProvider time)
    {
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

    public AttachPanelInfo Collect(IReadOnlyList<HostedSession> sessions, string target, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var shown = AttachNavigation.Tabs(sessions, target).Select(s => s.Target).ToList(); // seules les sessions des onglets sont lues
        var views = shown.Count == 0 ? [] : _views(shown);
        return new AttachPanelInfo(sessions, views, _rates.Load());
    }

    public IReadOnlyList<string> Render(AttachPanelInfo info, string target, int columns) => Compose(info, target, columns, _time.GetUtcNow());

    /// <summary>Les deux lignes du panneau pour un terminal de <paramref name="columns"/> colonnes (chaque ligne occupe au plus <c>columns − 1</c> colonnes).</summary>
    public static IReadOnlyList<string> Compose(AttachPanelInfo info, string target, int columns, DateTimeOffset now)
    {
        var width = Math.Max(1, columns - 1);
        var tabs = AttachNavigation.Tabs(info.Sessions, target);
        var current = info.Sessions.FirstOrDefault(s => s.Target == target || s.Id == target);
        var currentView = current is null
            ? info.Views.FirstOrDefault(v => v.TmuxTarget == target || v.TmuxPaneId == target)
            : ViewOf(info.Views, current);
        return [TabsLine(tabs, info.Views, current, width), DetailLine(info, current, currentView, target, width, now)];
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

    private static string TabsLine(IReadOnlyList<HostedSession> sessions, IReadOnlyList<SessionView> views, HostedSession? current, int width)
    {
        if (sessions.Count == 0) return "";
        var tabs = sessions.Select((s, i) => MakeTab(i + 1, s, views, current is not null && s.Id == current.Id)).ToList();

        for (var max = 24; max >= 6; max -= 2)
        {
            var parts = tabs.Select(t => Part(t, max)).ToList();
            if (parts.Sum(p => p.Cells) <= width) return string.Concat(parts.Select(p => p.Text));
        }

        // Trop d'onglets : une fenêtre autour de la courante, avec « ‹ » / « › » pour ce qui est caché.
        var small = tabs.Select(t => Part(t, 6)).ToList();
        var index = Math.Max(0, tabs.FindIndex(t => t.IsCurrent));
        int low = index, high = index, used = small[index].Cells + 2; // 2 colonnes réservées aux repères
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
        var line = new StringBuilder();
        line.Append(low > 0 ? $"\u001b[{Grey}m‹{Reset}" : " ");
        for (var i = low; i <= high; i++) line.Append(small[i].Text);
        line.Append(high < small.Count - 1 ? $"\u001b[{Grey}m›{Reset}" : "");
        return line.ToString();
    }

    // ---- Ligne 2 : session courante ----

    private sealed class Segment(string key, string text, int cells, string? shortText = null, int shortCells = 0, string? raw = null)
    {
        /// <summary>Texte brut de l'action attendue, pour pouvoir le tronquer.</summary>
        internal string? Raw { get; } = raw;
        internal string Key { get; } = key;
        internal string Text { get; set; } = text;
        internal int Cells { get; set; } = cells;
        internal string? ShortText { get; } = shortText;
        internal int ShortCells { get; } = shortCells;
        internal bool Dropped { get; set; }
    }

    // Ordre de suppression quand la largeur manque : forfait 7 j, forfait 5 h, agents, modèle, nom, puis le rappel est raccourci, le contexte perd ses tokens,
    // l'action attendue est tronquée ; le rappel puis le contexte disparaissent en dernier.
    private static readonly string[] Steps =
        ["limit7", "limit5", "agents", "model", "name", "hint:short", "context:short", "needs:trunc", "hint", "context"];

    private static string DetailLine(AttachPanelInfo info, HostedSession? session, SessionView? view, string target, int width, DateTimeOffset now)
    {
        var segments = new List<Segment>();

        if (Clean(view?.Needs) is { Length: > 0 } needs)
        {
            var fit = Fit(needs, NeedsMaxCells);
            segments.Add(new Segment("needs", NeedsText(fit), 2 + Cells(fit), raw: needs));
        }

        var name = session is null ? Clean(view?.Name ?? target) : NameOf(session, view);
        segments.Add(new Segment("name", $"\u001b[1m{name}{Reset}", Cells(name)));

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

        const string hint = "Ctrl+b 0 tableau · n/p · d quitter", hintShort = "^b 0 · n/p · d";
        segments.Add(new Segment("hint", $"\u001b[{Grey}m{hint}{Reset}", Cells(hint), $"\u001b[{Grey}m{hintShort}{Reset}", Cells(hintShort)));

        // Ordre d'affichage = ordre de création : action attendue, nom, modèle, contexte, agents, forfait 5 h, 7 j, rappel.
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
            if (segment.ShortText is null) return;
            segment.Text = segment.ShortText;
            segment.Cells = segment.ShortCells;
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
