namespace Semaphore.Core.Transcripts;

/// <summary>
/// Cache des transcriptions analysées : un fichier n'est relu que s'il a changé
/// (taille/date), et seulement à partir du dernier offset lu.
/// </summary>
public sealed class TranscriptCache
{
    private readonly Dictionary<string, TranscriptState> _states = new(StringComparer.Ordinal);

    public TranscriptState Get(string path)
    {
        if (!_states.TryGetValue(path, out var state))
        {
            state = new TranscriptState(path);
            _states[path] = state;
        }

        var info = new FileInfo(path);
        if (!info.Exists) throw new SemException($"Transcription introuvable : {path}");
        if (info.Length == state.Length && info.LastWriteTimeUtc == state.LastWriteUtc) return state;

        if (info.Length < state.Offset) state.Reset(); // fichier réécrit
        try
        {
            state.Offset = JsonlTail.Read(path, state.Offset, line => TranscriptParser.Apply(state, line));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            state.Reset(); // pas de compteurs partiels : le prochain appel relit tout le fichier
            throw;
        }
        state.Length = info.Length;
        state.LastWriteUtc = info.LastWriteTimeUtc;
        return state;
    }
}
