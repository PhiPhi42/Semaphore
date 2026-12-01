using Semaphore.Core.Hooks;
using Semaphore.Core.Transcripts;

namespace Semaphore.Core.Sessions;

public enum SessionState
{
    Running,
    WaitingInput,
    Idle,

    /// <summary>Session en arrière-plan arrêtée (connue de <c>claude agents --all</c>, sans processus) ; on la rouvre avec <c>claude attach</c>.</summary>
    Finished
}

/// <summary>Contenu de <c>~/.claude/sessions/&lt;pid&gt;.json</c>.</summary>
public sealed record SessionFile(
    int Pid,
    string SessionId,
    string? Cwd,
    string? Name,
    string? Kind,
    string? Status,
    DateTimeOffset? StartedAt,
    DateTimeOffset? UpdatedAt,
    string? ProcStart = null,
    string? JobId = null,
    string? NameSource = null,
    long? NameSince = null,
    bool HasFormerNames = false);

/// <summary>Entrée de <c>claude agents --json</c>.</summary>
public sealed record AgentEntry(
    string Id,
    string SessionId,
    string? Cwd,
    string? Kind,
    string? Name,
    string? State,
    string? Status,
    int? Pid);

/// <summary>Vue consolidée d'une session Claude Code.</summary>
public sealed record SessionView
{
    /// <summary>Identifiant court (8 premiers caractères du sessionId).</summary>
    public required string Id { get; init; }

    public required string SessionId { get; init; }

    /// <summary>Identifiant de job claude (celui de <c>claude agents</c>, attendu par <c>claude attach</c>), s'il est connu.</summary>
    public string? JobId { get; init; }

    /// <summary>Date de démarrage du processus telle qu'écrite dans le fichier de session (détecte un pid réutilisé).</summary>
    public string? ProcStart { get; init; }

    /// <summary>Origine du nom (<c>user</c>, <c>peer</c>, <c>derived</c>…) : un nom « derived » est un nom automatique.</summary>
    public string? NameSource { get; init; }

    /// <summary>Le nom affiché est celui de Claude Code (renommage de l'utilisateur) et non le nom mémorisé dans la fenêtre tmux.</summary>
    public bool NameFromClaude { get; init; }

    /// <summary>Valeur de <c>@sem-name</c> sur la fenêtre tmux, si elle existe.</summary>
    public string? WindowSemName { get; init; }

    public required string Name { get; init; }
    public string? Cwd { get; init; }
    public string? Kind { get; init; }
    public SessionState State { get; init; }
    public int? Pid { get; init; }

    /// <summary>Le processus claude tourne encore.</summary>
    public bool Alive { get; init; }

    /// <summary>Fenêtre tmux qui héberge la session (null = hors tmux).</summary>
    public string? TmuxTarget { get; init; }

    public string? TmuxPaneId { get; init; }

    /// <summary>La fenêtre a été trouvée par son contenu (<c>claude attach</c>/<c>--resume</c> dédié) et non par l'arbre de processus.</summary>
    public bool TmuxViaWindow { get; init; }
    public string? WindowName { get; init; }

    public string? Model { get; init; }
    public long ContextTokens { get; init; }
    public long ContextMax { get; init; }
    public TokenCounts Tokens { get; init; }
    public int AgentsActive { get; init; }
    public int AgentsTotal { get; init; }
    public string? LastQuestion { get; init; }

    /// <summary>Ligne d'activité du démon (state.json : <c>detail</c>), sessions bg.</summary>
    public string? Detail { get; init; }

    /// <summary>Action humaine attendue (state.json : <c>needs</c>) quand la session est bloquée.</summary>
    public string? Needs { get; init; }

    /// <summary>Dernier résultat (state.json : <c>output.result</c>).</summary>
    public string? Result { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? TranscriptPath { get; init; }

    /// <summary>Question à choix (<c>AskUserQuestion</c>) en attente de réponse, d'après la transcription.</summary>
    public PendingChoice? Choice { get; init; }

    /// <summary>Attente signalée par un hook de Claude Code (permission, invite) et pas encore dépassée par la transcription.</summary>
    public PendingRequest? Request { get; init; }

    /// <summary>Artefacts claude.ai cités dans la session.</summary>
    public IReadOnlyList<ArtifactLink> Artifacts { get; init; } = [];

    /// <summary>Dernière réponse textuelle de Claude (tronquée à 4 000 caractères) : la question en texte libre qu'il pose en fin de tour.</summary>
    public string? LastReply { get; init; }

    /// <summary>La session attend une réponse à une autorisation ou à une question : un texte envoyé serait pris pour cette réponse.</summary>
    public bool IsWaitingForAnswer => State == SessionState.WaitingInput || Choice != null || Request is { Kind: PendingKind.Permission };

    /// <summary>Résumé de ce que la session attend (question à choix, permission, invite) ; null s'il n'y a rien de précis.</summary>
    public string? AttentionSummary =>
        Choice is { } c ? "question : " + (string.IsNullOrWhiteSpace(c.Question) ? c.Header ?? "choix" : c.Question)
        : Request?.Summary;

    public bool InTmux => TmuxTarget != null;

    public double ContextPercent => ContextMax <= 0 ? 0 : Math.Min(100.0, 100.0 * ContextTokens / ContextMax);

    /// <summary>Session lancée en arrière-plan (<c>claude --bg</c>), qu'on rejoint avec <c>claude attach</c>.</summary>
    public bool IsBackground => IsBackgroundKind(Kind);

    /// <summary>Vrai si ce <c>kind</c> (fichier de session ou <c>claude agents</c>) désigne une session en arrière-plan.</summary>
    public static bool IsBackgroundKind(string? kind) =>
        kind != null && (kind.Equals("bg", StringComparison.OrdinalIgnoreCase) || kind.StartsWith("background", StringComparison.OrdinalIgnoreCase));

    /// <summary>Nom de projet court, utilisé pour la désignation et le nom de fenêtre.</summary>
    public string Project => Slug.ForDirectory(Cwd);
}
