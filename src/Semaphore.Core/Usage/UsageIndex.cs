using System.Text.Json;
using Semaphore.Core.Transcripts;

namespace Semaphore.Core.Usage;

public sealed record UsageWindow(string Label, TokenCounts Total, IReadOnlyDictionary<string, TokenCounts> ByModel);

/// <param name="AgentsLast7Days">Tokens consommés par les sous-agents sur 7 jours, par type d'agent (« inconnu » si le type n'est pas connu).</param>
public sealed record UsageReport(DateTimeOffset At, UsageWindow Last5Hours, UsageWindow Today, UsageWindow Last7Days,
    IReadOnlyDictionary<string, TokenCounts>? AgentsLast7Days = null);

/// <summary>
/// Usage global : somme des tokens de toutes les transcriptions (sessions et sous-agents) sur 5 h, le jour et 7 jours.
/// Index incrémental (offset par fichier, seaux d'une minute) persisté sur disque pour rester rapide au démarrage.
/// Les fichiers non modifiés depuis plus de 7 jours ne sont jamais ouverts.
/// </summary>
public sealed class UsageIndex
{
    private const int Version = 2;
    private const int RecentIdsKept = 16;
    private static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Horizon = TimeSpan.FromDays(7) + TimeSpan.FromHours(1);
    private static readonly byte[] TypeAssistant = "\"type\":\"assistant\""u8.ToArray();
    private static readonly byte[] UsageKey = "\"usage\":"u8.ToArray();

    private readonly ClaudePaths _paths;
    private readonly TimeProvider _time;
    private readonly string? _cacheFile;
    private readonly Dictionary<string, FileUsage> _files = new(StringComparer.Ordinal);
    private readonly object _gate = new(); // le tableau de bord et le panneau d'attache (fil de fond) partagent l'index
    private bool _loaded;
    private bool _dirty;
    private DateTimeOffset _lastSave = DateTimeOffset.MinValue;

    public UsageIndex(ClaudePaths paths, TimeProvider time, string? cacheDir = null)
    {
        _paths = paths;
        _time = time;
        _cacheFile = cacheDir is null ? null : Path.Combine(cacheDir, "usage-index.json");
    }

    private sealed class FileUsage
    {
        public long Offset;
        public long Size;
        public long MtimeTicks;
        public List<string> RecentIds = new();
        public Dictionary<(long Minute, string Model), TokenCounts> Buckets = new();
        public bool Sub;      // fichier de sous-agent (<session>/subagents/agent-*.jsonl)
        public string? Agent; // type d'agent (fichier meta à côté), si connu
    }

    public UsageReport Compute()
    {
        lock (_gate) return ComputeLocked();
    }

    private UsageReport ComputeLocked()
    {
        LoadOnce();
        var now = _time.GetUtcNow();
        if (Refresh(now)) _dirty = true;
        if (_dirty && now - _lastSave >= SaveEvery) Flush();

        var localNow = _time.GetLocalNow();
        var midnight = new DateTimeOffset(localNow.Date, localNow.Offset);
        return new UsageReport(
            localNow,
            Sum("5 h", now - TimeSpan.FromHours(5), now),
            Sum("Aujourd'hui", midnight, now),
            Sum("7 jours", now - TimeSpan.FromDays(7), now),
            SumAgents(now - TimeSpan.FromDays(7), now));
    }

    private IReadOnlyDictionary<string, TokenCounts> SumAgents(DateTimeOffset from, DateTimeOffset to)
    {
        var fromMinute = from.ToUnixTimeSeconds() / 60;
        var toMinute = to.ToUnixTimeSeconds() / 60;
        var byAgent = new Dictionary<string, TokenCounts>(StringComparer.Ordinal);
        foreach (var file in _files.Values.Where(f => f.Sub))
        {
            var type = string.IsNullOrWhiteSpace(file.Agent) ? "inconnu" : file.Agent;
            foreach (var ((minute, _), tokens) in file.Buckets)
                if (minute >= fromMinute && minute <= toMinute)
                    byAgent[type] = byAgent.GetValueOrDefault(type) + tokens;
        }
        return byAgent.OrderByDescending(p => p.Value.Fresh).ToDictionary(p => p.Key, p => p.Value);
    }

