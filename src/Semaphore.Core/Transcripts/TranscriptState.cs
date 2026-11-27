namespace Semaphore.Core.Transcripts;

/// <summary>Un tour = une question de l'utilisateur et les tokens consommés par les réponses qui suivent.</summary>
public sealed class Turn
{
    public string? Question { get; init; }
    public DateTimeOffset? At { get; init; }
    public TokenCounts Tokens { get; set; }
    public int Calls { get; set; }
}

/// <summary>État agrégé d'une transcription (session principale ou sous-agent). Mis à jour de façon incrémentale.</summary>
public sealed class TranscriptState
{
    internal long Offset;
    internal long Length;
    internal DateTime LastWriteUtc;
    internal readonly HashSet<string> SeenMessages = new();
    internal readonly HashSet<string> SeenToolUses = new();

    public string Path { get; }
    public string? Model { get; internal set; }

    /// <summary>Usage du dernier message assistant (donne la taille du contexte courant).</summary>
    public TokenCounts LastUsage { get; internal set; }

    public TokenCounts Totals { get; internal set; }
    public int Calls { get; internal set; }
    public List<Turn> Turns { get; } = new();
    public Dictionary<string, int> Tools { get; } = new(StringComparer.Ordinal);
    public DateTimeOffset? FirstAt { get; internal set; }
    public DateTimeOffset? LastAt { get; internal set; }
    public string? LastAssistantText { get; internal set; }

    /// <summary>Message transmis par l'outil SubagentHandback (rapport final d'un sous-agent), s'il existe.</summary>
    public string? HandbackReport { get; internal set; }

    public string? LastStopReason { get; internal set; }

    /// <summary>Horodatage de la dernière entrée utilisateur ou assistant, résultats d'outils compris : sert à savoir si la session a avancé depuis une demande de permission.</summary>
    public DateTimeOffset? LastEntryAt { get; internal set; }

    /// <summary>Question <c>AskUserQuestion</c> en attente de réponse (tool_use sans tool_result), ou null.</summary>
    public PendingChoice? PendingChoice { get; internal set; }

    internal string? PendingChoiceMessageId;

    /// <summary>Artefacts claude.ai cités dans la session, dans l'ordre de première apparition.</summary>
    public List<ArtifactLink> Artifacts { get; } = new();

    internal void NoteEntry(DateTimeOffset at)
    {
        if (LastEntryAt is null || at > LastEntryAt) LastEntryAt = at;
    }

    /// <summary>Ajoute un artefact ; un doublon (même identifiant) ne fait que compléter son titre.</summary>
    internal void AddArtifact(ArtifactLink link)
    {
        var index = Artifacts.FindIndex(a => a.Id == link.Id);
        if (index < 0) Artifacts.Add(link);
        else if (Artifacts[index].Title is null && link.Title is not null) Artifacts[index] = Artifacts[index] with { Title = link.Title };
    }

    public TranscriptState(string path) => Path = path;

    public IEnumerable<Turn> QuestionTurns => Turns.Where(t => t.Question != null);

    public string? FirstQuestion => Turns.FirstOrDefault(t => t.Question != null)?.Question;
    public string? LastQuestion => Turns.LastOrDefault(t => t.Question != null)?.Question;

    public TimeSpan? Duration => FirstAt is { } a && LastAt is { } b ? b - a : null;

    /// <summary>Rapport final : message de SubagentHandback, sinon dernier texte de l'assistant.</summary>
    public string? Report => HandbackReport ?? LastAssistantText;

    internal void Reset()
    {
        Offset = 0;
        Length = 0;
        SeenMessages.Clear();
        SeenToolUses.Clear();
        Model = null;
        LastUsage = default;
        Totals = default;
        Calls = 0;
        Turns.Clear();
        Tools.Clear();
        FirstAt = LastAt = null;
        LastAssistantText = HandbackReport = LastStopReason = null;
        LastEntryAt = null;
        PendingChoice = null;
        PendingChoiceMessageId = null;
        Artifacts.Clear();
    }
}
