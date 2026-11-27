using Semaphore.Core;
using Semaphore.Core.Usage;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Semaphore.Cli.Rendering;

/// <summary>Contenu des trois blocs du panneau de statistiques : forfait, modèles, agents (lignes en markup Spectre).</summary>
public sealed record StatsBlocks(IReadOnlyList<string> Plan, IReadOnlyList<string> Models, IReadOnlyList<string> Agents);

/// <summary>
/// Panneau de statistiques : usage du forfait (5 h / 7 jours, d'après la ligne d'état de Claude Code), modèles et agents les plus
/// utilisés sur 7 jours. Barres horizontales courtes, valeurs alignées.
/// </summary>
public static class StatsPanel
{
    /// <summary>Largeur extérieure du panneau placé à droite du tableau.</summary>
    public const int SideWidth = 48;

    /// <summary>Âge au-delà duquel la donnée du forfait est signalée comme ancienne.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    private const int TopModels = 4;
    private const int TopAgents = 5;

    public static StatsBlocks Build(UsageReport? usage, RateLimitSnapshot? plan, DateTimeOffset now, int barWidth = 8, int nameWidth = 16,
        int topModels = TopModels, int topAgents = TopAgents)
    {
        // Forfait : barre courte pour laisser la place à l'heure de réinitialisation.
        return new StatsBlocks(PlanLines(plan, now, PlanBarWidth), ModelLines(usage, barWidth, nameWidth, topModels), AgentLines(usage, barWidth, nameWidth, topAgents));
    }

    private const int PlanBarWidth = 5;

    // ---- forfait -----------------------------------------------------------------------------------------------------

    public static List<string> PlanLines(RateLimitSnapshot? plan, DateTimeOffset now, int barWidth = 8)
    {
        var lines = new List<string> { "[bold]Forfait[/]" };
        if (plan is null)
        {
            lines.Add("[grey]usage du forfait : non disponible[/]");
            lines.Add("[grey](sem statusline --install)[/]");
            return lines;
        }

        if (plan.FiveHour is { } five) lines.Add(PlanRow("5 h", five, now, barWidth, withDay: false));
        if (plan.SevenDay is { } seven) lines.Add(PlanRow("7 j", seven, now, barWidth, withDay: true));
        var age = plan.AgeAt(now);
        if (age > StaleAfter) lines.Add($"[grey]donnée de {Age(age)}[/]");
        return lines;
    }

    private static readonly string[] FrenchDays = ["dim.", "lun.", "mar.", "mer.", "jeu.", "ven.", "sam."];

    // « 5 h  34 %  ███░░  ↻ 18:40 (dans 1 h 12) » ; « réinitialisé » si l'heure de remise à zéro est passée.
    private static string PlanRow(string label, RateWindow w, DateTimeOffset now, int barWidth, bool withDay)
    {
        string reset;
        if (w.ResetsAt is not { } r) reset = "";
        else if (r <= now) reset = "  [grey]↻ réinitialisé[/]";
        else
        {
            var local = r.ToLocalTime();
            var at = withDay ? $"{FrenchDays[(int)local.DayOfWeek]} {local:HH:mm}" : local.ToString("HH:mm");
            reset = $"  [grey]↻[/] [bold]{at}[/] [grey](dans {Remaining(r - now)})[/]";
        }
        return $"[grey]{label}[/]  {w.UsedPercentage,3:0} %  {Fmt.Bar(w.UsedPercentage, barWidth)}{reset}";
    }

