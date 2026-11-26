using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Sessions;
using Semaphore.Core.Usage;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Rendering;

namespace Semaphore.Cli.Dashboard;

/// <summary>Tableau de bord interactif (commande par défaut <c>sem</c>).</summary>
public sealed class DashboardCommand : Command
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan UsageRefreshEvery = TimeSpan.FromSeconds(20);

    private enum Key { None, Quit, Go, New, Detail, Compact, Clear, Agents, Send }

    private readonly SessionCatalog _catalog;
    private readonly SessionActions _actions;
    private readonly UsageIndex _usage;
    private readonly DetailRenderer _renderer;
    private readonly SemOptions _options;
    private readonly ClaudePaths _paths;
    private readonly TimeProvider _time;

    private IReadOnlyList<SessionView> _sessions = [];
    private UsageReport? _usageReport;
    private DateTimeOffset _usageAt = DateTimeOffset.MinValue;
    private string? _selectedId;

    public DashboardCommand(
        SessionCatalog catalog, SessionActions actions, UsageIndex usage, DetailRenderer renderer,
        SemOptions options, ClaudePaths paths, TimeProvider time)
    {
        _catalog = catalog;
        _actions = actions;
        _usage = usage;
        _renderer = renderer;
        _options = options;
        _paths = paths;
        _time = time;
    }

    public override int Execute(CommandContext context, CancellationToken cancellationToken)
    {
        if (!AnsiConsole.Profile.Capabilities.Interactive || Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            AnsiConsole.MarkupLine("[yellow]Terminal non interactif : affichage statique (voir « sem ls »).[/]");
            AnsiConsole.Write(SessionTable.Build(_catalog.Load()));
            return 0;
        }

        AnsiConsole.Status().Start("Lecture des sessions…", _ => Reload(force: true));
        Console.CursorVisible = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                AnsiConsole.Clear();
                var key = RunLive(cancellationToken);
                Console.CursorVisible = true;
                if (key == Key.Quit) break;
                HandleAction(key);
                Console.CursorVisible = false;
            }
        }
        finally
        {
            Console.CursorVisible = true;
        }
        return 0;
    }

    // ---- boucle Live ---------------------------------------------------------------------------------------------

    private Key RunLive(CancellationToken ct)
    {
        var result = Key.None;
        AnsiConsole.Live(Render()).AutoClear(false).Start(live =>
        {
            var nextRefresh = _time.GetUtcNow() + RefreshEvery;
            while (result == Key.None && !ct.IsCancellationRequested)
            {
                if (Console.KeyAvailable)
                {
                    result = OnKey(Console.ReadKey(intercept: true));
                    live.UpdateTarget(Render());
                    live.Refresh();
                    continue;
                }
                if (_time.GetUtcNow() >= nextRefresh)
                {
                    Reload(force: false);
                    live.UpdateTarget(Render());
                    live.Refresh();
                    nextRefresh = _time.GetUtcNow() + RefreshEvery;
                }
                Thread.Sleep(40);
            }
        });
        return result;
    }

    private void Reload(bool force)
    {
        _sessions = _catalog.Load();
        if (_selectedId == null || _sessions.All(s => s.Id != _selectedId)) _selectedId = _sessions.FirstOrDefault()?.Id;

        var now = _time.GetUtcNow();
        if (force || now - _usageAt >= UsageRefreshEvery)
        {
            _usageReport = _usage.Compute();
            _usageAt = now;
        }
    }

    private Key OnKey(ConsoleKeyInfo info)
    {
        var index = _sessions.ToList().FindIndex(s => s.Id == _selectedId);
        switch (info.Key)
        {
            case ConsoleKey.UpArrow when _sessions.Count > 0:
                _selectedId = _sessions[(Math.Max(index, 0) + _sessions.Count - 1) % _sessions.Count].Id;
                return Key.None;
            case ConsoleKey.DownArrow when _sessions.Count > 0:
                _selectedId = _sessions[(index + 1) % _sessions.Count].Id;
                return Key.None;
            case ConsoleKey.Enter: return Key.Go;
            case ConsoleKey.Escape: return Key.Quit;
        }
        return char.ToLowerInvariant(info.KeyChar) switch
        {
            'q' => Key.Quit,
            'n' => Key.New,
            'v' => Key.Detail,
            'c' => Key.Compact,
            'x' => Key.Clear,
            'a' => Key.Agents,
            's' => Key.Send,
            _ => Key.None
        };
    }

    // ---- rendu ---------------------------------------------------------------------------------------------------

    private IRenderable Render()
    {
        var width = Math.Max(60, Console.WindowWidth);
        var questionWidth = Math.Clamp(width - 100, 16, 70);

        var header = new Markup(
            $"[bold]Sémaphore[/]  [grey]{_time.GetLocalNow():HH:mm}[/]   " +
            (_usageReport is null ? "[grey]usage : -[/]" : DetailRenderer.UsageLine(_usageReport)) +
            "  [grey](tokens hors cache lu)[/]");

        var lines = new List<IRenderable>
        {
            header,
            SessionTable.Build(_sessions, _selectedId, questionWidth)
        };

        foreach (var waiting in _sessions.Where(s => s.State == SessionState.WaitingInput))
            lines.Add(new Markup($"[yellow]◆ {Fmt.Safe(waiting.Name)} attend une réponse[/]  [grey]({waiting.Id}, touche s pour répondre)[/]"));
        if (_catalog.Warning is { } warning) lines.Add(new Markup($"[yellow]⚠ {Fmt.Safe(warning)}[/]"));

        lines.Add(new Markup("[grey]↑↓ choisir  ⏎ basculer  n nouvelle  v détail  c /compact  x /clear  a agents  s envoyer  q quitter[/]"));
        return new Rows(lines);
    }

    // ---- actions hors Live -----------------------------------------------------------------------------------------

    private SessionView? Selected() => _sessions.FirstOrDefault(s => s.Id == _selectedId);

    private void HandleAction(Key key)
    {
        try
        {
            var session = Selected();
            if (key != Key.New && session is null)
            {
                Pause("[yellow]Aucune session sélectionnée.[/]");
                return;
            }

            switch (key)
            {
                case Key.Go:
                    _actions.Go(session!);
                    break;
                case Key.New:
                    NewSession();
                    break;
                case Key.Detail:
                    AnsiConsole.Clear();
                    AnsiConsole.Write(_renderer.Show(session!, all: false));
                    Pause();
                    break;
                case Key.Agents:
                    AnsiConsole.Clear();
                    AnsiConsole.Write(_renderer.Agents(session!, full: true));
                    Pause();
                    break;
                case Key.Send:
                    Prompt(session!, "Message à envoyer", text => _actions.Send(session!, text));
                    break;
                case Key.Compact:
                    var instructions = AnsiConsole.Prompt(
                        new TextPrompt<string>($"/compact [bold]{Markup.Escape(session!.Name)}[/] : instructions (vide = aucune)").AllowEmpty());
                    _actions.Compact(session, instructions);
                    AnsiConsole.MarkupLine("[green]✓[/] /compact envoyé.");
                    Thread.Sleep(600);
                    break;
                case Key.Clear:
                    if (AnsiConsole.Confirm($"Effacer le contexte de [bold]{Markup.Escape(session!.Name)}[/] (/clear) ?", defaultValue: false))
                    {
                        _actions.Clear(session);
                        AnsiConsole.MarkupLine("[green]✓[/] /clear envoyé.");
                        Thread.Sleep(600);
                    }
                    break;
            }
        }
        catch (SemException ex)
        {
            Pause($"[red]✗ {Fmt.Safe(ex.Message)}[/]");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Pause($"[red]✗ {Fmt.Safe(ex.Message)}[/]");
        }
        Reload(force: false);
    }

    private void Prompt(SessionView session, string label, Action<string> send)
    {
        var text = AnsiConsole.Prompt(new TextPrompt<string>($"{label} → [bold]{Markup.Escape(session.Name)}[/] (vide = annuler)").AllowEmpty());
        if (string.IsNullOrWhiteSpace(text)) return;
        send(text);
        AnsiConsole.MarkupLine("[green]✓[/] Envoyé.");
        Thread.Sleep(600);
    }

    private void NewSession()
    {
        const string cancel = "(annuler)";
        const string other = "(autre chemin…)";
        const string none = "(défaut)";

        AnsiConsole.Clear();
        AnsiConsole.Write(new Rule("[bold]Nouvelle session[/]") { Justification = Justify.Left });

        var projects = Directory.Exists(_options.ProjectsRoot)
            ? Directory.EnumerateDirectories(_options.ProjectsRoot).Select(Path.GetFileName).Where(n => n != null && !n.StartsWith('.')).Order().ToList()
            : [];
        var project = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("Projet").PageSize(12).EnableSearch().AddChoices([cancel, other, .. projects!]));
        if (project == cancel) return;
        if (project == other) project = AnsiConsole.Ask<string>("Chemin du dossier :");

        var dir = _actions.ResolveProjectDirectory(project);
        var name = AnsiConsole.Prompt(new TextPrompt<string>("Nom (vide = automatique)").AllowEmpty());
        var model = Choose("Modèle", [none, "opus", "sonnet", "haiku"], none);
        var effort = Choose("Effort", [none, .. SessionActions.Efforts], none);
        var agents = AgentDefinitions.List(_paths, dir);
        var agent = agents.Count == 0 ? null : Choose("Agent", [none, .. agents], none);
        var permission = Choose("Autorisations", [none, .. SessionActions.PermissionModes], none);
        var worktree = AnsiConsole.Prompt(new TextPrompt<string>("Worktree (vide = aucun)").AllowEmpty());
        var message = AnsiConsole.Prompt(new TextPrompt<string>("Message initial (vide = aucun)").AllowEmpty());
        var go = AnsiConsole.Confirm("Basculer sur la nouvelle session ?", defaultValue: true);

        var target = _actions.CreateSession(new NewSessionRequest
        {
            Project = dir, Name = Nullable(name), Message = Nullable(message), Model = model, Effort = effort,
            Agent = agent, PermissionMode = permission, Worktree = Nullable(worktree)
        });
        AnsiConsole.MarkupLine($"[green]✓[/] Session lancée dans [blue]{Markup.Escape(target)}[/].");
        if (go) _actions.GoToWindow(target);
        else Thread.Sleep(800);

        string? Choose(string title, IEnumerable<string> choices, string defaultLabel)
        {
            var picked = AnsiConsole.Prompt(new SelectionPrompt<string>().Title(title).AddChoices(choices));
            return picked == defaultLabel ? null : picked;
        }
    }

    private static string? Nullable(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static void Pause(string? message = null)
    {
        if (message != null) AnsiConsole.MarkupLine(message);
        AnsiConsole.MarkupLine("[grey]Appuie sur une touche pour revenir…[/]");
        Console.ReadKey(intercept: true);
    }
}
