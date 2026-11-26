using System.Text.Json;

namespace Semaphore.Core.Transcripts;

public sealed record SubagentInfo(
    string AgentId,
    string? Type,
    string? Description,
    string? Prompt,
    IReadOnlyDictionary<string, int> Tools,
    TokenCounts Tokens,
    string? Model,
    TimeSpan? Duration,
    string? Report,
    bool Finished);

/// <summary>Liste et analyse les sous-agents d'une session (<c>&lt;sessionId&gt;/subagents/agent-*.jsonl</c>).</summary>
public sealed class SubagentReader
{
    /// <summary>Sans fichier meta exploitable, un sous-agent inactif depuis ce délai est considéré comme terminé.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    private readonly TranscriptCache _cache;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, MetaInfo> _metaCache = new(StringComparer.Ordinal);

    public SubagentReader(TranscriptCache cache, TimeProvider time)
    {
        _cache = cache;
        _time = time;
    }

    private sealed record MetaInfo(DateTime WriteUtc, string? AgentType, string? Description, bool? Finished);

    /// <summary>Comptage rapide (sans analyser les transcriptions) : (actifs, total).</summary>
    public (int Active, int Total) Count(string transcriptPath)
    {
        var dir = TranscriptLocator.SubagentsDir(transcriptPath);
        if (!Directory.Exists(dir)) return (0, 0);
        int active = 0, total = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "agent-*.jsonl"))
        {
            total++;
            if (!IsFinished(file, null)) active++;
        }
        return (active, total);
    }

    public IReadOnlyList<SubagentInfo> List(string transcriptPath)
    {
        var dir = TranscriptLocator.SubagentsDir(transcriptPath);
        if (!Directory.Exists(dir)) return [];

        var result = new List<(DateTimeOffset? Start, SubagentInfo Info)>();
        foreach (var file in Directory.EnumerateFiles(dir, "agent-*.jsonl"))
        {
            var state = _cache.Get(file);
            var meta = ReadMeta(file);
            var id = Path.GetFileNameWithoutExtension(file)["agent-".Length..];
            result.Add((state.FirstAt, new SubagentInfo(
                id, meta?.AgentType, meta?.Description, state.FirstQuestion,
                new Dictionary<string, int>(state.Tools), state.Totals, state.Model,
                state.Duration, state.Report, IsFinished(file, state))));
        }
        return result.OrderBy(r => r.Start ?? DateTimeOffset.MaxValue).Select(r => r.Info).ToList();
    }

    private bool IsFinished(string file, TranscriptState? state)
    {
        var meta = ReadMeta(file);
        if (meta?.Finished is { } finished) return finished;
        if (state?.LastStopReason == "end_turn") return true;
        return _time.GetUtcNow().UtcDateTime - File.GetLastWriteTimeUtc(file) > StaleAfter;
    }

    private MetaInfo? ReadMeta(string transcriptFile)
    {
        var metaPath = Path.ChangeExtension(transcriptFile, ".meta.json");
        if (_metaCache.TryGetValue(metaPath, out var cached) && cached.Finished == true) return cached; // état final : inutile de relire
        if (!File.Exists(metaPath)) return null;

        var write = File.GetLastWriteTimeUtc(metaPath);
        if (cached != null && cached.WriteUtc == write) return cached;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(metaPath));
            var root = doc.RootElement;
            bool? finished = root.TryGetProperty("finished", out var f) && f.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? f.GetBoolean()
                : null;
            var info = new MetaInfo(write, TranscriptParser.GetString(root, "agentType"), TranscriptParser.GetString(root, "description"), finished);
            _metaCache[metaPath] = info;
            return info;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }
}
