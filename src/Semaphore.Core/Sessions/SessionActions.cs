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

/// <summary>Actions sur les sessions : créer, basculer, envoyer du texte. Toutes passent par tmux.</summary>
public sealed class SessionActions
{
    public static readonly IReadOnlyList<string> Efforts = ["low", "medium", "high", "xhigh", "max"];
    public static readonly IReadOnlyList<string> PermissionModes = ["acceptEdits", "auto", "bypassPermissions", "manual", "dontAsk", "plan"];

    private readonly ITmux _tmux;
    private readonly SemOptions _options;
    private readonly Func<string?> _locateClaude;
    private readonly IProcessTable? _processes;
    private readonly TrustChecker? _trust;

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "fish", "dash", "ksh", "tcsh", "csh", "-sh", "-bash", "-zsh"
    };

    /// <param name="processes">Si fourni, permet de revérifier avant chaque envoi que le panneau héberge bien le processus claude.</param>
    public SessionActions(ITmux tmux, SemOptions options, Func<string?>? locateClaude = null, IProcessTable? processes = null, TrustChecker? trust = null)
    {
        _tmux = tmux;
        _options = options;
        _locateClaude = locateClaude ?? (() => ExecutableLocator.Find("claude"));
        _processes = processes;
        _trust = trust;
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
        var isPath = candidate.Contains('/') || candidate.StartsWith('.');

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
        return OpenWindow(Slug.ForDirectory(session.Cwd), dir, command, session.Name);
    }

    /// <summary>Bascule le terminal sur la session (la rouvre dans tmux au besoin).</summary>
    public void Go(SessionView session) => _tmux.Go(EnsureWindow(session));

    public void GoToWindow(string target) => _tmux.Go(target);

    /// <summary>
    /// Écrit dans la session. Refusé si elle attend une réponse (sauf <paramref name="allowWaiting"/>) ou si le panneau
    /// n'est plus celui de claude (revérifié ici, juste avant l'envoi).
    /// </summary>
    public void Send(SessionView session, string text, bool allowWaiting = false) => Deliver(session, text, allowWaiting, clearInputFirst: false);

    public void Compact(SessionView session, string? instructions, bool allowWaiting = false) =>
        Deliver(session, string.IsNullOrWhiteSpace(instructions) ? "/compact" : "/compact " + instructions.Trim(), allowWaiting, clearInputFirst: true);

    public void Clear(SessionView session, bool allowWaiting = false) => Deliver(session, "/clear", allowWaiting, clearInputFirst: true);

    private void Deliver(SessionView session, string text, bool allowWaiting, bool clearInputFirst)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new SemException("Le message est vide.");
        if (session.State == SessionState.Finished)
            throw new SemException($"« {session.Name} » est terminée : rouvre-la d'abord avec « sem go {session.Id} » avant de lui écrire.");
        if (session.TmuxPaneId is null)
            throw new SemException($"« {session.Name} » n'est pas dans tmux : impossible de lui écrire. Ouvre-la d'abord avec « sem go {session.Id} ».");
        if (session.State == SessionState.WaitingInput && !allowWaiting)
            throw new SemException($"« {session.Name} » attend une réponse (autorisation ou question) : ton texte serait pris pour cette réponse. Confirme explicitement (--yes).");

        var pane = VerifyPane(session);
        _tmux.SendLine(pane.PaneId, text, clearInputFirst);
    }

    /// <summary>Revérifie, avec des données fraîches, que le panneau visé héberge toujours la session et peut recevoir du texte.</summary>
    private TmuxPane VerifyPane(SessionView session)
    {
        var pane = _tmux.ListPanes().FirstOrDefault(p => p.PaneId == session.TmuxPaneId)
                   ?? throw new SemException($"La fenêtre de « {session.Name} » n'existe plus : rien n'a été envoyé.");
        if (pane.InMode)
            throw new SemException($"La fenêtre de « {session.Name} » est en mode copie/défilement : quitte-le (q) puis réessaie.");
        if (pane.CurrentCommand is { } cmd && Shells.Contains(cmd))
            throw new SemException($"La fenêtre de « {session.Name} » exécute un shell ({cmd}) et non claude : rien n'a été envoyé.");

        if (_processes != null && session.Pid is { } pid)
        {
            var tree = _processes.Snapshot();
            if (!tree.Exists(pid) || !tree.StartMatches(pid, session.ProcStart) || !tree.SelfAndAncestors(pid).Contains(pane.PanePid))
                throw new SemException($"Le processus claude de « {session.Name} » n'est plus dans cette fenêtre : rien n'a été envoyé.");
        }
        return pane;
    }

    private string OpenWindow(string slug, string dir, IReadOnlyList<string> command, string? semName)
    {
        var existing = _tmux.ListPanes().Where(p => p.Session == _options.TmuxSession).Select(p => p.WindowName);
        var name = Slug.Unique(slug, existing);
        var target = _tmux.CreateWindow(_options.TmuxSession, name, dir, command);
        // Nom voulu, mémorisé dans la fenêtre : Claude Code peut enregistrer un autre nom (agent par défaut).
        if (!string.IsNullOrWhiteSpace(semName)) _tmux.SetWindowOption(target, "@sem-name", semName.Trim());
        return target;
    }
}
