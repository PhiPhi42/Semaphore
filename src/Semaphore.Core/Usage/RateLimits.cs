using System.Text.Json;

namespace Semaphore.Core.Usage;

/// <summary>Fenêtre de limite du forfait (5 h ou 7 jours) : pourcentage utilisé et heure de réinitialisation.</summary>
public sealed record RateWindow(double UsedPercentage, DateTimeOffset? ResetsAt);

/// <summary>Dernier état des limites du forfait reçu de Claude Code, avec la date de réception.</summary>
public sealed record RateLimitSnapshot(RateWindow? FiveHour, RateWindow? SevenDay, DateTimeOffset WrittenAt)
{
    public bool IsEmpty => FiveHour is null && SevenDay is null;

    /// <summary>Âge de la donnée.</summary>
    public TimeSpan AgeAt(DateTimeOffset now) => now - WrittenAt;

    /// <summary>Ligne courte pour la ligne d'état de Claude Code : « 5 h 34 % · 7 j 12 % ».</summary>
    public string ShortLine()
    {
        var parts = new List<string>();
        if (FiveHour is { } five) parts.Add($"5 h {Math.Round(five.UsedPercentage):0} %");
        if (SevenDay is { } seven) parts.Add($"7 j {Math.Round(seven.UsedPercentage):0} %");
        return string.Join(" · ", parts);
    }
}

/// <summary>
/// Limites du forfait. Source documentée : le script de ligne d'état de Claude Code reçoit sur stdin un JSON dont le champ
/// <c>rate_limits</c> contient <c>five_hour</c> et <c>seven_day</c>, chacun avec <c>used_percentage</c> et <c>resets_at</c>.
/// <c>sem statusline</c> l'enregistre (écriture atomique) pour que le tableau de bord l'affiche.
/// </summary>
public sealed class RateLimitStore
{
    private readonly string? _file;
    private (DateTime WriteUtc, long Length, RateLimitSnapshot? Snapshot) _cached;

    /// <param name="directory">Dossier de stockage ; null = pas de persistance.</param>
    public RateLimitStore(string? directory) => _file = directory is null ? null : Path.Combine(directory, "ratelimits.json");

    /// <summary>Analyse le JSON reçu par la ligne d'état. Renvoie null si le JSON est illisible ou sans <c>rate_limits</c> exploitable.</summary>
    public static RateLimitSnapshot? ParseStatusLineInput(ReadOnlySpan<byte> json, DateTimeOffset now)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object)
                return null;

            var snapshot = new RateLimitSnapshot(ReadWindow(limits, "five_hour"), ReadWindow(limits, "seven_day"), now);
            return snapshot.IsEmpty ? null : snapshot;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RateWindow? ReadWindow(JsonElement limits, string name)
    {
        if (!limits.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return null;
        if (!w.TryGetProperty("used_percentage", out var used) || used.ValueKind != JsonValueKind.Number) return null;
        return new RateWindow(Math.Clamp(used.GetDouble(), 0, 100), w.TryGetProperty("resets_at", out var r) ? ParseInstant(r) : null);
    }

    // resets_at : epoch en secondes (ou en millisecondes), ou date ISO 8601.
    private static DateTimeOffset? ParseInstant(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number when e.TryGetInt64(out var n) => n > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(n) : DateTimeOffset.FromUnixTimeSeconds(n),
        JsonValueKind.Number when e.TryGetDouble(out var d) => DateTimeOffset.FromUnixTimeSeconds((long)d),
        JsonValueKind.String when DateTimeOffset.TryParse(e.GetString(), null, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) => t,
        _ => null
    };

    /// <summary>Écrit l'état de façon atomique (fichier temporaire puis remplacement). Best effort : ne lève jamais.</summary>
    public bool Save(RateLimitSnapshot snapshot)
    {
        if (_file is null) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var dto = new
            {
                writtenAt = snapshot.WrittenAt.ToUnixTimeSeconds(),
                five_hour = Window(snapshot.FiveHour),
                seven_day = Window(snapshot.SevenDay)
            };
            var tmp = _file + "." + Environment.ProcessId + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(dto));
            File.Move(tmp, _file, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static object? Window(RateWindow? w) => w is null ? null : new { used_percentage = w.UsedPercentage, resets_at = w.ResetsAt?.ToUnixTimeSeconds() };

    /// <summary>Dernier état enregistré, ou null (fichier absent, illisible). Mis en cache par date de modification.</summary>
    public RateLimitSnapshot? Load()
    {
        try
        {
            if (_file is null) return null;
            var info = new FileInfo(_file);
            if (!info.Exists) return null;
            if (_cached.Snapshot != null && _cached.WriteUtc == info.LastWriteTimeUtc && _cached.Length == info.Length) return _cached.Snapshot;

            using var doc = JsonDocument.Parse(File.ReadAllBytes(_file));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var written = root.TryGetProperty("writtenAt", out var w) && w.TryGetInt64(out var secs)
                ? DateTimeOffset.FromUnixTimeSeconds(secs)
                : new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
            var snapshot = new RateLimitSnapshot(ReadStored(root, "five_hour"), ReadStored(root, "seven_day"), written);
            _cached = (info.LastWriteTimeUtc, info.Length, snapshot);
            return snapshot.IsEmpty ? null : snapshot;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static RateWindow? ReadStored(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return null;
        if (!w.TryGetProperty("used_percentage", out var u) || u.ValueKind != JsonValueKind.Number) return null;
        var resets = w.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var s)
            ? DateTimeOffset.FromUnixTimeSeconds(s)
            : (DateTimeOffset?)null;
        return new RateWindow(u.GetDouble(), resets);
    }
}
