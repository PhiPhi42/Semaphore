using System.Text.Json;
using Semaphore.Core.Sessions;

namespace Semaphore.Core.Hooks;

/// <summary>
/// Traitement de <c>sem hook &lt;événement&gt;</c> : lit le JSON d'un hook de Claude Code (<c>PermissionRequest</c>, <c>Notification</c>), enregistre
/// l'attente de la session (fichier par session) et prévient l'utilisateur par une notification système. Ne renvoie jamais de décision à Claude Code
/// (aucune sortie : sa boîte s'affiche normalement) et n'échoue jamais.
/// </summary>
public sealed class HookProcessor
{
    public const string PermissionRequest = "PermissionRequest";
    public const string Notification = "Notification";

    /// <summary>Événements pour lesquels <c>sem setup</c> installe un hook.</summary>
    public static readonly IReadOnlyList<string> Events = [PermissionRequest, Notification];

    /// <summary>Une demande de permission déjà enregistrée depuis moins de ce délai absorbe la notification <c>permission_prompt</c> qui la suit (une seule notification).</summary>
    private static readonly TimeSpan PermissionEcho = TimeSpan.FromMinutes(2);

    private const int MaxDetail = 300;
    private const int MaxMessage = 300;

    private readonly PendingStore _store;
    private readonly INotifier _notifier;
    private readonly Func<bool> _notificationsEnabled;
    private readonly TimeProvider _time;

    public HookProcessor(PendingStore store, INotifier notifier, Func<bool> notificationsEnabled, TimeProvider? time = null)
    {
        _store = store;
        _notifier = notifier;
        _notificationsEnabled = notificationsEnabled;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Traite le JSON reçu sur stdin. Toute erreur est avalée : un hook ne doit jamais gêner Claude Code.</summary>
    public void Process(string eventName, ReadOnlySpan<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            var sessionId = Str(root, "session_id");
            if (!PendingStore.IsValidSessionId(sessionId)) return;
            var name = eventName.Trim(); // l'événement configuré (« sem hook <événement> ») fait foi
            var now = _time.GetUtcNow();
            var cwd = Str(root, "cwd");

            PendingRequest? request = name.ToLowerInvariant() switch
            {
                "permissionrequest" => FromPermission(sessionId!, root, now, cwd),
                "notification" => FromNotification(sessionId!, root, now, cwd),
                _ => null
            };
            if (request is null) return;

            try
            {
                _store.Save(request);
                _store.Purge(now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SemException)
            {
                // dossier d'attente inutilisable : la notification part quand même
            }
            if (_notificationsEnabled()) _notifier.Notify("Sémaphore · " + ProjectName(cwd), request.Summary);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // JSON illisible, disque plein, dossier refusé… : rien à faire de plus
        }
    }

    private static PendingRequest FromPermission(string sessionId, JsonElement root, DateTimeOffset now, string? cwd)
    {
        var tool = Str(root, "tool_name");
        var input = root.TryGetProperty("tool_input", out var i) ? i : default;
        return new PendingRequest(sessionId, PendingKind.Permission, tool, Describe(tool, input), null, now, cwd);
    }

    /// <summary>Notification : <c>permission_prompt</c> (déjà signalée par PermissionRequest ?), <c>idle_prompt</c>, <c>agent_needs_input</c>… ; <c>auth_success</c> et les messages vides sont ignorés.</summary>
    private PendingRequest? FromNotification(string sessionId, JsonElement root, DateTimeOffset now, string? cwd)
    {
        var type = Str(root, "notification_type")?.Trim().ToLowerInvariant();
        var message = NotificationCommand.Clean(Str(root, "message"), MaxMessage);
        if (type == "auth_success") return null;

        var permission = type == "permission_prompt" || (type is null && message.Contains("permission", StringComparison.OrdinalIgnoreCase));
        if (permission)
        {
            // La demande détaillée (outil, commande) vient de PermissionRequest : on la garde et on ne notifie pas deux fois.
            if (_store.Load(sessionId) is { Kind: PendingKind.Permission } known && now - known.At < PermissionEcho) return null;
            return new PendingRequest(sessionId, PendingKind.Permission, null, message.Length > 0 ? message : null, null, now, cwd);
        }
        return new PendingRequest(sessionId, PendingKind.Input, null, null, message.Length > 0 ? message : "Claude attend votre réponse", now, cwd);
    }

    /// <summary>Ce que l'outil va faire, en une ligne : la commande de Bash, le fichier d'Edit/Write, l'URL de WebFetch…</summary>
    public static string? Describe(string? tool, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        string?[] keys = tool switch
        {
            "Bash" or "PowerShell" => ["command"],
            "Edit" or "Write" or "MultiEdit" or "Read" => ["file_path", "path"],
            "NotebookEdit" => ["notebook_path"],
            "WebFetch" => ["url"],
            "WebSearch" => ["query"],
            "Glob" or "Grep" => ["pattern"],
            _ => ["command", "file_path", "path", "url", "query", "pattern", "description"]
        };
        foreach (var key in keys)
            if (Str(input, key!) is { } value && NotificationCommand.Clean(value, MaxDetail) is { Length: > 0 } text)
                return text;
        return null;
    }

    private static string ProjectName(string? cwd) => string.IsNullOrWhiteSpace(cwd) ? "Claude" : Slug.ForDirectory(cwd);

    private static string? Str(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
