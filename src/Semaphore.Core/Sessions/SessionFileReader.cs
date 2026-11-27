using System.Text.Json;
using Semaphore.Core.Processes;
using Semaphore.Core.Transcripts;

namespace Semaphore.Core.Sessions;

/// <summary>Lit les fichiers <c>~/.claude/sessions/&lt;pid&gt;.json</c> des sessions vivantes.</summary>
public sealed class SessionFileReader
{
    private readonly ClaudePaths _paths;

    public SessionFileReader(ClaudePaths paths) => _paths = paths;

    /// <summary>Tous les fichiers de session lisibles (vivantes ou non : le filtrage sur le pid se fait en amont).</summary>
    public IReadOnlyList<SessionFile> ReadAll()
    {
        if (!Directory.Exists(_paths.SessionsDir)) return [];
        var list = new List<SessionFile>();
        foreach (var path in Directory.EnumerateFiles(_paths.SessionsDir, "*.json"))
        {
            var parsed = TryParse(path);
            if (parsed != null) list.Add(parsed);
        }
        return list;
    }

    public SessionFile? TryParse(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return Parse(doc.RootElement, Path.GetFileNameWithoutExtension(path));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null; // fichier en cours d'écriture ou illisible : ignoré
        }
    }

    public static SessionFile? Parse(JsonElement root, string fileStem)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var sessionId = TranscriptParser.GetString(root, "sessionId");
        if (string.IsNullOrEmpty(sessionId)) return null;
        var pid = TranscriptParser.GetLong(root, "pid");
        if (pid <= 0 && !long.TryParse(fileStem, out pid)) return null;

        return new SessionFile(
            (int)pid, sessionId,
            TranscriptParser.GetString(root, "cwd"),
            TranscriptParser.GetString(root, "name"),
            TranscriptParser.GetString(root, "kind"),
            TranscriptParser.GetString(root, "status"),
            FromMillis(TranscriptParser.GetLong(root, "startedAt")),
            FromMillis(TranscriptParser.GetLong(root, "updatedAt")),
            TranscriptParser.GetString(root, "procStart"),
            TranscriptParser.GetString(root, "jobId"),
            TranscriptParser.GetString(root, "nameSource"),
            TranscriptParser.GetLong(root, "nameSince") is > 0 and var since ? since : null,
            root.TryGetProperty("formerNames", out var former) && former.ValueKind == JsonValueKind.Array && former.GetArrayLength() > 0);
    }

    private static DateTimeOffset? FromMillis(long ms) => ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
}

/// <summary>Appelle <c>claude agents --json</c> (résultat mis en cache brièvement : l'appel coûte ~0,5 s).</summary>
public sealed class AgentsClient
{
    private readonly IProcessRunner _runner;
    private readonly TimeProvider _time;
    private readonly TimeSpan _ttl;
    private readonly Func<string?> _locate;
    private sealed class Cache
    {
        public IReadOnlyList<AgentEntry> Items = [];
        public DateTimeOffset At = DateTimeOffset.MinValue;
        public bool HasData; // au moins une réponse valide obtenue (donc un « dernier bon résultat » existe)
    }

    private readonly Cache _plain = new();
    private readonly Cache _all = new();

    public AgentsClient(IProcessRunner runner, TimeProvider time, SemOptions options, Func<string?>? locate = null)
    {
        _runner = runner;
        _time = time;
        _ttl = options.AgentsCacheTtl;
        _locate = locate ?? (() => ExecutableLocator.Find("claude"));
    }

    /// <summary>Vrai si une réponse valide de claude agents a déjà été obtenue (le résultat, même ancien, fait foi).</summary>
    public bool HasData(bool includeAll = false) => (includeAll ? _all : _plain).HasData;

    /// <summary>Dernière erreur rencontrée (affichable), null si tout va bien.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Sessions connues de claude. Avec <paramref name="includeAll"/> (<c>--all</c>), les sessions en arrière-plan arrêtées
    /// sont incluses. Chaque variante a son cache ; un échec garde le dernier bon résultat.
    /// </summary>
    /// <param name="maxAge">Âge toléré du dernier résultat (par défaut le délai de cache habituel) : un appelant moins exigeant (panneau d'attache) évite des appels coûteux.</param>
    public IReadOnlyList<AgentEntry> List(bool includeAll = false, TimeSpan? maxAge = null)
    {
        var cache = includeAll ? _all : _plain;
        var now = _time.GetUtcNow();
        if (now - cache.At < (maxAge is { } tolerated && tolerated > _ttl ? tolerated : _ttl)) return cache.Items;

        cache.At = now;
        var claude = _locate();
        if (claude is null)
        {
            LastError = "claude introuvable dans le PATH.";
            return cache.Items;
        }
        IReadOnlyList<string> args = includeAll ? ["agents", "--json", "--all"] : ["agents", "--json"];
        var result = _runner.Run(claude, args, timeout: TimeSpan.FromSeconds(15));
        if (!result.Success)
        {
            LastError = $"claude agents a échoué : {result.StdErr.Trim()}";
            return cache.Items; // on garde le dernier bon résultat
        }
        try
        {
            var parsed = ParseAgents(result.StdOut);
            LastError = null;
            cache.HasData = true;
            return cache.Items = parsed;
        }
        catch (JsonException ex)
        {
            LastError = $"Réponse de claude agents illisible : {ex.Message}";
            return cache.Items;
        }
    }

    public static IReadOnlyList<AgentEntry> ParseAgents(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var list = new List<AgentEntry>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var sessionId = TranscriptParser.GetString(el, "sessionId");
            if (string.IsNullOrEmpty(sessionId)) continue;
            var pid = TranscriptParser.GetLong(el, "pid");
            list.Add(new AgentEntry(
                TranscriptParser.GetString(el, "id") ?? sessionId[..Math.Min(8, sessionId.Length)],
                sessionId,
                TranscriptParser.GetString(el, "cwd"),
                TranscriptParser.GetString(el, "kind"),
                TranscriptParser.GetString(el, "name"),
                TranscriptParser.GetString(el, "state"),
                TranscriptParser.GetString(el, "status"),
                pid > 0 ? (int)pid : null));
        }
        return list;
    }
}