    private static bool IsSubagentFile(string path) =>
        Path.GetFileName(path).StartsWith("agent-", StringComparison.Ordinal)
        && Path.GetFileName(Path.GetDirectoryName(path)) == "subagents";

    private static string? ReadAgentType(string transcriptPath)
    {
        try
        {
            var meta = Path.ChangeExtension(transcriptPath, ".meta.json");
            if (!File.Exists(meta)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(meta));
            return TranscriptParser.GetString(doc.RootElement, "agentType");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Écrit l'index sur disque s'il a changé (à appeler en quittant ; sinon la sauvegarde a lieu au plus toutes les 3 minutes).</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            if (Save()) _dirty = false;
            _lastSave = _time.GetUtcNow();
        }
    }

    private UsageWindow Sum(string label, DateTimeOffset from, DateTimeOffset to)
    {
        var fromMinute = from.ToUnixTimeSeconds() / 60;
        var toMinute = to.ToUnixTimeSeconds() / 60;
        var byModel = new Dictionary<string, TokenCounts>(StringComparer.Ordinal);
        var total = TokenCounts.Zero;
        foreach (var file in _files.Values)
            foreach (var ((minute, model), tokens) in file.Buckets)
            {
                if (minute < fromMinute || minute > toMinute) continue;
                byModel[model] = byModel.GetValueOrDefault(model) + tokens;
                total += tokens;
            }
        return new UsageWindow(label, total, byModel.OrderByDescending(p => p.Value.Fresh).ToDictionary(p => p.Key, p => p.Value));
    }

    /// <summary>Met l'index à jour. Renvoie true si quelque chose a changé.</summary>
    private bool Refresh(DateTimeOffset now)
    {
        var changed = false;
        var cutoff = now - Horizon;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (Directory.Exists(_paths.ProjectsDir))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (var path in Directory.EnumerateFiles(_paths.ProjectsDir, "*.jsonl", options))
            {
                FileInfo info;
                try { info = new FileInfo(path); } catch (IOException) { continue; }
                if (!info.Exists || info.LastWriteTimeUtc < cutoff.UtcDateTime) continue;
                seen.Add(path);

                if (!_files.TryGetValue(path, out var usage)) _files[path] = usage = new FileUsage { Sub = IsSubagentFile(path) };
                if (usage.Sub && string.IsNullOrEmpty(usage.Agent) && ReadAgentType(path) is { Length: > 0 } agentType)
                {
                    usage.Agent = agentType; // le fichier meta peut arriver après le premier passage
                    changed = true;
                }
                if (usage.Size == info.Length && usage.MtimeTicks == info.LastWriteTimeUtc.Ticks) continue;

                if (info.Length < usage.Offset) // réécrit : on repart de zéro
                {
                    usage.Offset = 0;
                    usage.Buckets.Clear();
                    usage.RecentIds.Clear();
                }
                // Les lignes sont appliquées à un état temporaire : une erreur de lecture ne laisse aucun compteur partiel.
                var scratch = new FileUsage { RecentIds = new List<string>(usage.RecentIds) };
                try
                {
                    usage.Offset = JsonlTail.Read(path, usage.Offset, line => ApplyLine(scratch, line, cutoff));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue; // fichier verrouillé/supprimé entre-temps : on réessaiera
                }
                usage.RecentIds = scratch.RecentIds;
                foreach (var (key, tokens) in scratch.Buckets)
                    usage.Buckets[key] = usage.Buckets.GetValueOrDefault(key) + tokens;
                usage.Size = info.Length;
                usage.MtimeTicks = info.LastWriteTimeUtc.Ticks;
                changed = true;
            }
        }

