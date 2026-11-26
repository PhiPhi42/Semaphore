using Semaphore.Core.Processes;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;

namespace Semaphore.Core.Sessions;

/// <summary>Assemble toutes les sources (fichiers de session, claude agents, tmux, transcriptions) en <see cref="SessionView"/>.</summary>
public sealed class SessionCatalog
{
    private readonly SessionFileReader _files;
    private readonly AgentsClient _agents;
    private readonly ITmux _tmux;
    private readonly IProcessTable _processes;
    private readonly TranscriptLocator _locator;
    private readonly TranscriptCache _cache;
    private readonly SubagentReader _subagents;
    private readonly SemOptions _options;

    public SessionCatalog(
        SessionFileReader files, AgentsClient agents, ITmux tmux, IProcessTable processes,
        TranscriptLocator locator, TranscriptCache cache, SubagentReader subagents, SemOptions options)
    {
        _files = files;
        _agents = agents;
        _tmux = tmux;
        _processes = processes;
        _locator = locator;
        _cache = cache;
        _subagents = subagents;
        _options = options;
    }

    /// <summary>Message d'avertissement éventuel (claude agents indisponible, tmux absent…).</summary>
    public string? Warning => _agents.LastError;

    public IReadOnlyList<SessionView> Load()
    {
        var tree = _processes.Snapshot();
        var panes = _tmux.ListPanes();
        var panesByPid = new Dictionary<int, TmuxPane>();
        foreach (var pane in panes) panesByPid[pane.PanePid] = pane;

        var agents = _agents.List().ToDictionary(a => a.SessionId, StringComparer.OrdinalIgnoreCase);
        var views = new List<SessionView>();
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in _files.ReadAll())
        {
            if (!tree.Exists(file.Pid)) continue; // processus disparu : fichier orphelin
            if (!handled.Add(file.SessionId)) continue;
            agents.TryGetValue(file.SessionId, out var agent);
            views.Add(Build(file.SessionId, file, agent, alive: true, FindPane(tree, panesByPid, file.Pid)));
        }

        // Sessions connues de claude mais sans processus vivant (en arrière-plan, terminées…) : toujours visibles.
        foreach (var agent in agents.Values)
        {
            if (!handled.Add(agent.SessionId)) continue;
            var alive = agent.Pid is { } pid && tree.Exists(pid);
            views.Add(Build(agent.SessionId, null, agent, alive, alive ? FindPane(tree, panesByPid, agent.Pid!.Value) : null));
        }

        return views
            .OrderBy(v => v.InTmux ? 0 : 1)
            .ThenBy(v => v.TmuxTarget, StringComparer.Ordinal)
            .ThenByDescending(v => v.UpdatedAt ?? v.StartedAt)
            .ToList();
    }

    /// <summary>Retrouve une session par id court, préfixe de sessionId, nom de fenêtre ou partie du nom.</summary>
    public SessionView Find(string key) => SessionResolver.Resolve(Load(), key);

    /// <summary>Premier panneau tmux ancêtre du processus (le pane_pid est le shell ou claude lui-même).</summary>
    private static TmuxPane? FindPane(ProcessTree tree, Dictionary<int, TmuxPane> panesByPid, int pid)
    {
        foreach (var ancestor in tree.SelfAndAncestors(pid))
            if (panesByPid.TryGetValue(ancestor, out var pane)) return pane;
        return null;
    }

    private SessionView Build(string sessionId, SessionFile? file, AgentEntry? agent, bool alive, TmuxPane? pane)
    {
        var cwd = file?.Cwd ?? agent?.Cwd;
        var kind = file?.Kind ?? agent?.Kind;
        var name = FirstNonEmpty(file?.Name, agent?.Name) ?? Slug.ForDirectory(cwd);

        TranscriptState? stats = null;
        string? transcript = _locator.Find(sessionId);
        if (transcript != null)
        {
            try { stats = _cache.Get(transcript); }
            catch (Exception ex) when (ex is IOException or SemException or UnauthorizedAccessException) { }
        }

        var (active, total) = transcript != null ? _subagents.Count(transcript) : (0, 0);
        var context = stats?.LastUsage.Context ?? 0;

        return new SessionView
        {
            Id = sessionId[..Math.Min(8, sessionId.Length)],
            SessionId = sessionId,
            Name = name,
            Cwd = cwd,
            Kind = kind,
            State = SessionStateMapper.Map(agent?.State, file?.Status ?? agent?.Status),
            Pid = file?.Pid ?? agent?.Pid,
            Alive = alive,
            TmuxTarget = pane?.WindowTarget,
            TmuxPaneId = pane?.PaneId,
            WindowName = pane?.WindowName,
            Model = stats?.Model,
            ContextTokens = context,
            ContextMax = _options.ContextMaxFor(stats?.Model, context),
            Tokens = stats?.Totals ?? default,
            AgentsActive = active,
            AgentsTotal = total,
            LastQuestion = stats?.LastQuestion,
            StartedAt = file?.StartedAt,
            UpdatedAt = file?.UpdatedAt ?? stats?.LastAt,
            TranscriptPath = transcript
        };
    }

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

/// <summary>Traduit l'état fourni par <c>claude agents</c> (prioritaire) ou le <c>status</c> du fichier de session.</summary>
public static class SessionStateMapper
{
    public static SessionState Map(string? agentState, string? status)
    {
        var value = !string.IsNullOrWhiteSpace(agentState) ? agentState : status;
        if (string.IsNullOrWhiteSpace(value)) return SessionState.Idle;
        value = value.ToLowerInvariant();
        if (value.Contains("block") || value.Contains("wait") || value.Contains("input") || value.Contains("permission"))
            return SessionState.WaitingInput;
        if (value.Contains("work") || value.Contains("busy") || value.Contains("run") || value.Contains("active"))
            return SessionState.Running;
        return SessionState.Idle;
    }
}
