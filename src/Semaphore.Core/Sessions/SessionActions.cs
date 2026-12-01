using Semaphore.Core.Hooks;
using Semaphore.Core.Processes;
using Semaphore.Core.Terminal;

namespace Semaphore.Core.Sessions;

public sealed record NewSessionRequest
{
    /// <summary>Nom d'un projet (résolu dans le dossier des projets) ou chemin.</summary>
    public required string Project { get; init; }

    public string? Name { get; init; }
    public string? Message { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? Agent { get; init; }
    public string? PermissionMode { get; init; }
    public string? Worktree { get; init; }

    /// <summary>Session à reprendre en la dupliquant (<c>--resume --fork-session</c>).</summary>
    public SessionView? From { get; init; }
}

/// <summary>Actions sur les sessions : créer, basculer, envoyer du texte. Toutes passent par le backend de sessions (tmux, ou hôte natif).</summary>
public sealed class SessionActions
{
    public static readonly IReadOnlyList<string> Efforts = ["low", "medium", "high", "xhigh", "max"];
    public static readonly IReadOnlyList<string> PermissionModes = ["acceptEdits", "auto", "bypassPermissions", "manual", "dontAsk", "plan"];

    private readonly ISessionBackend _backend;
    private readonly SemOptions _options;
    private readonly Func<string?> _locateClaude;
    private readonly IProcessTable? _processes;
    private readonly TrustChecker? _trust;
    private readonly IProcessRunner? _runner;
    private readonly ControlPost? _control;
    private readonly WindowLock? _windowLock;
    private readonly IPendingProbe? _pending;
    private readonly Func<long> _nowMs;
    private readonly Action<TimeSpan> _sleep;

    private const int CloseWaitAttempts = 20; // 20 x 250 ms = 5 s au plus pour que claude quitte
    private static readonly TimeSpan CloseWaitStep = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "fish", "dash", "ksh", "tcsh", "csh", "-sh", "-bash", "-zsh"
    };

    /// <param name="processes">Si fourni, permet de revérifier avant chaque envoi que le panneau héberge bien le processus claude.</param>
    public SessionActions(ISessionBackend backend, SemOptions options, Func<string?>? locateClaude = null, IProcessTable? processes = null, TrustChecker? trust = null,
        IProcessRunner? runner = null, Action<TimeSpan>? sleep = null, ControlPost? control = null,
        WindowLock? windowLock = null, Func<long>? nowMs = null, IPendingProbe? pending = null)
    {
        _windowLock = windowLock;
        _pending = pending;
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _control = control;
        _backend = backend;
        _options = options;
        _locateClaude = locateClaude ?? (() => ExecutableLocator.Find("claude"));
        _processes = processes;
        _trust = trust;
        _runner = runner;
        _sleep = sleep ?? Thread.Sleep;
    }

    /// <summary>
    /// Avertissement à afficher avant de lancer une session dans ce dossier s'il n'est pas encore approuvé
    /// (Claude posera sa question de confiance : l'utilisateur doit y répondre lui-même). Jamais validé automatiquement.
    /// </summary>
    public string? TrustWarning(string project) => _trust?.WarningFor(ResolveProjectDirectory(project));

    /// <summary>Résout un nom de projet ou un chemin en dossier existant.</summary>
    public string ResolveProjectDirectory(string project)
    {
        if (string.IsNullOrWhiteSpace(project)) throw new SemException("Indique un projet (nom ou chemin).");
        var candidate = SemOptions.ExpandHome(project.Trim());
        var isPath = candidate.Contains('/') || candidate.Contains('\\') || candidate.StartsWith('.') || Path.IsPathRooted(candidate);

        string? dir = null;
        if (isPath)
            dir = Path.GetFullPath(candidate);
        else if (Directory.Exists(_options.ProjectsRoot))
            dir = Directory.EnumerateDirectories(_options.ProjectsRoot)
                .FirstOrDefault(d => Path.GetFileName(d).Equals(candidate, StringComparison.OrdinalIgnoreCase));

        if (dir is null || !Directory.Exists(dir))
            throw new SemException($"Projet introuvable : « {project} » (cherché dans {_options.ProjectsRoot}).");
        return dir;
    }

