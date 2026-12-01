using Semaphore.Core.Hooks;
using Semaphore.Core.Processes;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;

namespace Semaphore.Core.Sessions;

/// <summary>Assemble toutes les sources (fichiers de session, claude agents, tmux, transcriptions) en <see cref="SessionView"/>.</summary>
public sealed class SessionCatalog : IPendingProbe
{
    private readonly SessionFileReader _files;
    private readonly AgentsClient _agents;
    private readonly ISessionBackend _backend;
    private readonly IProcessTable _processes;
    private readonly TranscriptLocator _locator;
    private readonly TranscriptCache _cache;
    private readonly SubagentReader _subagents;
    private readonly SemOptions _options;
    private readonly JobStateReader? _jobs;
    private readonly PendingStore? _pending;

    // Le tableau de bord et le panneau d'attache (fil de fond, qui peut survivre un instant à l'attache) lisent le catalogue ; AgentsClient et
    // TranscriptCache ne sont pas faits pour des lectures simultanées : les lectures sont sérialisées.
    private readonly object _gate = new();

    public SessionCatalog(
        SessionFileReader files, AgentsClient agents, ISessionBackend backend, IProcessTable processes,
        TranscriptLocator locator, TranscriptCache cache, SubagentReader subagents, SemOptions options,
        JobStateReader? jobs = null, PendingStore? pending = null)
    {
        _jobs = jobs;
        _pending = pending;
        _files = files;
        _agents = agents;
        _backend = backend;
        _processes = processes;
        _locator = locator;
        _cache = cache;
        _subagents = subagents;
        _options = options;
    }

    /// <summary>Message d'avertissement éventuel (claude agents indisponible, tmux absent…).</summary>
    public string? Warning => _agents.LastError;

    /// <summary>Toutes les sessions, avec transcriptions et état fourni par <c>claude agents</c>.</summary>
    public IReadOnlyList<SessionView> Load() => LoadWhere(null, null);

    /// <summary>Âge toléré de <c>claude agents</c> pour le panneau d'attache : l'état vient des fichiers de session et des transcriptions, cet appel (~0,5 s, plus sous Windows) est rare.</summary>
    public static readonly TimeSpan PanelAgentsMaxAge = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Comme <see cref="Load"/>, limité aux sessions hébergées dans ces fenêtres (<see cref="SessionView.TmuxTarget"/>) : seules celles-là sont complétées
    /// (transcription, agents), ce qui évite de relire toutes les transcriptions pour un panneau qui n'en montre que quelques-unes.
    /// </summary>
    public IReadOnlyList<SessionView> LoadForTargets(IReadOnlyCollection<string> targets) =>
        LoadWhere(v => v.TmuxTarget is { } t && targets.Contains(t), PanelAgentsMaxAge);

    private IReadOnlyList<SessionView> LoadWhere(Func<SessionView, bool>? keep, TimeSpan? agentsMaxAge)
    {
        lock (_gate) return LoadLocked(keep, agentsMaxAge);
    }

    private IReadOnlyList<SessionView> LoadLocked(Func<SessionView, bool>? keep, TimeSpan? agentsMaxAge = null)
    {
        var agents = new Dictionary<string, AgentEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in _agents.List(includeAll: true, maxAge: agentsMaxAge)) agents[agent.SessionId] = agent; // doublon : le dernier gagne

        // claude agents fait foi : une session bg qu'il ne connaît pas est une réserve du démon (bg-spare), jamais affichée.
        // Sans résultat de claude agents (indisponible, jamais obtenu), on ne peut pas conclure : on affiche tout.
        var known = _agents.HasData(includeAll: true);
        var agentIds = new HashSet<string>(agents.Values.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);

