using Semaphore.Core.Sessions;
using Semaphore.Core.Transcripts;
using Semaphore.Core.Usage;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Semaphore.Cli.Rendering;

/// <summary>Rendus détaillés : <c>sem show</c>, <c>sem agents</c>, <c>sem usage</c>.</summary>
public sealed class DetailRenderer
{
    private readonly TranscriptCache _cache;
    private readonly SubagentReader _subagents;

    public DetailRenderer(TranscriptCache cache, SubagentReader subagents)
    {
        _cache = cache;
        _subagents = subagents;
    }

    public IRenderable Show(SessionView s, bool all, int turnsShown = 12)
    {
        var rows = new List<IRenderable>();

        var info = new Grid().AddColumn().AddColumn();
        info.AddRow("[grey]Session[/]", $"[bold]{Fmt.Safe(s.Name)}[/]  [grey]{s.Id}  {s.SessionId}[/]");
        info.AddRow("[grey]Dossier[/]", Fmt.Safe(s.Cwd));
        info.AddRow("[grey]État[/]", $"{Fmt.State(s.State)}   {Fmt.Place(s)}");
        info.AddRow("[grey]Modèle[/]", Fmt.Safe(s.Model ?? "?"));
        info.AddRow("[grey]Contexte[/]", $"{Fmt.Context(s, 30)}   {Fmt.Tokens(s.ContextTokens)} / {Fmt.Tokens(s.ContextMax)}");
        info.AddRow("[grey]Tokens[/]",
            $"entrée {Fmt.Tokens(s.Tokens.Input)} · sortie {Fmt.Tokens(s.Tokens.Output)} · " +
            $"cache lu {Fmt.Tokens(s.Tokens.CacheRead)} · cache créé {Fmt.Tokens(s.Tokens.CacheCreation)}");
        // Informations du démon (sessions bg) : action attendue, activité en cours, dernier résultat.
        if (s.State == Core.Sessions.SessionState.WaitingInput && s.Needs != null)
            info.AddRow("[yellow]Attend[/]", $"[yellow]{Fmt.Safe(s.Needs)}[/]");
        if (s.AttentionSummary is { } attention)
            info.AddRow("[yellow]Attend[/]", $"[yellow]{Fmt.Safe(attention, 400)}[/]" + (s.Choice is { IsSupported: false } ? " [grey](à répondre dans la session)[/]" : ""));
        if (s.Artifacts.Count > 0)
            info.AddRow("[grey]Artefacts[/]", string.Join("  ", s.Artifacts.Select(a => $"[cyan]◆[/] {Fmt.Safe(a.Label, 40)}")) + "  [grey](o pour ouvrir)[/]");
        if (s.Detail != null && s.Detail != s.Result)
            info.AddRow("[grey]Activité[/]", Fmt.Safe(s.Detail));
        if (s.Result != null && s.State != Core.Sessions.SessionState.Running)
            info.AddRow("[grey]Résultat[/]", Fmt.Safe(s.Result));
        rows.Add(new Panel(info).Header(" Session ").BorderColor(Color.Grey));

        TranscriptState? state = null;
        if (s.TranscriptPath != null)
        {
            try { state = _cache.Get(s.TranscriptPath); }
            catch (Exception ex) when (ex is IOException or Core.SemException) { }
        }

        if (state is null)
        {
            rows.Add(new Markup("[grey]Transcription introuvable : pas de questions ni de tokens par tour.[/]"));
        }
        else
        {
            var turns = state.QuestionTurns.ToList();
            var shown = all ? turns : turns.TakeLast(turnsShown).ToList();

            var questions = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
            questions.AddColumn("#").AddColumn("heure").AddColumn("question");
            var offset = turns.Count - shown.Count;
            for (var i = 0; i < shown.Count; i++)
                questions.AddRow(
                    (offset + i + 1).ToString(),
                    shown[i].At?.ToLocalTime().ToString("dd/MM HH:mm") ?? "-",
                    Fmt.Safe(shown[i].Question, 100));
            rows.Add(new Rule($"[bold]Questions ({turns.Count})[/]") { Justification = Justify.Left });
            rows.Add(turns.Count == 0 ? new Markup("[grey]Aucune question.[/]") : questions);

            rows.Add(new Rule($"[bold]Tokens par tour[/] [grey](entrée + sortie + cache créé)[/]") { Justification = Justify.Left });
            var withTokens = shown.Where(t => t.Tokens.Fresh > 0).ToList();
            if (withTokens.Count > 0)
            {
                var chart = new BarChart().Width(78).WithMaxValue(withTokens.Max(t => t.Tokens.Fresh)).ShowValues(false);
                foreach (var t in withTokens)
                    chart.AddItem($"{Fmt.Safe(t.Question, 28)} {Fmt.Tokens(t.Tokens.Fresh)}", t.Tokens.Fresh, Color.Blue);
                rows.Add(chart);
            }
            else rows.Add(new Markup("[grey]Aucun tour mesuré.[/]"));
        }

        if (s.AgentsTotal > 0)
        {
            rows.Add(new Rule($"[bold]Agents ({s.AgentsActive} actifs / {s.AgentsTotal})[/]") { Justification = Justify.Left });
            rows.Add(AgentsTable(s, full: false));
        }
        return new Rows(rows);
    }

