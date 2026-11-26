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

    public SessionActions(ITmux tmux, SemOptions options, Func<string?>? locateClaude = null)
    {
        _tmux = tmux;
        _options = options;
        _locateClaude = locateClaude ?? (() => ExecutableLocator.Find("claude"));
    }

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

    /// <summary>Ouvre une nouvelle fenêtre tmux qui lance claude. Renvoie la cible <c>session:index</c>.</summary>
    public string CreateSession(NewSessionRequest request)
    {
        var dir = ResolveProjectDirectory(request.Project);
        var claudeArgs = BuildClaudeArguments(request);
        var claude = _locateClaude() ?? throw new SemException("claude est introuvable dans le PATH.");
        var slug = Slug.ForDirectory(dir);
        if (!string.IsNullOrWhiteSpace(request.Worktree)) slug = Slug.Of($"{slug}-{request.Worktree}");
        return OpenWindow(slug, dir, [claude, .. claudeArgs]);
    }

    /// <summary>Renvoie la cible tmux de la session ; l'ouvre dans une nouvelle fenêtre si elle n'est pas dans tmux.</summary>
    public string EnsureWindow(SessionView session)
    {
        if (session.TmuxTarget != null) return session.TmuxTarget;

        var claude = _locateClaude() ?? throw new SemException("claude est introuvable dans le PATH.");
        List<string> command;
        if (session.Alive && session.IsBackground)
        {
            command = [claude, "attach", session.Id];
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
        return OpenWindow(Slug.ForDirectory(session.Cwd), dir, command);
    }

    /// <summary>Bascule le terminal sur la session (la rouvre dans tmux au besoin).</summary>
    public void Go(SessionView session) => _tmux.Go(EnsureWindow(session));

    public void GoToWindow(string target) => _tmux.Go(target);

    public void Send(SessionView session, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new SemException("Le message est vide.");
        if (session.TmuxPaneId is null)
            throw new SemException($"« {session.Name} » n'est pas dans tmux : impossible de lui écrire. Ouvre-la d'abord avec « sem go {session.Id} ».");
        _tmux.SendLine(session.TmuxPaneId, text);
    }

    public void Compact(SessionView session, string? instructions) =>
        Send(session, string.IsNullOrWhiteSpace(instructions) ? "/compact" : "/compact " + instructions.Trim());

    public void Clear(SessionView session) => Send(session, "/clear");

    private string OpenWindow(string slug, string dir, IReadOnlyList<string> command)
    {
        var existing = _tmux.ListPanes().Where(p => p.Session == _options.TmuxSession).Select(p => p.WindowName);
        var name = Slug.Unique(slug, existing);
        return _tmux.CreateWindow(_options.TmuxSession, name, dir, command);
    }
}
