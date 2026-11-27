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
/// <param name="DetailComplete">Le détail (commande, fichier, URL) est celui de l'outil en entier, sans troncature : condition pour répondre « oui » à l'aveugle depuis le tableau de bord.</param>
public sealed record PendingRequest(string SessionId, PendingKind Kind, string? Tool, string? Detail, string? Message, DateTimeOffset At, string? Cwd, bool DetailComplete = true)
{
    /// <summary>Outils dont le détail est un texte court et lisible en entier (commande, chemin, URL, requête, motif).</summary>
    public static readonly IReadOnlyCollection<string> KnownTools =
        ["Bash", "PowerShell", "Edit", "Write", "MultiEdit", "Read", "NotebookEdit", "WebFetch", "WebSearch", "Glob", "Grep"];

    /// <summary>
    /// « Oui » (Entrée) n'est proposé que pour une permission dont l'outil est connu et dont le détail est complet et affiché en entier ; sinon (détail tronqué,
    /// outil MCP ou autre sans description, plan à valider…) la seule issue sûre est d'ouvrir la session.
    /// </summary>
    public bool CanAnswerHere => Kind == PendingKind.Permission && Tool is { } t && KnownTools.Contains(t) && !string.IsNullOrWhiteSpace(Detail) && DetailComplete;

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
            ["detailComplete"] = request.DetailComplete,
            ["message"] = request.Message,
            ["at"] = request.At.ToString("o"),
            ["cwd"] = request.Cwd
        };
        var temporary = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            WritePrivate(temporary, json.ToJsonString());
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
            var complete = root.TryGetProperty("detailComplete", out var c) && c.ValueKind == JsonValueKind.True; // absent (ancien fichier) : jamais « complet »
            return new PendingRequest(sessionId, kind, Str(root, "tool"), Str(root, "detail"), Str(root, "message"), at.Value, Str(root, "cwd"), complete);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null; // fichier illisible ou en cours de remplacement : pas d'attente
        }
    }

    /// <summary>Fichier créé en 0600 d'emblée (jamais lisible par d'autres, même un instant).</summary>
    internal static void WritePrivate(string path, string content)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
    }

    /// <summary>
    /// Une seule notification quand <c>PermissionRequest</c> et la notification <c>permission_prompt</c> arrivent pour la même boîte : le premier arrivé réserve
    /// (création exclusive d'un fichier-témoin), l'autre, d'une source différente dans le délai, ne notifie pas. Deux demandes de la même source notifient toutes les deux.
    /// </summary>
    public bool ClaimNotification(string sessionId, string source, DateTimeOffset now, TimeSpan window)
    {
        if (_directory is null || !IsValidSessionId(sessionId)) return true;
        var marker = Path.Combine(_directory, sessionId + ".echo");
        var content = $"{source}|{now.UtcTicks}";
        try
        {
            try
            {
                using var created = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created.Write(System.Text.Encoding.UTF8.GetBytes(content));
                return true; // premier arrivé
            }
            catch (IOException) when (File.Exists(marker))
            {
                // un témoin existe déjà : à qui est-il, et est-il récent ?
            }
            var parts = ReadMarker(marker);
            if (parts is null) return false; // en cours d'écriture par l'autre processus
            var (otherSource, at) = parts.Value;
            if (otherSource == source || now - at >= window || now < at)
            {
                File.WriteAllText(marker, content);
                return true;
            }
            return false; // l'autre source vient de notifier cette même demande
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // dans le doute, mieux vaut une notification de trop qu'aucune
        }
    }

    private static (string Source, DateTimeOffset At)? ReadMarker(string marker)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var text = File.ReadAllText(marker).Split('|');
                if (text.Length == 2 && long.TryParse(text[1], out var ticks)) return (text[0], new DateTimeOffset(ticks, TimeSpan.Zero));
            }
            catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException) { }
            Thread.Sleep(20);
        }
        return null;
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
            foreach (var file in Directory.EnumerateFiles(_directory).Where(f => f.EndsWith(".json") || f.EndsWith(".echo")))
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
