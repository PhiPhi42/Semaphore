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
    }
}
