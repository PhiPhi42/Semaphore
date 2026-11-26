using System.Text.Json;
using Semaphore.Core.Transcripts;

namespace Semaphore.Core.Sessions;

/// <summary>Contenu utile de <c>~/.claude/jobs/&lt;jobId&gt;/state.json</c> (tous les champs sont facultatifs).</summary>
public sealed record JobState(string? State, string? Detail, string? Needs, string? Result);

/// <summary>
/// Lit l'état d'une session bg tenu par le démon de Claude Code. Cache par date de modification ; un fichier absent,
/// illisible ou en cours d'écriture est ignoré silencieusement.
/// </summary>
public sealed class JobStateReader
{
    private readonly ClaudePaths _paths;
    private readonly Dictionary<string, (DateTime WriteUtc, long Length, JobState? State)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public JobStateReader(ClaudePaths paths) => _paths = paths;

    public JobState? Read(string? jobId)
    {
        if (string.IsNullOrEmpty(jobId) || !jobId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        var path = Path.Combine(_paths.Home, "jobs", jobId, "state.json");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (_cache.TryGetValue(jobId, out var cached) && cached.WriteUtc == info.LastWriteTimeUtc && cached.Length == info.Length)
                return cached.State;

            var state = Parse(File.ReadAllBytes(path));
            if (state != null) _cache[jobId] = (info.LastWriteTimeUtc, info.Length, state);
            return state ?? (cached.State);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static JobState? Parse(byte[] json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? result = null;
            if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object)
                result = AsText(output, "result");

            return new JobState(
                TranscriptParser.GetString(root, "state"),
                AsText(root, "detail"),
                AsText(root, "needs"),
                result);
        }
        catch (JsonException)
        {
            return null; // en cours d'écriture
        }
    }

    // Texte si la valeur est une chaîne ; sinon JSON brut (le format de « needs » n'est pas garanti).
    private static string? AsText(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var v)) return null;
        var text = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => v.GetRawText()
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