    public IRenderable Agents(SessionView s, bool full)
    {
        if (s.TranscriptPath is null) return new Markup("[grey]Transcription introuvable.[/]");
        var agents = _subagents.List(s.TranscriptPath);
        if (agents.Count == 0) return new Markup($"[grey]Aucun sous-agent pour {Fmt.Safe(s.Name)}.[/]");

        var rows = new List<IRenderable> { AgentsTable(s, full) };
        if (full)
        {
            foreach (var a in agents)
            {
                var body = new Grid().AddColumn().AddColumn();
                body.AddRow("[grey]Consigne[/]", Fmt.Safe(a.Prompt));
                body.AddRow("[grey]Rapport[/]", Fmt.Safe(a.Report));
                rows.Add(new Panel(body).Header($" {Fmt.Safe(a.Type ?? "agent")} · {Fmt.Safe(a.Description ?? a.AgentId)} ").BorderColor(Color.Grey));
            }
        }
        return new Rows(rows);
    }

    private IRenderable AgentsTable(SessionView s, bool full)
    {
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
        table.AddColumn("agent").AddColumn("état").AddColumn("modèle").AddColumn("outils");
        table.AddColumn(new TableColumn("tokens").RightAligned()).AddColumn(new TableColumn("durée").RightAligned());
        table.AddColumn("consigne / rapport");

        var promptWidth = full ? 60 : 36;
        foreach (var a in _subagents.List(s.TranscriptPath!))
        {
            var tools = string.Join(", ", a.Tools.OrderByDescending(t => t.Value).Take(4).Select(t => $"{t.Key} {t.Value}"));
            var summary = $"{Fmt.Safe(a.Prompt, promptWidth)}" +
                          (a.Finished && a.Report != null ? $"\n[grey]→ {Fmt.Safe(a.Report, promptWidth)}[/]" : "");
            table.AddRow(
                $"{Fmt.Safe(a.Type ?? "agent")}\n[grey]{Fmt.Safe(a.Description, 24)}[/]",
                a.Finished ? "[green]✓ terminé[/]" : "[cyan]● en cours[/]",
                Fmt.Safe(a.Model?.Replace("claude-", "") ?? "?"),
                Fmt.Safe(tools.Length == 0 ? "-" : tools, 40),
                Fmt.Tokens(a.Tokens.Fresh),
                Fmt.Duration(a.Duration),
                summary);
        }
        return table;
    }

    public static IRenderable Usage(UsageReport report)
    {
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
        table.AddColumn("période").AddColumn("modèle");
        table.AddColumn(new TableColumn("entrée").RightAligned()).AddColumn(new TableColumn("sortie").RightAligned());
        table.AddColumn(new TableColumn("cache créé").RightAligned()).AddColumn(new TableColumn("cache lu").RightAligned());

        foreach (var window in new[] { report.Last5Hours, report.Today, report.Last7Days })
        {
            var first = true;
            foreach (var (model, t) in window.ByModel)
            {
                table.AddRow(first ? $"[bold]{window.Label}[/]" : "", Fmt.Safe(model.Replace("claude-", "")),
                    Fmt.Tokens(t.Input), Fmt.Tokens(t.Output), Fmt.Tokens(t.CacheCreation), Fmt.Tokens(t.CacheRead));
                first = false;
            }
            var total = window.Total;
            table.AddRow(first ? $"[bold]{window.Label}[/]" : "", "[bold]total[/]",
                $"[bold]{Fmt.Tokens(total.Input)}[/]", $"[bold]{Fmt.Tokens(total.Output)}[/]",
                $"[bold]{Fmt.Tokens(total.CacheCreation)}[/]", $"[bold]{Fmt.Tokens(total.CacheRead)}[/]");
            table.AddEmptyRow();
        }
        return new Rows(
            new Markup($"[grey]Valeurs absolues d'après les transcriptions locales (pas d'API de quota). Mis à jour à {report.At:HH:mm}.[/]"),
            table);
    }

    /// <summary>Version courte (terminal étroit).</summary>
    public static string UsageLineCompact(UsageReport r) =>
        $"5h [bold]{Fmt.TokensShort(r.Last5Hours.Total.Fresh)}[/]  jour [bold]{Fmt.TokensShort(r.Today.Total.Fresh)}[/]  sem [bold]{Fmt.TokensShort(r.Last7Days.Total.Fresh)}[/]";

    /// <summary>Résumé d'une ligne pour l'en-tête du tableau de bord (tokens frais : hors relectures de cache).</summary>
    public static string UsageLine(UsageReport r) =>
        $"5 h : [bold]{Fmt.Tokens(r.Last5Hours.Total.Fresh)}[/]  jour : [bold]{Fmt.Tokens(r.Today.Total.Fresh)}[/]  semaine : [bold]{Fmt.Tokens(r.Last7Days.Total.Fresh)}[/]";
}
