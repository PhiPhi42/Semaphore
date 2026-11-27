using System.Text;
using Semaphore.Cli.Commands;
using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Setup;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Usage;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Rendering;

namespace Semaphore.Cli.Dashboard;

public sealed class DashboardSettings : CommandSettings
{
    /// <summary>Usage interne : exécute le tableau de bord lui-même (fenêtre 0 de la session tmux de Sémaphore).</summary>
    [CommandOption("--inner")]
    public bool Inner { get; init; }
}

/// <summary>
/// Commande par défaut <c>sem</c> : ouvre le poste de pilotage (le tableau de bord vit dans la fenêtre 0 de la session tmux
/// de Sémaphore). Avec <c>--inner</c> (fenêtre 0), ou sans tmux, exécute le tableau de bord interactif.
/// </summary>
public sealed class DashboardCommand : Command<DashboardSettings>
{
    private bool _inner;
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan UsageRefreshEvery = TimeSpan.FromSeconds(20);

    private enum Key { None, Quit, Go, New, Detail, Compact, Clear, Agents, Send, Close, Detach, QuitHard, Help, Reply, Artifacts }

    private readonly SessionCatalog _catalog;
    private readonly SessionActions _actions;
    private readonly UsageIndex _usage;
    private readonly DetailRenderer _renderer;
    private readonly SemOptions _options;
    private readonly ClaudePaths _paths;
    private readonly TimeProvider _time;
    private readonly ReplyFlow _reply;
    private bool _setupOffered; // la question « configurer Claude Code ? » n'est posée qu'une fois par lancement de sem

    // Instantané partagé entre la tâche de rafraîchissement (écriture) et l'interface (lecture), protégé par _lock.
    private readonly object _lock = new();
    private IReadOnlyList<SessionView> _sessions = [];
    private UsageReport? _usageReport;
    private string? _refreshError;
    // Windows : entrée console en VT input pendant l'affichage (sinon la souris ne fonctionne pas) ; null ailleurs. Le scope en cours est restitué sur sortie anormale.
    private readonly VtInputMode? _vtInput = VtInputMode.ForConsole();
    private VtInputScope? _vtScope;
    private string? _hostNotice;  // hôte d'une autre version encore actif (backend natif)
    private string? _exitMessage; // message affiché dans le shell après la sortie
    private int _version;
    private DateTimeOffset _usageAt = DateTimeOffset.MinValue;
    private string? _selectedId;
    private bool _showAll;   // afficher aussi les sessions vides (touche h)
    private readonly DashboardRenderer _renderer2 = new();
    private readonly PreferencesStore _prefs;
    private readonly SessionLauncher _launcher;
    private readonly ControlPost _control;
    private readonly RateLimitStore _rates;
    private readonly InputAssembler _input;
    private RateLimitSnapshot? _plan;
    private DensityMode _density;
    private string _returnShortcut = "Ctrl+b d";

    public DashboardCommand(
        SessionCatalog catalog, SessionActions actions, UsageIndex usage, DetailRenderer renderer,
        SemOptions options, ClaudePaths paths, TimeProvider time, PreferencesStore prefs, SessionLauncher launcher, ControlPost control, RateLimitStore rates,
        ReplyFlow reply)
    {
        _reply = reply;
        _rates = rates;
        _input = new InputAssembler(() => Console.KeyAvailable, () => Console.ReadKey(intercept: true));
        _control = control;
        _launcher = launcher;
        _prefs = prefs;
        _catalog = catalog;
        _actions = actions;
        _usage = usage;
        _renderer = renderer;
        _options = options;
        _paths = paths;
        _time = time;
    }

    /// <summary>Message affiché par <c>sem</c> sans argument quand aucun hébergement de sessions n'est disponible (Windows avec le backend tmux).</summary>
    public const string UnavailableMessage =
        "Le tableau de bord demande un hébergement de sessions : tmux n'existe pas sous Windows, choisis l'hôte natif avec « sem backend native ». " +
        "Les commandes de lecture fonctionnent sans lui : sem ls, sem show, sem usage, sem agents, sem statusline.";

