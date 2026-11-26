namespace Semaphore.Core.Transcripts;

/// <summary>Retrouve le fichier de transcription d'une session par son identifiant.</summary>
public sealed class TranscriptLocator
{
    private readonly ClaudePaths _paths;
    private readonly Dictionary<string, string> _known = new(StringComparer.Ordinal);

    public TranscriptLocator(ClaudePaths paths) => _paths = paths;

    public string? Find(string sessionId)
    {
        if (!IsSafeId(sessionId)) return null;
        if (_known.TryGetValue(sessionId, out var cached) && File.Exists(cached)) return cached;

        if (!Directory.Exists(_paths.ProjectsDir)) return null;
        foreach (var dir in Directory.EnumerateDirectories(_paths.ProjectsDir))
        {
            var candidate = Path.Combine(dir, sessionId + ".jsonl");
            if (!File.Exists(candidate)) continue;
            _known[sessionId] = candidate;
            return candidate;
        }
        return null;
    }

    /// <summary>Dossier des sous-agents d'une session, à partir du chemin de sa transcription.</summary>
    public static string SubagentsDir(string transcriptPath) =>
        Path.Combine(Path.GetDirectoryName(transcriptPath)!, Path.GetFileNameWithoutExtension(transcriptPath), "subagents");

    // Empêche toute traversée de chemin : seuls lettres, chiffres, tirets et soulignés.
    private static bool IsSafeId(string id) =>
        id.Length is > 0 and <= 80 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