    /// <summary>Temps restant : « 45 min », « 1 h 12 », « 3 j ».</summary>
    public static string Remaining(TimeSpan span)
    {
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays} j";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours} h {span.Minutes:00}";
        return $"{Math.Max(1, (int)Math.Ceiling(span.TotalMinutes))} min";
    }

    private static string Age(TimeSpan age) => age.TotalHours >= 1 ? $"{(int)age.TotalHours} h {age.Minutes:00}" : $"{(int)age.TotalMinutes} min";

    // ---- modèles et agents -------------------------------------------------------------------------------------------

    public static List<string> ModelLines(UsageReport? usage, int barWidth = 8, int nameWidth = 16, int top = TopModels)
    {
        var shares = Shares(usage?.Last7Days.ByModel.Select(p => (p.Key.Replace("claude-", ""), p.Value.Fresh)), top);
        return Block("Modèles · 7 j", shares, barWidth, nameWidth, color: "blue");
    }

    public static List<string> AgentLines(UsageReport? usage, int barWidth = 8, int nameWidth = 16, int top = TopAgents)
    {
        var shares = Shares(usage?.AgentsLast7Days?.Select(p => (p.Key, p.Value.Fresh)), top);
        return Block("Agents · 7 j", shares, barWidth, nameWidth, color: "cyan");
    }

    /// <summary>Parts (en %) des meilleurs éléments ; le reste est regroupé en « autres ».</summary>
    public static List<(string Name, double Percent)> Shares(IEnumerable<(string Name, long Tokens)>? items, int top)
    {
        var list = (items ?? []).Where(i => i.Tokens > 0).OrderByDescending(i => i.Tokens).ToList();
        var total = list.Sum(i => i.Tokens);
        if (total <= 0) return [];

        var result = list.Take(top).Select(i => (i.Name, 100.0 * i.Tokens / total)).ToList();
        var others = list.Skip(top).Sum(i => i.Tokens);
        if (others > 0) result.Add(("autres", 100.0 * others / total));
        return result;
    }

    private static List<string> Block(string title, List<(string Name, double Percent)> shares, int barWidth, int nameWidth, string color)
    {
        var lines = new List<string> { $"[bold]{title}[/]" };
        if (shares.Count == 0)
        {
            lines.Add("[grey]aucune donnée[/]");
            return lines;
        }
        foreach (var (name, percent) in shares)
        {
            var label = Fmt.Truncate(name, nameWidth).PadRight(nameWidth);
            var filled = Math.Clamp((int)Math.Round(percent / 100.0 * barWidth), 0, barWidth);
            var bar = $"[{color}]{new string('█', filled)}[/][grey]{new string('░', barWidth - filled)}[/]";
            lines.Add($"{Markup.Escape(label)} {bar} {percent,3:0} %");
        }
        return lines;
    }

    // ---- composition -------------------------------------------------------------------------------------------------

    /// <summary>Panneau vertical (à droite du tableau) : les trois blocs l'un sous l'autre. Renvoie aussi sa hauteur en lignes.</summary>
    public static (IRenderable Panel, int Lines) Side(StatsBlocks blocks)
    {
        var lines = new List<IRenderable>();
        void AddBlock(IReadOnlyList<string> block, bool first)
        {
            if (!first) lines.Add(new Markup(" "));
            lines.AddRange(block.Select(l => (IRenderable)new Markup(l)));
        }
        AddBlock(blocks.Plan, true);
        AddBlock(blocks.Models, false);
        AddBlock(blocks.Agents, false);

        var panel = new Panel(new Rows(lines)).Header(" Statistiques ").RoundedBorder().BorderColor(Color.Grey);
        return (panel, lines.Count + 2);
    }

    /// <summary>Panneau horizontal (sous le tableau) : les trois blocs côte à côte. Renvoie aussi sa hauteur en lignes.</summary>
    public static (IRenderable Panel, int Lines) Stacked(StatsBlocks blocks)
    {
        // Colonnes sans retour à la ligne (largeur du contenu) : la hauteur du panneau reste celle calculée.
        var grid = new Grid()
            .AddColumn(new GridColumn().NoWrap().PadRight(2))
            .AddColumn(new GridColumn().NoWrap().PadRight(2))
            .AddColumn(new GridColumn().NoWrap().PadRight(0));
        grid.AddRow(Join(blocks.Plan), Join(blocks.Models), Join(blocks.Agents));
        var height = new[] { blocks.Plan.Count, blocks.Models.Count, blocks.Agents.Count }.Max();
        var panel = new Panel(grid).Header(" Statistiques ").RoundedBorder().BorderColor(Color.Grey).Expand();
        return (panel, height + 2);

        static IRenderable Join(IReadOnlyList<string> block) => new Markup(string.Join('\n', block));
    }

    /// <summary>Les trois blocs en sections successives (pour <c>sem usage</c>).</summary>
    public static IRenderable Sections(StatsBlocks blocks)
    {
        var rows = new List<IRenderable>();
        foreach (var block in new[] { blocks.Plan, blocks.Models, blocks.Agents })
        {
            rows.Add(new Markup(" "));
            rows.AddRange(block.Select(l => (IRenderable)new Markup(l)));
        }
        return new Rows(rows);
    }
}