    public override int Execute(CommandContext context, DashboardSettings settings, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows() && !_actions.BackendAvailable)
        {
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(UnavailableMessage)}[/]");
            return 1;
        }

        if (!AnsiConsole.Profile.Capabilities.Interactive || Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            AnsiConsole.MarkupLine("[yellow]Terminal non interactif : affichage statique (voir « sem ls »).[/]");
            AnsiConsole.Profile.Width = 160;
            AnsiConsole.Write(SessionTable.Build(SessionFilter.Visible(_catalog.Load(), showAll: false), 160, showId: true, style: TableStyle.List));
            return 0;
        }

        if (!settings.Inner && _control.Enabled)
        {
            // Poste de pilotage : le tableau de bord vit dans la fenêtre 0 de la session tmux de Sémaphore (jamais plus d'un).
            try
            {
                _control.Open();
                return 0;
            }
            catch (SemException ex)
            {
                AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(ex.Message)} Tableau de bord local.[/]");
            }
        }

        return RunLocal(settings.Inner, cancellationToken);
    }

    /// <summary>
    /// Exécute le tableau de bord interactif dans le terminal courant (fenêtre 0 de tmux avec <paramref name="inner"/>, sinon directement :
    /// backend natif, ou tmux indisponible). Avec le backend natif, une session s'ouvre dans ce même processus et le tableau de bord reprend au retour.
    /// </summary>
    public int RunLocal(bool inner, CancellationToken cancellationToken)
    {
        _inner = inner;
        using var guard = GuardTerminal();
        _density = _prefs.Load().Density;
        _actions.RefreshTmuxChrome(); // noms de fenêtres + barre d'état dès le lancement
        _returnShortcut = _actions.ReturnShortcut();
        _actions.EnterAlternateScreen(); // backend natif : le shell retrouvera son écran à la sortie de sem
        _hostNotice = HostVersionNotice();
        OfferSetup();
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
                if (key == Key.Quit)
                {
                    if (ConfirmQuit(clearScreen: false)) break;
                    Console.CursorVisible = false; // Échap : retour au tableau de bord
                    continue;
                }
                if (HandleAction(key)) break;
                Console.CursorVisible = false;
            }
        }
        finally
        {
            Console.CursorVisible = true;
            _usage.Flush();
            _actions.LeaveAlternateScreen(); // sortie définitive : le shell retrouve son écran (backend natif)
        }
        PrintExitMessage();
        return 0;
    }

    // ---- sortie de sem (backend natif) ---------------------------------------------------------------------------

    /// <summary>
    /// Quitter sem avec le backend natif : si l'hôte a des sessions, demande de les garder en arrière-plan (défaut), de tout arrêter ou d'annuler. Vrai si sem doit
    /// quitter ; faux si l'utilisateur a annulé. Sans session, ou sous tmux, rien n'est demandé.
    /// </summary>
    public bool ConfirmQuit(bool clearScreen)
    {
        _exitMessage = null;
        if (_actions.HostLifecycle is not { } host) return true;
        HostStatus? status;
        try
        {
            status = host.Status();
        }
        catch (SemException)
        {
            status = new HostStatus("?", 0, -1); // un hôte est là mais ne répond pas comme prévu : on propose quand même de le garder ou de l'arrêter
        }
        if (status is null || status.Sessions == 0) return true;

        if (clearScreen) AnsiConsole.Clear();
        var choice = ExitPrompt.Ask(status.Sessions, CountWorking(), () => Console.ReadKey(intercept: true), () => Console.KeyAvailable, AnsiConsole.MarkupLine);
        if (choice == ExitChoice.Cancel) return false;
        HostStopResult? stop = null;
        if (choice == ExitChoice.StopAll)
        {
            AnsiConsole.MarkupLine("[grey]Arrêt de l'hôte et des sessions…[/]");
            try
            {
                stop = host.Stop();
            }
            catch (SemException ex)
            {
                _exitMessage = $"sem quitté — l'arrêt de l'hôte a échoué : {ex.Message}";
                return true;
            }
        }
        _exitMessage = ExitPrompt.Message(choice, status.Sessions, stop);
        return true;
    }

    /// <summary>Message de fin (sessions gardées, hôte arrêté), à écrire une fois l'écran du shell rétabli.</summary>
    public void PrintExitMessage()
    {
        if (_exitMessage is not { Length: > 0 } message) return;
        AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(message)}[/]");
        _exitMessage = null;
    }

    /// <summary>Annulation de la question depuis une session : on se rattache à celle qu'on quittait. Faux si on ne le peut pas (retour au tableau de bord).</summary>
    public bool ReturnToSession(string target)
    {
        if (string.IsNullOrEmpty(target)) return false;
        try
        {
            _actions.GoToWindow(target);
            return true;
        }
        catch (SemException ex)
        {
            Pause($"[yellow]Retour à la session impossible : {Fmt.Safe(ex.Message)} Retour au tableau de bord.[/]");
            return false;
        }
    }

    // Sessions qui travaillent (en cours ou en attente d'une réponse) : d'après le dernier chargement du tableau de bord, jamais une nouvelle lecture (la question
    // ne doit pas attendre) ; sans chargement (sem go), l'indication est omise.
    private int CountWorking()
    {
        lock (_lock) return _sessions.Count(s => s.InTmux && s.State is SessionState.Running or SessionState.WaitingInput);
    }

    private string? HostVersionNotice()
    {
        try
        {
            return ExitPrompt.VersionNotice(_actions.HostLifecycle?.Status(), AppInfo.Version);
        }
        catch (SemException)
        {
            return null;
        }
    }

    // ---- boucle Live ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Tué (Ctrl+C, SIGTERM, fermeture) ou en échec : souris, curseur, retour à la ligne automatique et, avec le backend natif, écran alternatif sont rétablis
    /// (le terminal du shell ne doit pas en garder la trace). À garder jusqu'à la sortie, y compris entre une attache et le tableau de bord (<c>sem go</c>).
    /// </summary>
    public IDisposable GuardTerminal()
    {
        var alternateScreen = _actions.HostLifecycle is not null;
        ConsoleCancelEventHandler cancel = (_, _) => RestoreInput(alternateScreen);
        EventHandler exit = (_, _) => RestoreInput(alternateScreen);
        UnhandledExceptionEventHandler crash = (_, _) => RestoreInput(alternateScreen);
        Console.CancelKeyPress += cancel;
        AppDomain.CurrentDomain.ProcessExit += exit;
        AppDomain.CurrentDomain.UnhandledException += crash;
        return new Guard(() =>
        {
            Console.CancelKeyPress -= cancel;
            AppDomain.CurrentDomain.ProcessExit -= exit;
            AppDomain.CurrentDomain.UnhandledException -= crash;
        });
    }

    private sealed class Guard(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    /// <summary>Remise en état du terminal : souris coupée, retour à la ligne automatique, curseur, win32-input-mode coupé et, avec le backend natif, écran du shell.</summary>
    public static string RestoreSequence(bool alternateScreen) =>
        MouseDecoder.Disable + AttachClient.MouseOff + "\u001b[?7h\u001b[?25h\u001b[?9001l" + (alternateScreen ? "\u001b[?1049l" : "");

    // Sortie anormale : le mode d'entrée de la console (s'il a été changé) est aussi restitué.
    private void RestoreInput(bool alternateScreen)
    {
        try
        {
            Interlocked.Exchange(ref _vtScope, null)?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // la console est peut-être déjà fermée
        }
        RestoreTerminal(alternateScreen);
    }

    private static void RestoreTerminal(bool alternateScreen)
    {
        try
        {
            Console.Out.Write(RestoreSequence(alternateScreen));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // la sortie est déjà fermée
        }
    }

    private Key RunLive(CancellationToken ct)
    {
        var result = Key.None;
        // Le rafraîchissement (ps, tmux, claude agents, transcriptions) tourne en tâche de fond : l'interface reste réactive.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var refresher = Task.Run(() => RefreshLoop(stop.Token), CancellationToken.None);
        var differ = new FrameDiffer();
        try
        {
            // Suivi souris (clics, molette) pendant l'affichage seulement : désactivé pendant les invites et à la sortie.
            // Retour à la ligne automatique coupé : une ligne pleine largeur ne fait jamais défiler l'écran.
            // La portée est enregistrée avant le changement de mode (Ctrl+C aussitôt après le restituerait). Sous Windows, sans VT input les clics ne seraient pas lus :
            // la souris n'est pas activée si le changement de mode a échoué.
            var vt = _vtInput?.Enter(scope => _vtScope = scope);
            Console.Out.Write((vt is null or { Applied: true } ? MouseDecoder.Enable : "") + FrameDiffer.DisableWrap);
            // Pas de Spectre Live : il réécrit tout l'écran à chaque rafraîchissement, ce qui sature une console lente (Windows Terminal). L'image est
            // rendue hors écran (rognée en bas à la hauteur du terminal) puis seules les lignes modifiées sont écrites, en un seul appel.
            var offscreen = new OffscreenRenderer(AnsiConsole.Console);
            new LiveLoop(
                inputAvailable: () => Console.KeyAvailable,
                handleInput: () =>
                {
                    var input = _input.Read();
                    if (input is { Key: { } key }) result = OnKey(key);
                    else if (input is { Mouse: { } mouse }) result = OnMouse(mouse);
                    return result != Key.None;
                },
                version: () => Volatile.Read(ref _version),
                size: () => (Console.WindowWidth, Console.WindowHeight),
                invalidate: differ.Invalidate,
                draw: size => Draw(differ, offscreen, size.Width, size.Height),
                cancelled: () => ct.IsCancellationRequested,
                idle: () => Thread.Sleep(IdleWait)).Run();
        }
        finally
        {
            // Souris coupée, entrée vidée, mode d'entrée d'origine rétabli (avant toute invite : elles lisent le clavier), puis retour à la ligne rétabli et
            // curseur sous l'image : les invites qui n'effacent pas l'écran (envoi, confirmation, pause…)
            // s'impriment sous le tableau, pas dessus.
            var vtScope = Interlocked.Exchange(ref _vtScope, null);
            InputShutdown.Run(
                disableMouse: () => Console.Out.Write(MouseDecoder.Disable),
                available: () =>
                {
                    try
                    {
                        return Console.KeyAvailable;
                    }
                    catch (InvalidOperationException)
                    {
                        return false; // entrée redirigée
                    }
                },
                discard: () => Console.ReadKey(intercept: true),
                restoreMode: () => vtScope?.Dispose(),
                window: vtScope is { Applied: true } ? TimeSpan.FromMilliseconds(50) : TimeSpan.Zero); // ordre : souris coupée, entrée vidée, puis mode restitué
            Stdout.Write(Encoding.UTF8.GetBytes(differ.Exit()));
            Stdout.Flush();
            stop.Cancel();
            try { refresher.Wait(); } catch (AggregateException) { }
        }
        return result;
    }

    /// <summary>Clic : sélectionne la session de la ligne, l'ouvre si elle est déjà sélectionnée ; molette : change de session.</summary>
    private Key OnMouse(MouseEvent mouse)
    {
        switch (mouse.Kind)
        {
            case MouseKind.Press:
                string? selected;
                lock (_lock) selected = _selectedId;
                var clicked = _renderer2.SessionAtLine(mouse.Y);
                switch (MouseClick.Decide(clicked, selected))
                {
                    case MouseClick.Outcome.Select:
                        lock (_lock) _selectedId = clicked;
                        return Key.None;
                    case MouseClick.Outcome.Open:
                        return Key.Go;
                }
                return Key.None;

            case MouseKind.WheelUp or MouseKind.WheelDown:
                lock (_lock)
                {
                    var visible = SessionFilter.Visible(_sessions, _showAll);
                    var index = visible.ToList().FindIndex(x => x.Id == _selectedId);
                    var next = Math.Clamp(index + (mouse.Kind == MouseKind.WheelDown ? 1 : -1), 0, Math.Max(0, visible.Count - 1));
                    if (visible.Count > 0) _selectedId = visible[next].Id;
                }
                return Key.None;
        }
        return Key.None;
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
            // Un renommage fait dans Claude l'emporte : on met à jour @sem-name et on renomme la fenêtre.
            try { _actions.SyncSessionNames(sessions); } catch (SemException) { /* cosmétique */ }
            UsageReport? report = null;
            var now = _time.GetUtcNow();
            if (force || now - _usageAt >= UsageRefreshEvery)
            {
                report = _usage.Compute();
                _usageAt = now;
            }

            var plan = _rates.Load(); // limites du forfait reçues de la ligne d'état de Claude Code (fichier ; mis en cache)
            lock (_lock)
            {
                _plan = plan;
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
        if (info.KeyChar == '?') return Key.Help;
        if (info.KeyChar == 'Q') return Key.QuitHard; // majuscule : quitter pour de bon (avec confirmation)
        IReadOnlyList<SessionView> sessions;
        int index;
        lock (_lock)
        {
            sessions = SessionFilter.Visible(_sessions, _showAll);
            index = sessions.ToList().FindIndex(s => s.Id == _selectedId);
        }
        if (char.ToLowerInvariant(info.KeyChar) == 'd')
        {
            // Force l'autre densité que celle affichée, et la mémorise.
            lock (_lock) _density = _renderer2.LastRoomy ? DensityMode.Compact : DensityMode.Roomy;
            _prefs.Update(p => p with { Density = _density });
            return Key.None;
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
            case ConsoleKey.Escape: return _inner ? Key.Detach : Key.Quit;
        }
        return char.ToLowerInvariant(info.KeyChar) switch
        {
            'q' => _inner ? Key.Detach : Key.Quit, // dans la fenêtre 0 : détacher le client, tout continue de tourner
            'n' => Key.New,
            'v' => Key.Detail,
            'c' => Key.Compact,
            'x' => Key.Clear,
            'f' => Key.Close,
            'a' => Key.Agents,
            's' => Key.Send,
            'r' => Key.Reply,
            'o' => Key.Artifacts,
            _ => Key.None
        };
    }

    // ---- rendu ---------------------------------------------------------------------------------------------------

    private static readonly Stream Stdout = Console.OpenStandardOutput();

    // Attente quand rien ne bouge : assez courte pour que les touches répondent, assez longue pour ne pas occuper un cœur.
    private const int IdleWait = 12;

    private void Draw(FrameDiffer differ, OffscreenRenderer offscreen, int width, int height)
    {
        var text = differ.Update(offscreen.Render(Render(width, height), width, height));
        if (text.Length == 0) return; // image identique : rien à écrire
        Stdout.Write(Encoding.UTF8.GetBytes(text)); // un seul appel d'écriture (Console.Out découpe par blocs de 256 caractères)
        Stdout.Flush();
    }

    private IRenderable Render(int width, int height)
    {
        DashboardView view;
        lock (_lock)
        {
            view = new DashboardView(_sessions, _usageReport, _selectedId, _refreshError, _catalog.Warning ?? _hostNotice, _showAll, _density,
                _returnShortcut, _time.GetUtcNow(), _inner, _plan);
        }
        return _renderer2.Render(view, width, height);
    }

    // ---- actions hors Live -----------------------------------------------------------------------------------------

    private SessionView? Selected()
    {
        lock (_lock) return _sessions.FirstOrDefault(s => s.Id == _selectedId);
    }

    /// <summary>Exécute l'action ; renvoie vrai si le tableau de bord doit se terminer.</summary>
    private bool HandleAction(Key key)
    {
        try
        {
            if (key == Key.Help)
            {
                AnsiConsole.Clear();
                foreach (var line in DashboardRenderer.HelpLines(Console.WindowWidth, int.MaxValue, _inner, _showAll, 0, _returnShortcut))
                    AnsiConsole.MarkupLine(line);
                Pause();
                return false;
            }
            if (key == Key.Detach)
            {
                _actions.Detach();
                return false;
            }
            if (key == Key.QuitHard)
                return _actions.HostLifecycle is not null
                    ? ConfirmQuit(clearScreen: false) // backend natif : garder ou arrêter l'hôte
                    : AnsiConsole.Confirm("Quitter le tableau de bord ? (les sessions continuent de tourner ; « sem » le rouvre)", defaultValue: false);

            var session = Selected();
            if (key != Key.New && session is null)
            {
                Pause("[yellow]Aucune session sélectionnée.[/]");
                return false;
            }

            switch (key)
            {
                case Key.Go:
                    _actions.Go(session!);
                    return AfterAttach();
                case Key.New:
                    return NewSession();
                case Key.Detail:
                    AnsiConsole.Clear();
                    AnsiConsole.Write(_renderer.Show(session!, all: false));
                    if (ReplyFlow.CanReply(session!))
                    {
                        // ⏎ dans le détail : répondre à la question ou à la demande de permission ; toute autre touche revient au tableau.
                        AnsiConsole.MarkupLine("[grey]⏎ répondre · une autre touche pour revenir…[/]");
                        if (Console.ReadKey(intercept: true).Key == ConsoleKey.Enter) return Reply(session!);
                        break;
                    }
                    Pause();
                    break;
                case Key.Reply:
                    return Reply(session!);
                case Key.Artifacts:
                    _reply.OpenArtifact(session!);
                    break;
                case Key.Agents:
                    AnsiConsole.Clear();
                    AnsiConsole.Write(_renderer.Agents(session!, full: true));
                    Pause();
                    break;
                case Key.Send:
                    // Question en texte libre : la dernière réponse de Claude s'affiche au-dessus du champ de saisie (rien si la session travaille).
                    if (session!.State != SessionState.Running && ReplyPreview.Panel(session.LastReply) is { } lastReply)
                    {
                        AnsiConsole.Clear();
                        AnsiConsole.Write(lastReply);
                    }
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
        return false;
    }

    /// <summary>Réponse à une question à choix ou à une demande de permission ; vrai si l'attache qui suit (réponse dans la session) demande de quitter sem.</summary>
    private bool Reply(SessionView session)
    {
        if (_reply.Reply(session) != ReplyOutcome.OpenSession) return false;
        _actions.Go(session);
        return AfterAttach();
    }

    // ---- configuration de Claude Code -----------------------------------------------------------------------------

    /// <summary>
    /// Au lancement : si la ligne d'état <c>sem statusline</c> ou les hooks <c>sem hook</c> manquent dans <c>settings.json</c>, propose de les ajouter (o oui · p plus tard · j ne plus
    /// demander). Rien n'est écrit sans « o » ; un fichier invalide ou une ligne d'état étrangère n'est jamais touché. Une seule fois par lancement.
    /// </summary>
    private void OfferSetup()
    {
        if (_setupOffered) return;
        _setupOffered = true;
        try
        {
            var preferences = _prefs.Load();
            var semPath = Environment.ProcessPath;
            if (!preferences.AskSetup || !ClaudeSettingsFile.IsSemExecutable(semPath)) return; // « dotnet run » : le chemin ne serait pas celui de sem
            var file = SetupCommand.SettingsFor(_paths, semPath!, _time);
            var inspection = file.Inspect();
            if (!SetupPrompt.ShouldAsk(preferences, inspection)) return;

            AnsiConsole.Clear();
            var choice = SetupPrompt.Ask(SetupPrompt.Question(inspection, file.Path), () => Console.ReadKey(intercept: true), () => Console.KeyAvailable, AnsiConsole.MarkupLine);
            if (choice == SetupChoice.Never)
            {
                _prefs.Update(p => p with { AskSetup = false });
                AnsiConsole.MarkupLine("[grey]Compris : la question ne sera plus posée (« sem setup » configure à tout moment).[/]");
                Thread.Sleep(1200);
                return;
            }
            if (choice != SetupChoice.Yes) return;

            var result = file.Install();
            foreach (var message in result.Messages)
                AnsiConsole.MarkupLine(message.StartsWith('⚠') ? $"[yellow]{Fmt.Safe(message)}[/]" : Fmt.Safe(message));
            if (result.Success && result.Changed)
            {
                AnsiConsole.MarkupLine($"[green]✓[/] {Fmt.Safe(file.Path)} mis à jour" + (result.BackupPath is null ? "." : $" (sauvegarde : {Fmt.Safe(result.BackupPath)})."));
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(SetupCommand.RestartNote)}[/]");
            }
            Pause();
        }
        catch (Exception ex) when (ex is SemException or IOException or InvalidOperationException)
        {
            // la configuration de Claude est un confort : jamais d'échec au lancement du tableau de bord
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

    /// <summary>Après un <c>Go</c> : issue d'une attache native (rien sous tmux). Vrai si sem doit se terminer (Ctrl+b d).</summary>
    private bool AfterAttach()
    {
        while (_actions.TakeAttachResult() is { } result)
        {
            if (result.QuitRequested)
            {
                // Ctrl+b d : la question « garder ou tout arrêter ? » est posée avant de quitter l'écran alternatif ; Échap ramène à la session.
                if (ConfirmQuit(clearScreen: true)) return true;
                if (!ReturnToSession(result.Target)) return false;
                continue;
            }
            if (result.Message is { } message) Pause($"[yellow]{Fmt.Safe(message)}[/]");
            return false;
        }
        return false;
    }

    /// <summary>Crée une session ; vrai si l'attache qui suit demande de quitter sem.</summary>
    private bool NewSession()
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
        if (project == cancel) return false;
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

        var launched = _launcher.Launch(new NewSessionRequest
        {
            Project = dir, Name = Nullable(name), Message = Nullable(message), Model = model, Effort = effort,
            Agent = agent, PermissionMode = permission, Worktree = Nullable(worktree)
        });
        var target = launched.Target;
        if (launched.Warning != null) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(launched.Warning)}[/]");
        AnsiConsole.MarkupLine($"[green]✓[/] Session lancée dans [blue]{Markup.Escape(target)}[/].");
        if (go)
        {
            _actions.GoToWindow(target);
            return AfterAttach();
        }
        Thread.Sleep(800);
        return false;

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
