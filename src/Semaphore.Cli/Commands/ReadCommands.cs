using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Semaphore.Cli.Rendering;
using Semaphore.Core.Sessions;
using Semaphore.Core.Usage;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Semaphore.Cli.Commands;

public class SessionArgSettings : CommandSettings
{
    [CommandArgument(0, "<session>")]
    [Description("Id court, préfixe de sessionId, nom de fenêtre ou partie du nom.")]
    public string Session { get; init; } = "";
}

public sealed class LsSettings : CommandSettings
{
    [CommandOption("--json")]
    [Description("Sortie JSON (pour scripts).")]
    public bool Json { get; init; }

    [CommandOption("--all")]
    [Description("Affiche aussi les sessions vides (hors tmux, inactives, 0 token).")]
    public bool All { get; init; }
}

public sealed class LsCommand : Command<LsSettings>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly SessionCatalog _catalog;

    public LsCommand(SessionCatalog catalog) => _catalog = catalog;

    public override int Execute(CommandContext context, LsSettings settings, CancellationToken cancellationToken)
    {
        var all = _catalog.Load();
        var sessions = SessionFilter.Visible(all, settings.All);
        if (settings.Json)
        {
            var dto = sessions.Select(s => new
            {
                s.Id, s.SessionId, s.Name, s.Cwd, s.Kind, state = s.State, s.Pid, s.Alive,
                inTmux = s.InTmux, tmuxTarget = s.TmuxTarget, s.Model,
                contextTokens = s.ContextTokens, contextMax = s.ContextMax, contextPercent = Math.Round(s.ContextPercent, 1),
                tokens = new { s.Tokens.Input, s.Tokens.Output, s.Tokens.CacheRead, s.Tokens.CacheCreation },
                agentsActive = s.AgentsActive, agentsTotal = s.AgentsTotal, s.LastQuestion, s.StartedAt, s.UpdatedAt,
                s.Needs, s.Detail, s.Result
            });
            Console.Out.WriteLine(JsonSerializer.Serialize(dto, JsonOptions));
            return 0;
        }

        var width = SessionTable.TerminalWidth();
        if (Console.IsOutputRedirected) AnsiConsole.Profile.Width = width; // sortie redirigée : pas de largeur de terminal
        AnsiConsole.Write(SessionTable.Build(sessions, width, showId: true, style: width >= SessionTable.RoomyMinWidth ? TableStyle.List : TableStyle.Compact));
        if (all.Count > sessions.Count)
            AnsiConsole.MarkupLine($"[grey]{all.Count - sessions.Count} session(s) vide(s) masquée(s) : --all pour les afficher.[/]");
        if (_catalog.Warning is { } warning) AnsiConsole.MarkupLine($"[yellow]⚠ {Fmt.Safe(warning)}[/]");
        return 0;
    }
}

public sealed class ShowSettings : SessionArgSettings
{
    [CommandOption("--all")]
    [Description("Toutes les questions (par défaut : les 12 dernières).")]
    public bool All { get; init; }
}

public sealed class ShowCommand : Command<ShowSettings>
{
    private readonly SessionCatalog _catalog;
    private readonly DetailRenderer _renderer;

    public ShowCommand(SessionCatalog catalog, DetailRenderer renderer)
    {
        _catalog = catalog;
        _renderer = renderer;
    }

    public override int Execute(CommandContext context, ShowSettings settings, CancellationToken cancellationToken)
    {
        AnsiConsole.Write(_renderer.Show(_catalog.FindDetailed(settings.Session), settings.All));
        return 0;
    }
}

public sealed class AgentsSettings : SessionArgSettings
{
    [CommandOption("--full")]
    [Description("Affiche aussi la consigne et le rapport de chaque sous-agent.")]
    public bool Full { get; init; }
}

public sealed class AgentsCommand : Command<AgentsSettings>
{
    private readonly SessionCatalog _catalog;
    private readonly DetailRenderer _renderer;

    public AgentsCommand(SessionCatalog catalog, DetailRenderer renderer)
    {
        _catalog = catalog;
        _renderer = renderer;
    }

    public override int Execute(CommandContext context, AgentsSettings settings, CancellationToken cancellationToken)
    {
        AnsiConsole.Write(_renderer.Agents(_catalog.FindDetailed(settings.Session, agentState: false), settings.Full));
        return 0;
    }
}

public sealed class UsageCommand : Command
{
    private readonly UsageIndex _usage;
    private readonly RateLimitStore _rates;

    public UsageCommand(UsageIndex usage, RateLimitStore rates)
    {
        _usage = usage;
        _rates = rates;
    }

    public override int Execute(CommandContext context, CancellationToken cancellationToken)
    {
        var report = AnsiConsole.Status().Start("Lecture des transcriptions…", _ => _usage.Compute());
        _usage.Flush();
        AnsiConsole.Write(DetailRenderer.Usage(report));
        // Forfait (heure de réinitialisation comprise), modèles et agents les plus utilisés sur 7 jours.
        AnsiConsole.Write(StatsPanel.Sections(StatsPanel.Build(report, _rates.Load(), DateTimeOffset.UtcNow, barWidth: 10, nameWidth: 22)));
        return 0;
    }
}
