using System.Text.Json;
using System.Text.Json.Nodes;
using Semaphore.Core.Host;

namespace Semaphore.Core.Hooks;

public enum PendingKind
{
    /// <summary>Claude Code affiche une boîte de permission (outil à autoriser).</summary>
    Permission,

    /// <summary>Claude attend l'utilisateur (invite inactive, question…), sans boîte de permission.</summary>
    Input
}

/// <summary>
/// Attente signalée par un hook de Claude Code (<c>PermissionRequest</c>, <c>Notification</c>) pour une session.
/// L'attente disparaît d'elle-même quand la transcription avance après <paramref name="At"/> (voir <see cref="IsAnsweredBy"/>).
/// </summary>
public sealed record PendingRequest(string SessionId, PendingKind Kind, string? Tool, string? Detail, string? Message, DateTimeOffset At, string? Cwd)
{
    /// <summary>Tolérance sur l'horloge : une entrée de transcription écrite dans cette seconde n'est pas une réponse.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(1);

    /// <summary>La session a avancé (nouvelle entrée de transcription) depuis la demande : elle a reçu une réponse ou n'attend plus.</summary>
    public bool IsAnsweredBy(DateTimeOffset? lastEntryAt) => lastEntryAt is { } last && last > At + Grace;

    /// <summary>Résumé court : « permission : Bash `git push…` » ou « attend : message ».</summary>
    public string Summary => Kind == PendingKind.Permission
        ? "permission : " + (Tool ?? "?") + (string.IsNullOrWhiteSpace(Detail) ? "" : $" `{Detail}`")
        : "attend : " + (string.IsNullOrWhiteSpace(Message) ? "réponse" : Message);
}

/// <summary>
/// Fichiers d'attente écrits par <c>sem hook</c> (un par session, <c>~/.cache/semaphore/pending/&lt;sessionId&gt;.json</c>) et lus par le tableau de bord.
/// Écriture atomique (fichier temporaire puis remplacement) dans un dossier privé.
/// </summary>
public sealed class PendingStore
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(2);

    private readonly string? _directory;

    /// <param name="directory">Dossier des fichiers d'attente ; null = pas de persistance.</param>
    public PendingStore(string? directory) => _directory = directory;

    /// <summary>Dossier d'attente sous le dossier de cache de Sémaphore.</summary>
    public static string DirectoryIn(string cacheDirectory) => Path.Combine(cacheDirectory, "pending");

    /// <summary>Un identifiant de session ne doit jamais sortir du dossier : lettres, chiffres, tiret et souligné seulement.</summary>
    public static bool IsValidSessionId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 100 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private string? FileFor(string sessionId) =>
        _directory is null || !IsValidSessionId(sessionId) ? null : Path.Combine(_directory, sessionId + ".json");

    public void Save(PendingRequest request)
    {
        var file = FileFor(request.SessionId);
        if (file is null) return;
        PrivateDirectory.Ensure(_directory!, tighten: false);
        var json = new JsonObject
        {
            ["sessionId"] = request.SessionId,
            ["kind"] = request.Kind == PendingKind.Permission ? "permission" : "input",
            ["tool"] = request.Tool,
            ["detail"] = request.Detail,
            ["message"] = request.Message,
            ["at"] = request.At.ToString("o"),
            ["cwd"] = request.Cwd
        };
        var temporary = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, json.ToJsonString());
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public PendingRequest? Load(string sessionId)
    {
        var file = FileFor(sessionId);
        try
        {
            if (file is null || !File.Exists(file)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var at = Str(root, "at") is { } s && DateTimeOffset.TryParse(s, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : (DateTimeOffset?)null;
            if (at is null) return null;
            var kind = Str(root, "kind") == "permission" ? PendingKind.Permission : PendingKind.Input;
            return new PendingRequest(sessionId, kind, Str(root, "tool"), Str(root, "detail"), Str(root, "message"), at.Value, Str(root, "cwd"));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null; // fichier illisible ou en cours de remplacement : pas d'attente
        }
    }

    /// <summary>Efface l'attente d'une session (réponse envoyée depuis le tableau de bord).</summary>
    public void Delete(string sessionId)
    {
        var file = FileFor(sessionId);
        try
        {
            if (file is not null) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort : l'attente s'effacera d'elle-même quand la transcription avancera
        }
    }

    /// <summary>Supprime les fichiers d'attente anciens (sessions disparues).</summary>
    public void Purge(DateTimeOffset now)
    {
        try
        {
            if (_directory is null || !Directory.Exists(_directory)) return;
            foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
                if (now - File.GetLastWriteTimeUtc(file) > MaxAge) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
