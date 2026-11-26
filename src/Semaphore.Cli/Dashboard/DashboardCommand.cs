using Semaphore.Cli.Commands;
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

    private enum Key { None, Quit, Go, New, Detail, Compact, Clear, Agents, Send, Close }

    private readonly SessionCatalog _catalog;
    private readonly SessionActions _actions;
    private readonly UsageIndex _usage;
    private readonly DetailRenderer _renderer;
    private readonly SemOptions _options;
    private readonly ClaudePaths _paths;
    private readonly TimeProvider _time;

    // Instantané partagé entre la tâche de rafraîchissement (écriture) et l'interface (lecture), protégé par _lock.
    private readonly object _lock = new();
    private IReadOnlyList<SessionView> _sessions = [];
    private UsageReport? _usageReport;
    private string? _refreshError;
    private int _version;
    private DateTimeOffset _usageAt = DateTimeOffset.MinValue;
    private string? _selectedId;
    private bool _showAll;   // afficher aussi les sessions vides (touche h)
    private int _scrollTop;  // premier index visible (défilement qui suit la sélection)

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
            AnsiConsole.Profile.Width = 160;
            AnsiConsole.Write(SessionTable.Build(SessionFilter.Visible(_catalog.Load(), showAll: false), 160, showId: true));
            return 0;
        }

        AnsiConsole.Status().Start("Lecture des sessions…", _ => Reload(force: true));
        // Un échec du premier chargement n'empêche pas d'ouvrir le tableau : l'erreur est affichée.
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
            _usage.Flush();
        }
        return 0;
    }

    // ---- boucle Live ---------------------------------------------------------------------------------------------

    private Key RunLive(CancellationToken ct)
    {
        var result = Key.None;
        // Le rafraîchissement (ps, tmux, claude agents, transcriptions) tourne en tâche de fond : l'interface reste réactive.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var refresher = Task.Run(() => RefreshLoop(stop.Token), CancellationToken.None);
        try
        {
            AnsiConsole.Live(Render()).AutoClear(false).Cropping(VerticalOverflowCropping.Bottom).Start(live =>
            {
                var shownVersion = Volatile.Read(ref _version);
                while (result == Key.None && !ct.IsCancellationRequested)
                {
                    var redraw = false;
                    if (Console.KeyAvailable)
                    {
                        result = OnKey(Console.ReadKey(intercept: true));
                        redraw = true;
                    }
                    else if (shownVersion != Volatile.Read(ref _version))
                    {
                        shownVersion = Volatile.Read(ref _version);
                        redraw = true;
                    }

                    if (redraw)
                    {
                        live.UpdateTarget(Render());
                        live.Refresh();
                        continue;
                    }
                    Thread.Sleep(40);
                }
            });
        }
        finally
        {
            stop.Cancel();
            try { refresher.Wait(); } catch (AggregateException) { }
        }
        return result;
    }

    private void RefreshLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Reload(force: false);
            if (token.WaitHandle.WaitOne(RefreshEvery)) return;
        }
    }

    /// <summary>Recharge sessions et usage. Une erreur garde le dernier instantané et s'affiche en avertissement.</summary>
    private void Reload(bool force)
    {
        try
        {
            var sessions = _catalog.Load();
            UsageReport? report = null;
            var now = _time.GetUtcNow();
            if (force || now - _usageAt >= UsageRefreshEvery)
            {
                report = _usage.Compute();
                _usageAt = now;
            }

            lock (_lock)
            {
                _sessions = sessions;
                if (report != null) _usageReport = report;
                var visible = SessionFilter.Visible(sessions, _showAll);
                if (_selectedId == null || visible.All(s => s.Id != _selectedId)) _selectedId = visible.FirstOrDefault()?.Id;
                _refreshError = null;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (_lock) _refreshError = ex.Message;
        }
        Interlocked.Increment(ref _version);
    }

    private Key OnKey(ConsoleKeyInfo info)
    {
        IReadOnlyList<SessionView> sessions;
        int index;
        lock (_lock)
        {
            sessions = SessionFilter.Visible(_sessions, _showAll);
            index = sessions.ToList().FindIndex(s => s.Id == _selectedId);
        }
        if (char.ToLowerInvariant(info.KeyChar) == 'h' && info.Key != ConsoleKey.Enter)
        {
            lock (_lock)
            {
                _showAll = !_showAll;
                var visible = SessionFilter.Visible(_sessions, _showAll);
                if (visible.All(s => s.Id != _selectedId)) _selectedId = visible.FirstOrDefault()?.Id;
            }
            return Key.None;
        }
        switch (info.Key)
        {
            case ConsoleKey.UpArrow when sessions.Count > 0:
                lock (_lock) _selectedId = sessions[(Math.Max(index, 0) + sessions.Count - 1) % sessions.Count].Id;
                return Key.None;
            case ConsoleKey.DownArrow when sessions.Count > 0:
                lock (_lock) _selectedId = sessions[(index + 1) % sessions.Count].Id;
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
            'f' => Key.Close,
            'a' => Key.Agents,
            's' => Key.Send,
            _ => Key.None
        };
    }

    // ---- rendu ---------------------------------------------------------------------------------------------------

    private IRenderable Render()
    {
        IReadOnlyList<SessionView> all;
        UsageReport? usageReport;
        string? selectedId, error;
        bool showAll;
        lock (_lock)
        {
            all = _sessions;
            usageReport = _usageReport;
            selectedId = _selectedId;
            error = _refreshError;
            showAll = _showAll;
        }

        var width = Math.Max(40, Console.WindowWidth);
        var height = Math.Max(8, Console.WindowHeight);
        var wide = width >= 126;
        var sessions = SessionFilter.Visible(all, showAll);
        var hidden = all.Count - sessions.Count;

        // Pied de page : chaque ligne est tronquée à la largeur du terminal (jamais de retour à la ligne automatique).
        var footer = new List<IRenderable>();
        var waiting = sessions.Where(s => s.State == SessionState.WaitingInput).Select(s => s.Name).ToList();
        if (waiting.Count > 0)
            footer.Add(new Markup($"[yellow]{Fmt.Safe("◆ " + string.Join(", ", waiting) + " : réponse attendue (s)", width - 1)}[/]"));
        // Action humaine attendue par la session sélectionnée (state.json du démon : needs).
        if (sessions.FirstOrDefault(s => s.Id == selectedId) is { State: SessionState.WaitingInput, Needs: { } needs } sel)
            footer.Add(new Markup($"[yellow]{Fmt.Safe($"▶ {sel.Name} attend : {needs}", width - 1)}[/]"));
        if (error != null)
            footer.Add(new Markup($"[yellow]{Fmt.Safe("⚠ Rafraîchissement impossible (dernier état gardé) : " + error, width - 1)}[/]"));
        if (_catalog.Warning is { } warning)
            footer.Add(new Markup($"[yellow]{Fmt.Safe("⚠ " + warning, width - 1)}[/]"));
        var hideHint = showAll ? "h masquer les vides" : hidden > 0 ? $"h vides (+{hidden})" : "h vides";
        if (wide)
            footer.Add(new Markup($"[grey]{Fmt.Safe($"↑↓ choisir  ⏎ basculer  n nouvelle  v détail  c /compact  x /clear  a agents  s envoyer  f fermer  {hideHint}  q quitter", width - 1)}[/]"));
        else
        {
            footer.Add(new Markup($"[grey]{Fmt.Safe("↑↓ choisir  ⏎ basculer  n nouvelle  v détail  q quitter", width - 1)}[/]"));
            footer.Add(new Markup($"[grey]{Fmt.Safe($"c /compact  x /clear  a agents  s envoyer  f fermer  {hideHint}", width - 1)}[/]"));
        }

        // Lignes disponibles pour les sessions : hauteur - en-tête - titres de colonnes - pied de page - 1 de marge.
        var rows = Math.Max(1, height - 1 - 1 - footer.Count - 1);
        var index = sessions.ToList().FindIndex(s => s.Id == selectedId);
        _scrollTop = SessionTable.ScrollTop(sessions.Count, index, rows, _scrollTop);
        var page = sessions.Skip(_scrollTop).Take(rows).ToList();

        var usage = usageReport is null
            ? "[grey]usage : -[/]"
            : wide ? DetailRenderer.UsageLine(usageReport) + "  [grey](hors cache lu)[/]" : DetailRenderer.UsageLineCompact(usageReport);
        var position = sessions.Count > rows ? $"  [grey][[{_scrollTop + 1}-{_scrollTop + page.Count}/{sessions.Count}]][/]" : "";
        var header = new Markup($"[bold]Sémaphore[/] [grey]{_time.GetLocalNow():HH:mm}[/]  {usage}{position}");

        var lines = new List<IRenderable> { header, SessionTable.Build(page, width, selectedId) };
        lines.AddRange(footer);
        return new Rows(lines);
    }

    // ---- actions hors Live -----------------------------------------------------------------------------------------

    private SessionView? Selected()
    {
        lock (_lock) return _sessions.FirstOrDefault(s => s.Id == _selectedId);
    }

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
                    Prompt(session!, "Message à envoyer", text =>
                    {
                        if (WaitingGuard.Confirm(session!, yes: false)) _actions.Send(session!, text, allowWaiting: true);
                    });
                    break;
                case Key.Compact:
                    var instructions = AnsiConsole.Prompt(
                        new TextPrompt<string>($"/compact [bold]{Markup.Escape(session!.Name)}[/] : instructions (vide = aucune)").AllowEmpty());
                    if (!WaitingGuard.Confirm(session, yes: false)) break;
                    _actions.Compact(session, instructions, allowWaiting: true);
                    AnsiConsole.MarkupLine("[green]✓[/] /compact envoyé.");
                    Thread.Sleep(600);
                    break;
                case Key.Close:
                    if (!CloseGuard.Confirm(session!, yes: false)) break;
                    AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(_actions.Close(session!, allowWaiting: true))}");
                    Thread.Sleep(900);
                    break;
                case Key.Clear:
                    if (AnsiConsole.Confirm($"Effacer le contexte de [bold]{Markup.Escape(session!.Name)}[/] (/clear) ?", defaultValue: false))
                    {
                        if (!WaitingGuard.Confirm(session, yes: false)) break;
                        _actions.Clear(session, allowWaiting: true);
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
        if (_actions.TrustWarning(dir) is { } trust)
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(trust)}[/]");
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