        foreach (var stale in _files.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _files.Remove(stale);
            changed = true;
        }
        var minCutoffMinute = cutoff.ToUnixTimeSeconds() / 60;
        foreach (var file in _files.Values)
            foreach (var key in file.Buckets.Keys.Where(k => k.Minute < minCutoffMinute).ToList())
            {
                file.Buckets.Remove(key);
                changed = true;
            }
        return changed;
    }

    private static void ApplyLine(FileUsage file, ReadOnlySpan<byte> line, DateTimeOffset cutoff)
    {
        if (line.IndexOf(TypeAssistant) < 0 || line.IndexOf(UsageKey) < 0) return;
        try
        {
            using var doc = JsonDocument.Parse(line.ToArray());
            var root = doc.RootElement;
            if (TranscriptParser.GetString(root, "type") != "assistant") return;
            if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return;
            if (!message.TryGetProperty("usage", out var usageEl) || usageEl.ValueKind != JsonValueKind.Object) return;
            if (TranscriptParser.ParseTimestamp(root) is not { } at || at < cutoff) return;

            var id = TranscriptParser.GetString(message, "id");
            if (id != null)
            {
                if (file.RecentIds.Contains(id)) return; // doublon (un bloc par ligne)
                file.RecentIds.Add(id);
                if (file.RecentIds.Count > RecentIdsKept) file.RecentIds.RemoveAt(0);
            }

            var tokens = TranscriptParser.ReadUsage(usageEl);
            var model = TranscriptParser.GetString(message, "model");
            if (tokens.IsZero || string.IsNullOrEmpty(model) || model.StartsWith('<')) return;

            var key = (at.ToUnixTimeSeconds() / 60, model);
            file.Buckets[key] = file.Buckets.GetValueOrDefault(key) + tokens;
        }
        catch (JsonException)
        {
        }
    }

    // ---- persistance -------------------------------------------------------------------------------------------

    private sealed record BucketDto(long M, string Model, long I, long O, long R, long C);

    private sealed record FileDto(string Path, long Offset, long Size, long Mtime, List<string> Ids, List<BucketDto> Buckets, bool Sub = false, string? Agent = null);

    private sealed record IndexDto(int Version, List<FileDto> Files);

    private void LoadOnce()
    {
        if (_loaded) return;
        _loaded = true;
        if (_cacheFile is null || !File.Exists(_cacheFile)) return;
        try
        {
            var dto = JsonSerializer.Deserialize<IndexDto>(File.ReadAllBytes(_cacheFile));
            if (dto is null || dto.Version != Version) return;
            foreach (var f in dto.Files ?? [])
            {
                var usage = new FileUsage { Offset = f.Offset, Size = f.Size, MtimeTicks = f.Mtime, RecentIds = f.Ids ?? new List<string>(), Sub = f.Sub, Agent = f.Agent };
                foreach (var b in f.Buckets ?? []) usage.Buckets[(b.M, b.Model)] = new TokenCounts(b.I, b.O, b.R, b.C);
                _files[f.Path] = usage;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _files.Clear(); // cache illisible : reconstruit
        }
    }

    private bool Save()
    {
        if (_cacheFile is null) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            var dto = new IndexDto(Version, _files.Select(p => new FileDto(
                p.Key, p.Value.Offset, p.Value.Size, p.Value.MtimeTicks, p.Value.RecentIds,
                p.Value.Buckets.Select(b => new BucketDto(b.Key.Minute, b.Key.Model, b.Value.Input, b.Value.Output, b.Value.CacheRead, b.Value.CacheCreation)).ToList(),
                p.Value.Sub, p.Value.Agent)).ToList());
            var tmp = _cacheFile + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(dto));
            File.Move(tmp, _cacheFile, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // cache best-effort : l'absence de persistance ne doit jamais bloquer l'affichage
        }
    }
}