    /// <summary>Construit la ligne de commande claude (sans passer par un shell : un argument = un élément).</summary>
    public static List<string> BuildClaudeArguments(NewSessionRequest r)
    {
        if (r.Effort != null && !Efforts.Contains(r.Effort))
            throw new SemException($"Effort invalide « {r.Effort} » (valeurs : {string.Join(", ", Efforts)}).");
        if (r.PermissionMode != null && !PermissionModes.Contains(r.PermissionMode))
            throw new SemException($"Mode de permission invalide « {r.PermissionMode} » (valeurs : {string.Join(", ", PermissionModes)}).");

        RejectDash("--name", r.Name);
        RejectDash("--model", r.Model);
        RejectDash("--worktree", r.Worktree);
        RejectDash("--agent", r.Agent);

        var args = new List<string>();
        void Option(string flag, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) { args.Add(flag); args.Add(value); }
        }

        if (r.From != null)
        {
            args.AddRange(["--resume", r.From.SessionId, "--fork-session"]);
        }
        Option("--name", r.Name);
        Option("--model", r.Model);
        Option("--effort", r.Effort);
        Option("--agent", r.Agent);
        Option("--permission-mode", r.PermissionMode);
        Option("--worktree", r.Worktree);
        if (!string.IsNullOrWhiteSpace(r.Message))
        {
            if (r.Message.StartsWith('-')) args.Add("--");
            args.Add(r.Message);
        }
        return args;
    }

    // Une valeur commençant par « - » serait lue par claude comme une autre option.
    private static void RejectDash(string option, string? value)
    {
        if (value != null && value.TrimStart().StartsWith('-'))
            throw new SemException($"Valeur invalide pour {option} : « {value} » (ne doit pas commencer par « - »).");
    }

    /// <summary>Ouvre une nouvelle fenêtre tmux qui lance claude. Renvoie la cible <c>session:index</c>.</summary>
    public string CreateSession(NewSessionRequest request)
    {
        var dir = ResolveProjectDirectory(request.Project);
        var claudeArgs = BuildClaudeArguments(request);
        var claude = _locateClaude() ?? throw new SemException("claude est introuvable dans le PATH.");
        var slug = Slug.ForDirectory(dir);
        if (!string.IsNullOrWhiteSpace(request.Worktree)) slug = Slug.Of($"{slug}-{request.Worktree}");
        return OpenWindow(slug, dir, [claude, .. claudeArgs], request.Name);
    }

    /// <summary>Renvoie la cible tmux de la session ; l'ouvre dans une nouvelle fenêtre si elle n'est pas dans tmux.</summary>
    public string EnsureWindow(SessionView session)
    {
        if (session.TmuxTarget != null) return session.TmuxTarget;

        // Recherche puis création sous verrou : deux processus sem ne créent jamais deux fenêtres pour la même session.
        using var _ = _windowLock?.Acquire(TimeSpan.FromSeconds(5));

        // Une fenêtre affiche peut-être déjà cette session (vue périmée, ou créée avant le dernier rafraîchissement) :
        // on la réutilise au lieu d'en ouvrir une nouvelle ; si son panneau est mort (remain-on-exit), on le relance.
        // Session bg : id de job ou id court, comme à l'ouverture (« claude attach <id> »), sinon une fenêtre morte n'est jamais retrouvée.
        var existing = session.IsBackground
            ? WindowMatcher.FindBackground(_backend.SessionsOnly(), session.JobId, session.SessionId)
            : WindowMatcher.Find(_backend.SessionsOnly(), session.JobId, session.SessionId);
        if (existing is { Exited: false }) return existing.Target;

        // Session bg terminée dont le dossier a disparu (worktree supprimé) : Claude ne peut plus la rouvrir, le panneau mourrait aussitôt.
        if (session.IsBackground && !session.Alive && !string.IsNullOrWhiteSpace(session.Cwd) && !Directory.Exists(session.Cwd))
            throw new SemException($"Le dossier de « {session.Name} » n'existe plus ({session.Cwd}) : Claude ne peut pas rouvrir cette session.");

        if (existing != null)
        {
            _backend.Restart(existing.Id);
            return existing.Target;
        }

        var claude = _locateClaude() ?? throw new SemException("claude est introuvable dans le PATH.");
        List<string> command;
        if (session.IsBackground && (session.Alive || session.State == SessionState.Finished || session.JobId != null))
        {
            // Session en arrière-plan, vivante ou arrêtée : « claude attach » la rouvre. Il attend l'id de job (celui de claude agents).
            command = [claude, "attach", session.JobId ?? session.Id];
        }
        else if (session.Alive)
        {
            throw new SemException(
                $"« {session.Name} » tourne dans un terminal hors tmux (pid {session.Pid}). " +
                "Ferme-la d'abord (ou relance-la via sem new) : la reprendre ici créerait deux sessions sur la même conversation.");
        }
        else
        {
            command = [claude, "--resume", session.SessionId];
        }

        var dir = session.Cwd is { } cwd && Directory.Exists(cwd)
            ? cwd
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var attaching = command.Count >= 2 && command[1] == "attach";
        return OpenWindow(Slug.ForDirectory(session.Cwd), dir, command, session.Name,
            attachId: attaching ? session.JobId ?? session.Id : null, sessionId: attaching ? null : session.SessionId);
    }

    /// <summary>Bascule le terminal sur la session (la rouvre dans tmux au besoin).</summary>
    public void Go(SessionView session) => SwitchTo(EnsureWindow(session));

    public void GoToWindow(string target) => SwitchTo(target);

    /// <summary>
    /// Renomme les fenêtres de la session sem qui ont un <c>@sem-name</c> et dont le nom ne correspond pas (nom nettoyé,
    /// éventuellement suivi de « -2 »…). Ne fait que renommer : aucune fenêtre n'est fermée. Renvoie le nombre de renommages.
    /// </summary>
    public int SyncWindowNames()
    {
        var windows = _backend.List()
            .Where(p => p.Group == _options.TmuxSession)
            .GroupBy(p => p.Position).Select(g => g.First())
            .OrderBy(p => p.Position).ToList();
        var taken = new HashSet<string>(windows.Select(w => w.Title), StringComparer.OrdinalIgnoreCase);
        var renamed = 0;

        foreach (var window in windows.Where(w => !string.IsNullOrWhiteSpace(w.DisplayName)))
        {
            var wanted = Slug.WindowName(window.DisplayName);
            // Comparaison sensible à la casse : « cymanage » doit devenir « CyManage ».
            if (System.Text.RegularExpressions.Regex.IsMatch(window.Title, "^" + System.Text.RegularExpressions.Regex.Escape(wanted) + @"(-\d+)?$"))
                continue; // déjà le bon nom (ou sa variante dédoublonnée)

            taken.Remove(window.Title);
            var name = Slug.Unique(wanted, taken);
            _backend.Rename(window.Target, name);
            taken.Add(name);
            renamed++;
        }
        return renamed;
    }

    /// <summary>
    /// Quand le nom de Claude l'emporte (renommage de l'utilisateur), met à jour <c>@sem-name</c> de la fenêtre puis la renomme.
    /// Ne touche que les fenêtres de la session sem. Renvoie le nombre de fenêtres mises à jour.
    /// </summary>
    public int SyncSessionNames(IReadOnlyList<SessionView> sessions)
    {
        var updated = 0;
        foreach (var s in sessions)
        {
            if (!s.NameFromClaude || s.TmuxTarget is not { } target || s.WindowSemName == s.Name) continue;
            var colon = target.LastIndexOf(':');
            if (colon <= 0 || target[..colon] != _options.TmuxSession) continue;

            _backend.SetMetadata(target, HostedMetadata.DisplayName, s.Name);
            _backend.SetMetadata(target, HostedMetadata.DisplayNameSince, _nowMs().ToString());
            updated++;
        }
        if (updated > 0) SyncWindowNames();
        return updated;
    }

    /// <summary>Raccourci pour revenir au tableau de bord (fenêtre 0 de la session sem) depuis une session.</summary>
    public string ReturnShortcut() => ReturnHint.Shortcut;

    /// <summary>Détache le client tmux courant (les sessions continuent de tourner) ; backend natif : demande de quitter sem.</summary>
    public void Detach() => _backend.Detach();

    /// <summary>Vrai si le backend peut héberger des sessions sur cette machine.</summary>
    public bool BackendAvailable => _backend.IsAvailable;

    /// <summary>
    /// Issue de la dernière attache (backend natif : Go s'attache dans le terminal courant et ne rend la main qu'à sa fin), lue une seule fois ;
    /// null sous tmux ou s'il n'y a pas eu d'attache.
    /// </summary>
    public AttachResult? TakeAttachResult() => (_backend as IAttachingBackend)?.TakeLastAttach();

    /// <summary>Cycle de vie de l'hôte (backend natif) ; null sous tmux, où quitter ne demande rien.</summary>
    public IHostLifecycle? HostLifecycle => _backend as IHostLifecycle;

    /// <summary>À l'entrée dans le tableau de bord : écran alternatif (backend natif), pour que le shell retrouve son écran à la sortie.</summary>
    public void EnterAlternateScreen() => (_backend as IAttachingBackend)?.EnterAlternateScreen();

    /// <summary>À la sortie définitive de sem : rend son écran au shell (backend natif : écran alternatif utilisé pendant les attaches).</summary>
    public void LeaveAlternateScreen() => (_backend as IAttachingBackend)?.LeaveAlternateScreen();

    /// <summary>
    /// Noms de fenêtres et barre d'état (raccourci de retour) de la session tmux de Sémaphore. Purement cosmétique :
    /// n'échoue jamais (session absente, tmux indisponible…).
    /// </summary>
    public void RefreshTmuxChrome(bool configureStatus = true)
    {
        try { SyncWindowNames(); }
        catch (SemException) { /* cosmétique */ }

        if (!configureStatus) return;
        try { _backend.ConfigureChrome(_options.TmuxSession, ReturnHint.Text); }
        catch (SemException) { /* cosmétique : ne bloque jamais la bascule */ }
    }

    // Avant chaque bascule : noms de fenêtres à jour et rappel du raccourci de retour dans la barre d'état.
    private void SwitchTo(string target)
    {
        var colon = target.LastIndexOf(':');
        var inSem = colon > 0 && target[..colon] == _options.TmuxSession;
        if (inSem) EnsureDashboard();
        RefreshTmuxChrome(configureStatus: inSem);
        _backend.Go(target);
    }

    /// <summary>
    /// Écrit dans la session. Refusé si elle attend une réponse (sauf <paramref name="allowWaiting"/>) ou si le panneau
    /// n'est plus celui de claude (revérifié ici, juste avant l'envoi).
    /// </summary>
    public void Send(SessionView session, string text, bool allowWaiting = false) => Deliver(session, text, allowWaiting, clearInputFirst: false);

    public void Compact(SessionView session, string? instructions, bool allowWaiting = false) =>
        Deliver(session, string.IsNullOrWhiteSpace(instructions) ? "/compact" : "/compact " + instructions.Trim(), allowWaiting, clearInputFirst: true);

    public void Clear(SessionView session, bool allowWaiting = false) => Deliver(session, "/clear", allowWaiting, clearInputFirst: true);

    /// <summary>Pause entre deux touches : la TUI doit absorber la flèche avant l'Entrée qui valide (comme la pause de <c>SendLine</c> avant Entrée).</summary>
    private static readonly TimeSpan KeyGap = TimeSpan.FromMilliseconds(80);

    /// <summary>
    /// Répond à une question à choix (<c>AskUserQuestion</c>) : option <paramref name="option"/> (1 = la première, sélectionnée par défaut), choisie par flèche bas
    /// × (n − 1) puis Entrée. Seule la question simple (une question, choix unique) est prise en charge. La question est relue juste avant l'envoi : si elle n'est
    /// plus en attente (répondue dans la session, interrompue), rien n'est envoyé.
    /// </summary>
    public string AnswerChoice(SessionView session, int option)
    {
        var shown = session.Choice ?? throw new SemException($"« {session.Name} » n'a pas de question à choix en attente.");
        if (!shown.IsSupported)
            throw new SemException("Cette question (plusieurs questions, choix multiple ou plus de 9 options) ne se répond pas d'ici : ouvre la session.");
        if (option < 1 || option > shown.Options.Count) throw new SemException($"Option {option} inexistante (de 1 à {shown.Options.Count}).");
        var probe = _pending ?? throw new SemException("Réponse impossible : la transcription ne peut pas être relue.");

        var pane = PaneForKeys(session);
        var current = probe.CurrentChoice(session.SessionId);
        if (current is null || current.ToolUseId != shown.ToolUseId)
            throw new SemException($"La question de « {session.Name} » n'est plus en attente (déjà répondue ?) : rien n'a été envoyé.");

        var keys = Enumerable.Repeat(SessionKey.Down, option - 1).Append(SessionKey.Enter).ToList();
        SendKeys(pane, keys);
        return $"Option {option} envoyée à « {session.Name} » : {shown.Options[option - 1].Label}";
    }

    /// <summary>
    /// Répond à une demande de permission signalée par le hook : « oui » = Entrée (valide l'option sélectionnée, « Oui » par défaut), « non » = Échap (annule).
    /// La demande est relue juste avant l'envoi ; l'attente enregistrée est effacée après.
    /// </summary>
    public string AnswerPermission(SessionView session, bool allow)
    {
        var shown = session.Request is { Kind: PendingKind.Permission } r ? r : throw new SemException($"« {session.Name} » n'a pas de demande de permission en attente.");
        var probe = _pending ?? throw new SemException("Réponse impossible : la transcription ne peut pas être relue.");

        // Entrée ou Échap ne se justifient que pour une boîte dont on connaît tout le contenu (outil connu, détail complet affiché en entier).
        if (!shown.CanAnswerHere)
            throw new SemException($"La demande de « {session.Name} » (outil ou détail non affichable en entier) ne se répond pas d'ici : ouvre la session. Rien n'a été envoyé.");

        var pane = PaneForKeys(session);
        var current = probe.CurrentRequest(session.SessionId);
        if (current is not { Kind: PendingKind.Permission } || current.At != shown.At)
            throw new SemException($"La demande de « {session.Name} » n'est plus en attente (déjà répondue ?) : rien n'a été envoyé.");
        // État relu juste avant l'envoi : la session doit être arrêtée sur une demande. Une session en cours (outil long après acceptation dans la session) ne reçoit rien.
        if (probe.CurrentState(session.SessionId) != SessionState.WaitingInput)
            throw new SemException($"La session « {session.Name} » ne présente plus cette demande : rien n'a été envoyé.");

        SendKeys(pane, [allow ? SessionKey.Enter : SessionKey.Escape]);
        probe.ClearRequest(session.SessionId);
        return allow ? $"Entrée envoyée à « {session.Name} » (autorisé)." : $"Échap envoyé à « {session.Name} » (refusé).";
    }

    // Mêmes garde-fous que l'envoi de texte : session ouverte dans le backend, panneau existant, hors mode copie, pas un shell, bon processus.
    private HostedSession PaneForKeys(SessionView session)
    {
        if (session.State == SessionState.Finished)
            throw new SemException($"« {session.Name} » est terminée : rouvre-la d'abord avec « sem go {session.Id} ».");
        if (session.TmuxPaneId is null)
            throw new SemException($"« {session.Name} » n'est pas dans tmux : impossible de lui répondre. Ouvre-la d'abord avec « sem go {session.Id} ».");
        return VerifyPane(session);
    }

    private void SendKeys(HostedSession pane, IReadOnlyList<SessionKey> keys)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0) _sleep(KeyGap);
            _backend.SendKey(pane.Id, keys[i]);
        }
    }

    private void Deliver(SessionView session, string text, bool allowWaiting, bool clearInputFirst)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new SemException("Le message est vide.");
        if (session.State == SessionState.Finished)
            throw new SemException($"« {session.Name} » est terminée : rouvre-la d'abord avec « sem go {session.Id} » avant de lui écrire.");
        if (session.TmuxPaneId is null)
            throw new SemException($"« {session.Name} » n'est pas dans tmux : impossible de lui écrire. Ouvre-la d'abord avec « sem go {session.Id} ».");
        if (session.IsWaitingForAnswer && !allowWaiting)
            throw new SemException($"« {session.Name} » attend une réponse (autorisation ou question) : ton texte serait pris pour cette réponse. Confirme explicitement (--yes).");

        var pane = VerifyPane(session);
        _backend.WriteLine(pane.Id, text, clearInputFirst);
    }

    /// <summary>
    /// Ferme une session. Session bg : <c>claude stop</c> (conversation conservée) puis fermeture des fenêtres d'attache.
    /// Session interactive dans tmux : <c>/exit</c> puis, si la fenêtre reste ouverte (panneau mort), <c>kill-window</c>.
    /// Jamais de signal sur un processus ; jamais de suppression (<c>claude rm</c>).
    /// </summary>
    public string Close(SessionView session, bool allowWaiting = false)
    {
        if (session.State == SessionState.Finished)
            throw new SemException($"« {session.Name} » est déjà terminée : rien à fermer.");
        if (session.IsBackground) return CloseBackground(session);

        if (session.TmuxPaneId is null)
        {
            if (session.Alive)
                throw new SemException(
                    $"« {session.Name} » tourne dans un terminal hors tmux (pid {session.Pid}) : ferme-la dans ce terminal (/exit). Sémaphore ne tue jamais un processus.");
            throw new SemException($"« {session.Name} » n'a ni processus ni fenêtre : rien à fermer.");
        }
        return CloseInteractive(session, allowWaiting);
    }

    private string CloseBackground(SessionView session)
    {
        var claude = _locateClaude() ?? throw new SemException("claude est introuvable dans le PATH.");
        var runner = _runner ?? throw new SemException("Impossible d'arrêter une session bg sans exécuteur de commandes.");

        var result = runner.Run(claude, ["stop", session.JobId ?? session.Id]);
        if (!result.Success)
            throw new SemException($"claude stop a échoué : {FirstLine(result.StdErr, result.StdOut)}");

        // Les fenêtres « claude attach » qui l'affichaient n'ont plus d'objet.
        var windows = _backend.SessionsOnly()
            .Where(p => WindowMatcher.ShowsBackgroundSession(p, session.JobId, session.SessionId))
            .Select(p => p.Target).Distinct().ToList();
        var closed = 0;
        foreach (var window in windows)
        {
            try { _backend.Close(window); closed++; }
            catch (SemException) { /* fenêtre déjà fermée entre-temps */ }
        }
        return $"« {session.Name} » arrêtée (conversation conservée, « sem go {session.Id} » la rouvre)"
               + (closed > 0 ? $" ; {closed} fenêtre(s) tmux fermée(s)." : ".");
    }

    private string CloseInteractive(SessionView session, bool allowWaiting)
    {
        if (session.IsWaitingForAnswer && !allowWaiting)
            throw new SemException($"« {session.Name} » attend une réponse : /exit serait pris pour cette réponse. Confirme explicitement.");

        var pane = VerifyPane(session); // mêmes garde-fous que send : panneau existant, hors copy-mode, pas un shell, bon processus
        _backend.WriteLine(pane.Id, "/exit", clearInputFirst: true);

        for (var i = 0; i < CloseWaitAttempts && !HasEnded(session, pane.Id); i++) _sleep(CloseWaitStep);
        if (!HasEnded(session, pane.Id))
            throw new SemException($"claude n'a pas quitté dans les 5 s (« {session.Name} » travaille peut-être encore) : la fenêtre est laissée ouverte.");

        var remaining = _backend.List().FirstOrDefault(p => p.Id == pane.Id);
        if (remaining is { Exited: true })
        {
            _backend.Close(remaining.Target); // remain-on-exit : le panneau mort reste affiché
            return $"« {session.Name} » fermée (fenêtre {remaining.Target} supprimée).";
        }
        return remaining is null
            ? $"« {session.Name} » fermée."
            : $"claude a quitté ; la fenêtre {remaining.Target} reste ouverte (un shell y tourne).";
    }

    private bool HasEnded(SessionView session, string paneId)
    {
        var pane = _backend.List().FirstOrDefault(p => p.Id == paneId);
        if (pane is null || pane.Exited) return true;
        return _processes != null && session.Pid is { } pid && !_processes.Snapshot().Exists(pid);
    }

    private static string FirstLine(params string[] texts) =>
        texts.Select(t => t.Split('\n', 2)[0].Trim()).FirstOrDefault(t => t.Length > 0) ?? "erreur inconnue";

    /// <summary>Revérifie, avec des données fraîches, que le panneau visé héberge toujours la session et peut recevoir du texte.</summary>
    private HostedSession VerifyPane(SessionView session)
    {
        var pane = _backend.List().FirstOrDefault(p => p.Id == session.TmuxPaneId)
                   ?? throw new SemException($"La fenêtre de « {session.Name} » n'existe plus : rien n'a été envoyé.");
        if (pane.InputBlocked)
            throw new SemException($"La fenêtre de « {session.Name} » est en mode copie/défilement : quitte-le (q) puis réessaie.");
        if (pane.ForegroundCommand is { } cmd && Shells.Contains(cmd))
            throw new SemException($"La fenêtre de « {session.Name} » exécute un shell ({cmd}) et non claude : rien n'a été envoyé.");

        if (session.TmuxViaWindow)
        {
            // Fenêtre « claude attach » / « --resume » : le processus du panneau est un client, pas la session elle-même.
            // On exige que le panneau soit vivant et reste dédié à cette session (option ou commande de démarrage, jamais un shell).
            if (pane.Exited) throw new SemException($"Le panneau de « {session.Name} » est terminé : rouvre la session avec « sem go {session.Id} ».");
            if (!(session.IsBackground
                    ? WindowMatcher.ShowsBackgroundSession(pane, session.JobId, session.SessionId)
                    : WindowMatcher.ShowsSession(pane, session.JobId, session.SessionId)))
                throw new SemException($"La fenêtre de « {session.Name} » n'affiche plus cette session : rien n'a été envoyé.");
            return pane;
        }

        if (_processes != null && session.Pid is { } pid)
        {
            var tree = _processes.Snapshot();
            if (!tree.Exists(pid) || !tree.StartMatches(pid, session.ProcStart) || !tree.SelfAndAncestors(pid).Contains(pane.Pid))
                throw new SemException($"Le processus claude de « {session.Name} » n'est plus dans cette fenêtre : rien n'a été envoyé.");
        }
        return pane;
    }

    private void EnsureDashboard()
    {
        if (_control is not { Enabled: true }) return;
        try { _control.EnsureDashboardWindow(); }
        catch (SemException) { /* le poste de pilotage est un confort : ne bloque jamais une bascule ni une création */ }
    }

    private string OpenWindow(string slug, string dir, IReadOnlyList<string> command, string? semName, string? attachId = null, string? sessionId = null)
    {
        // Dernier garde-fou, quel que soit le chemin qui arrive ici : une fenêtre existe-t-elle déjà pour cette session ?
        if ((attachId != null || sessionId != null)
            && WindowMatcher.Find(_backend.SessionsOnly(), attachId, sessionId ?? "") is { } already)
        {
            if (already.Exited) _backend.Restart(already.Id);
            return already.Target;
        }

        // Le nom de la fenêtre est celui de la session (@sem-name) ; à défaut, le slug du dossier.
        EnsureDashboard(); // la session sem a toujours son tableau de bord en fenêtre 0 : les sessions Claude viennent après
        var existing = _backend.List().Where(p => p.Group == _options.TmuxSession).Select(p => p.Title);
        var name = Slug.Unique(string.IsNullOrWhiteSpace(semName) ? slug : Slug.WindowName(semName), existing);
        var target = _backend.Create(new HostedSessionSpec(_options.TmuxSession, name, dir, command));
        // Nom voulu, mémorisé dans la fenêtre : Claude Code peut enregistrer un autre nom (agent par défaut).
        if (!string.IsNullOrWhiteSpace(semName))
        {
            _backend.SetMetadata(target, HostedMetadata.DisplayName, semName.Trim());
            _backend.SetMetadata(target, HostedMetadata.DisplayNameSince, _nowMs().ToString()); // date de pose : un renommage postérieur de Claude l'emporte
        }
        // Identité de la session affichée : évite d'ouvrir une deuxième fenêtre pour la même session.
        if (!string.IsNullOrWhiteSpace(attachId)) _backend.SetMetadata(target, HostedMetadata.AttachId, attachId);
        if (!string.IsNullOrWhiteSpace(sessionId)) _backend.SetMetadata(target, HostedMetadata.SessionId, sessionId);
        return target;
    }
}
