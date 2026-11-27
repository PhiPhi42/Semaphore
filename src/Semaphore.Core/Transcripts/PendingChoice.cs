namespace Semaphore.Core.Transcripts;

/// <summary>Une option d'une question à choix (<c>AskUserQuestion</c>).</summary>
public sealed record AskOption(string Label, string? Description);

/// <summary>
/// Question à choix posée par l'outil <c>AskUserQuestion</c> et pas encore répondue (tool_use sans tool_result dans la transcription).
/// Seul le cas simple (une question, choix unique) peut être répondu depuis le tableau de bord ; le reste s'ouvre dans la session.
/// </summary>
/// <param name="ToolUseId">Identifiant du tool_use : sert à vérifier, juste avant l'envoi, que la question est toujours en attente.</param>
/// <param name="QuestionCount">Nombre de questions du tool_use (la première est décrite ici).</param>
public sealed record PendingChoice(
    string ToolUseId, DateTimeOffset? At, string? Header, string Question, IReadOnlyList<AskOption> Options, bool MultiSelect, int QuestionCount)
{
    /// <summary>Options numérotées de 1 à 9 au plus : au-delà, on ne devine pas la position (« Autre » est ajouté par Claude Code en fin de liste).</summary>
    public const int MaxOptions = 9;

    /// <summary>Choix unique, une seule question : réponse possible par flèche bas × (n − 1) puis Entrée.</summary>
    public bool IsSupported => QuestionCount == 1 && !MultiSelect && Options.Count is >= 1 and <= MaxOptions;
}

/// <summary>Lien vers un artefact claude.ai relevé dans une transcription.</summary>
/// <param name="Title">Titre quand le lien est écrit sous la forme <c>[titre](url)</c>, sinon null.</param>
public sealed record ArtifactLink(string Id, string Url, string? Title)
{
    public string Label => string.IsNullOrWhiteSpace(Title) ? Id : Title!;
}