        return LoadCore(agents)
            .Where(v => !(known && IsSpare(v, agents, agentIds)) && (keep is null || keep(v)))
            .Select(v => Enrich(v, agents.GetValueOrDefault(v.SessionId)))
            .ToList();
    }

    /// <summary>Session vivante (fichier de session présent) affichée dans cette fenêtre tmux, ou null. Résolution légère.</summary>
    public SessionView? FindReadyInWindow(string windowTarget)
    {
        lock (_gate) return LoadCore(new Dictionary<string, AgentEntry>()).FirstOrDefault(v => v.Alive && v.TmuxTarget == windowTarget);
    }

    private static bool IsSpare(SessionView v, IReadOnlyDictionary<string, AgentEntry> agents, HashSet<string> agentIds) =>
        v.IsBackground && !agents.ContainsKey(v.SessionId) && (v.JobId == null || !agentIds.Contains(v.JobId));

    /// <summary>
    /// Résolution légère d'une session (id court, préfixe de sessionId, nom…) : fichiers de session et tmux seulement,
    /// sans transcription. <c>claude agents</c> n'est appelé que si la clé n'est pas trouvée parmi les sessions vivantes.
    /// La vue renvoyée n'a donc ni contexte ni tokens ; voir <see cref="FindDetailed"/>.
    /// </summary>
    public SessionView Find(string key)
    {
        lock (_gate) return FindLocked(key);
    }

    private SessionView FindLocked(string key)
    {
        var lite = LoadCore(new Dictionary<string, AgentEntry>());
        if (SessionResolver.TryResolve(lite, key) is { } found) return found;

        var all = LoadLocked(null); // la clé peut désigner une session connue seulement de claude agents
        return SessionResolver.Resolve(all, key);
    }

    /// <summary>
    /// Comme <see cref="Find"/>, puis complète cette seule session : transcription (contexte, tokens, questions, agents)
    /// et, si <paramref name="agentState"/>, état précis fourni par <c>claude agents</c> (attente de réponse).
    /// </summary>
    public SessionView FindDetailed(string key, bool agentState = true)
    {
        lock (_gate) return FindDetailedLocked(key, agentState);
    }

    private SessionView FindDetailedLocked(string key, bool agentState)
    {
        var session = FindLocked(key);
        var agent = agentState
            ? _agents.List().FirstOrDefault(a => a.SessionId.Equals(session.SessionId, StringComparison.OrdinalIgnoreCase))
            : null;
        return Enrich(session, agent);
    }

    /// <summary>Sessions sans transcription : fichiers de session vivants + sessions connues de claude agents (si fournies) + tmux.</summary>
    private List<SessionView> LoadCore(IReadOnlyDictionary<string, AgentEntry> agents)
    {
        var tree = _processes.Snapshot();
        var panes = _backend.SessionsOnly(); // la fenêtre du tableau de bord n'est pas une session
        var panesByPid = new Dictionary<int, HostedSession>();
        foreach (var pane in panes) panesByPid[pane.Pid] = pane;

        var alive = _files.ReadAll()
            .Where(f => tree.Exists(f.Pid) && tree.StartMatches(f.Pid, f.ProcStart)) // pid disparu ou réutilisé : fichier orphelin
            .GroupBy(f => f.SessionId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        var livePids = new HashSet<int>(alive.Select(f => f.Pid));
        foreach (var agent in agents.Values)
            if (agent.Pid is { } p && tree.Exists(p)) livePids.Add(p);

        var views = new List<SessionView>();
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in alive)
        {
            handled.Add(file.SessionId);
            agents.TryGetValue(file.SessionId, out var agent);
            var jobId = FirstNonEmpty(agent?.Id, file.JobId);
            // Une session bg est un processus du démon, enfant du premier « claude attach » lancé : remonter les ancêtres les rattacherait toutes à cette fenêtre.
            var pane = SessionView.IsBackgroundKind(file.Kind ?? agent?.Kind) ? null : FindPane(tree, panesByPid, livePids, file.Pid);
            var viaWindow = false;
            if (pane == null) (pane, viaWindow) = (LivePaneShowing(panes, jobId, file.SessionId, SessionView.IsBackgroundKind(file.Kind ?? agent?.Kind)), true);
            views.Add(Build(file.SessionId, file, agent, alive: true, pane, viaWindow && pane != null));
        }

        // Sessions connues de claude mais sans processus vivant (en arrière-plan, terminées…) : toujours visibles.
        foreach (var agent in agents.Values)
        {
            if (!handled.Add(agent.SessionId)) continue;
            var isAlive = agent.Pid is { } pid && tree.Exists(pid);
            var apane = isAlive && !SessionView.IsBackgroundKind(agent.Kind) ? FindPane(tree, panesByPid, livePids, agent.Pid!.Value) : null; // bg : voir plus haut
            var aViaWindow = false;
            if (apane == null) (apane, aViaWindow) = (LivePaneShowing(panes, agent.Id, agent.SessionId, SessionView.IsBackgroundKind(agent.Kind)), true);
            var view = Build(agent.SessionId, null, agent, isAlive, apane, aViaWindow && apane != null);
            // Session en arrière-plan arrêtée (plus de processus, état « done », aucune fenêtre) : terminée, rouvrable avec claude attach.
            if (!isAlive && apane == null && view.State == SessionState.Idle) view = view with { State = SessionState.Finished };
            views.Add(view);
        }

        return views
            .OrderBy(v => v.State == SessionState.Finished ? 1 : 0) // les terminées après les sessions vivantes
            .ThenBy(v => v.InTmux ? 0 : 1)
            .ThenBy(v => v.TmuxTarget, StringComparer.Ordinal)
            .ThenByDescending(v => v.UpdatedAt ?? v.StartedAt)
            .ToList();
    }

    /// <summary>
    /// Premier panneau tmux ancêtre du processus (le pane_pid est le shell ou claude lui-même). La remontée s'arrête
    /// dès qu'un ancêtre est le pid d'une autre session vivante : on ne s'accroche pas au panneau d'une autre session.
    /// </summary>
    private static HostedSession? FindPane(ProcessTree tree, Dictionary<int, HostedSession> panesByPid, HashSet<int> livePids, int pid)
    {
        foreach (var ancestor in tree.SelfAndAncestors(pid))
        {
            if (ancestor != pid && livePids.Contains(ancestor)) return null;
            if (panesByPid.TryGetValue(ancestor, out var pane)) return pane;
        }
        return null;
    }

    /// <summary>Fenêtre vivante dédiée à la session (claude attach / --resume), pour les sessions hors de l'arbre de processus d'un panneau.</summary>
    private static HostedSession? LivePaneShowing(IReadOnlyList<HostedSession> panes, string? jobId, string sessionId, bool background) =>
        panes.FirstOrDefault(p => !p.Exited && (background
            ? WindowMatcher.ShowsBackgroundSession(p, jobId, sessionId)
            : WindowMatcher.ShowsSession(p, jobId, sessionId)));

    private SessionView Build(string sessionId, SessionFile? file, AgentEntry? agent, bool alive, HostedSession? pane, bool viaWindow = false)
    {
        var cwd = file?.Cwd ?? agent?.Cwd;
        var kind = file?.Kind ?? agent?.Kind;
        var jobId = FirstNonEmpty(agent?.Id, file?.JobId);
        var decision = SessionNaming.Resolve(pane?.DisplayName, pane?.DisplayNameSince, ClaudeNameOf(file, agent, jobId), Slug.ForDirectory(cwd));
        var name = decision.Name;

        return new SessionView
        {
            Id = sessionId[..Math.Min(8, sessionId.Length)],
            SessionId = sessionId,
            JobId = jobId,
            NameFromClaude = decision.FromClaude,
            WindowSemName = pane?.DisplayName,
            ProcStart = file?.ProcStart,
            NameSource = file?.NameSource,
            Name = name,
            Cwd = cwd,
            Kind = kind,
            State = SessionStateMapper.Map(agent?.State, file?.Status ?? agent?.Status),
            Pid = file?.Pid ?? agent?.Pid,
            Alive = alive,
            TmuxTarget = pane?.Target,
            TmuxPaneId = pane?.Id,
            TmuxViaWindow = viaWindow,
            WindowName = pane?.Title,
            StartedAt = file?.StartedAt,
            UpdatedAt = file?.UpdatedAt
        };
    }

    /// <summary>Ajoute transcription (modèle, contexte, tokens, dernière question), sous-agents et état fourni par claude agents.</summary>
    private SessionView Enrich(SessionView view, AgentEntry? agent)
    {
        TranscriptState? stats = null;
        var transcript = _locator.Find(view.SessionId);
        if (transcript != null)
        {
            try { stats = _cache.Get(transcript); }
            catch (Exception ex) when (ex is IOException or SemException or UnauthorizedAccessException) { }
        }

        var (active, total) = transcript != null ? _subagents.Count(transcript) : (0, 0);
        var context = stats?.LastUsage.Context ?? 0;

        var jobId = view.JobId ?? agent?.Id;
        var job = _jobs?.Read(jobId);

        // Attentes : question à choix (transcription) et demande signalée par un hook, effacée dès que la transcription a avancé.
        var state = view.State != SessionState.Finished && agent?.State != null ? SessionStateMapper.Map(agent.State, agent.Status) : view.State;
        var live = state != SessionState.Finished;
        // Une demande de permission n'existe que si la session est arrêtée sur elle : une session « en cours » a déjà reçu sa réponse (outil long en route,
        // rien n'est encore écrit dans la transcription), répondre enverrait Entrée ou Échap à une session qui travaille.
        var request = live && state != SessionState.Running ? _pending?.Load(view.SessionId) : null;
        if (request != null && Advanced(request, stats, transcript)) request = null;

        return view with
        {
            Choice = live ? stats?.PendingChoice : null,
            Request = request,
            Artifacts = stats is { Artifacts.Count: > 0 } ? stats.Artifacts.ToList() : [],
            LastReply = stats?.LastAssistantText,
            JobId = jobId,
            Detail = job?.Detail,
            Needs = job?.Needs,
            Result = job?.Result,
            State = state,
            Model = stats?.Model,
            ContextTokens = context,
            ContextMax = _options.ContextMaxFor(stats?.Model, context),
            Tokens = stats?.Totals ?? default,
            AgentsActive = active,
            AgentsTotal = total,
            LastQuestion = stats?.LastQuestion,
            UpdatedAt = view.UpdatedAt ?? stats?.LastAt,
            TranscriptPath = transcript
        };
    }

    // ---- IPendingProbe : relecture ponctuelle, juste avant d'envoyer une réponse ------------------------------------------

    public PendingChoice? CurrentChoice(string sessionId)
    {
        lock (_gate) return StateOf(sessionId)?.PendingChoice;
    }

    public SessionState? CurrentState(string sessionId)
    {
        lock (_gate)
        {
            try
            {
                return FindDetailedLocked(sessionId, agentState: true).State;
            }
            catch (SemException)
            {
                return null;
            }
        }
    }

    public PendingRequest? CurrentRequest(string sessionId)
    {
        lock (_gate)
        {
            var request = _pending?.Load(sessionId);
            return request is null || Advanced(request, StateOf(sessionId), _locator.Find(sessionId)) ? null : request;
        }
    }

    /// <summary>
    /// La session a avancé depuis la demande : nouvelle entrée de la transcription principale, ou activité d'un sous-agent (sa demande de permission n'écrit
    /// rien dans la transcription principale tant qu'il n'a pas fini).
    /// </summary>
    private static bool Advanced(PendingRequest request, TranscriptState? stats, string? transcript)
    {
        if (request.IsAnsweredBy(stats?.LastEntryAt)) return true;
        if (transcript is null) return false;
        try
        {
            var dir = TranscriptLocator.SubagentsDir(transcript);
            if (!Directory.Exists(dir)) return false;
            var threshold = (request.At + PendingRequest.Grace).UtcDateTime;
            return Directory.EnumerateFiles(dir, "agent-*.jsonl").Any(f => File.GetLastWriteTimeUtc(f) > threshold);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void ClearRequest(string sessionId) => _pending?.Delete(sessionId);

    private TranscriptState? StateOf(string sessionId)
    {
        var transcript = _locator.Find(sessionId);
        if (transcript is null) return null;
        try
        {
            return _cache.Get(transcript);
        }
        catch (Exception ex) when (ex is IOException or SemException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Nom enregistré par Claude : fichier de session et, pour une session bg, état du démon (source la plus récente).</summary>
    private ClaudeName ClaudeNameOf(SessionFile? file, AgentEntry? agent, string? jobId)
    {
        var fromFile = file is null
            ? new ClaudeName(agent?.Name, null, 0, false)
            : new ClaudeName(FirstNonEmpty(file.Name, agent?.Name), file.NameSource, file.NameSince ?? 0, file.HasFormerNames);
        var job = _jobs?.Read(jobId);
        return job is null || _jobs is null
            ? fromFile
            : SessionNaming.MostRecent(fromFile, new ClaudeName(job.Name, job.NameSource, 0, false), _jobs.LastWriteMs(jobId));
    }

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

/// <summary>Traduit l'état fourni par <c>claude agents</c> (prioritaire) ou le <c>status</c> du fichier de session.</summary>
public static class SessionStateMapper
{
    private static readonly HashSet<string> IdleStates = new(StringComparer.Ordinal)
    {
        "idle", "inactive", "done", "finished", "completed", "stopped", "ended", "exited"
    };

    public static SessionState Map(string? agentState, string? status)
    {
        var value = !string.IsNullOrWhiteSpace(agentState) ? agentState : status;
        if (string.IsNullOrWhiteSpace(value)) return SessionState.Idle;
        value = value.Trim().ToLowerInvariant();

        // Égalité d'abord : « inactive » contient « active » mais n'est pas en cours.
        if (IdleStates.Contains(value)) return SessionState.Idle;
        if (value.Contains("block") || value.Contains("wait") || value.Contains("input") || value.Contains("permission"))
            return SessionState.WaitingInput;
        if (value.Contains("work") || value.Contains("busy") || value.Contains("run") || value.Contains("active"))
            return SessionState.Running;
        return SessionState.Idle;
    }
}
