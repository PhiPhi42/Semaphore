using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Semaphore.Core.Hooks;

namespace Semaphore.Core.Setup;

public enum StatusLineState
{
    /// <summary>Aucune ligne d'état configurée.</summary>
    Missing,

    /// <summary>La ligne d'état appelle déjà <c>sem statusline</c>.</summary>
    Ours,

    /// <summary>Une ligne d'état d'un autre script existe : sem ne la remplace jamais.</summary>
    Foreign
}

/// <param name="Valid">Le fichier est absent, vide ou du JSON valide (objet) : sem peut l'inspecter et le modifier.</param>
/// <param name="Problem">Raison pour laquelle le fichier ne peut pas être modifié (JSON invalide, structure inattendue).</param>
public sealed record SettingsInspection(bool Valid, string? Problem, StatusLineState StatusLine, bool PermissionHook, bool NotificationHook, string? ForeignCommand,
    bool StopHook = false)
{
    public bool HooksInstalled => PermissionHook && NotificationHook && StopHook;

    /// <summary>Il manque la ligne d'état (et aucune autre n'existe) ou l'un des hooks : <c>sem setup</c> a quelque chose à ajouter.</summary>
    public bool NeedsSetup => Valid && (!HooksInstalled || StatusLine == StatusLineState.Missing);
}

/// <param name="Changed">Le fichier a été (ou, en simulation, serait) modifié.</param>
/// <param name="Diff">Différences ligne à ligne (reformatage JSON compris), vide si rien ne change.</param>
public sealed record SetupResult(bool Success, bool Changed, string? BackupPath, IReadOnlyList<string> Messages, IReadOnlyList<string> Diff);

/// <summary>
/// <c>~/.claude/settings.json</c> (ou <c>$CLAUDE_CONFIG_DIR/settings.json</c>) : ajout et retrait de la ligne d'état <c>sem statusline</c> et des hooks
/// <c>sem hook PermissionRequest</c> / <c>sem hook Notification</c>. Fusion JSON qui préserve toutes les autres clés, ajout idempotent (nos entrées sont reconnues à
/// leur commande), sauvegarde horodatée avant toute écriture, écriture atomique. Un fichier invalide n'est jamais touché ; une ligne d'état étrangère n'est jamais remplacée.
/// </summary>
public sealed class ClaudeSettingsFile
{
    /// <summary>Délai de grâce du hook (secondes) : le hook ne fait que lire stdin et écrire un petit fichier.</summary>
    private const int HookTimeoutSeconds = 5;

    private const int StatusLineRefreshSeconds = 60;

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _path;
    private readonly string _semPath;
    private readonly bool _windows;
    private readonly TimeProvider _time;

    public ClaudeSettingsFile(string path, string semPath, bool windows, TimeProvider? time = null)
    {
        _path = path;
        _semPath = semPath;
        _windows = windows;
        _time = time ?? TimeProvider.System;
    }

    public string Path => _path;

    /// <summary>Chemin de <c>sem</c> utilisable dans une commande : le fichier doit s'appeler « sem » (outil dotnet installé), pas « dotnet ».</summary>
    public static bool IsSemExecutable(string? path) =>
        !string.IsNullOrEmpty(path) && System.IO.Path.GetFileNameWithoutExtension(path).Equals("sem", StringComparison.OrdinalIgnoreCase);

    // ---- inspection --------------------------------------------------------------------------------------------------

    public SettingsInspection Inspect()
    {
        var read = Read();
        if (read.Problem is not null)
            return new SettingsInspection(false, read.Problem, StatusLineState.Missing, false, false, null);

        var root = read.Root;
        var (state, foreign) = StatusLineOf(root);
        var hooks = root["hooks"] as JsonObject;
        return new SettingsInspection(true, null, state,
            hooks is not null && FindHooks(hooks, HookProcessor.PermissionRequest).Count > 0,
            hooks is not null && FindHooks(hooks, HookProcessor.Notification).Count > 0,
            foreign,
            hooks is not null && FindHooks(hooks, HookProcessor.Stop).Count > 0);
    }

    private static (StatusLineState State, string? Foreign) StatusLineOf(JsonObject root)
    {
        if (!root.TryGetPropertyValue("statusLine", out var node) || node is null) return (StatusLineState.Missing, null);
        var command = node is JsonObject obj ? Command(obj) : null;
        return SemCommandLine.IsSemStatusLine(command) ? (StatusLineState.Ours, command) : (StatusLineState.Foreign, command ?? node.ToJsonString());
    }

    // ---- installation et retrait -------------------------------------------------------------------------------------

    /// <summary>Ajoute la ligne d'état et les hooks manquants (ou met à jour le chemin de sem dans nos entrées). Avec <paramref name="dryRun"/>, n'écrit rien.</summary>
    public SetupResult Install(bool dryRun = false) => Apply(remove: false, dryRun);

    /// <summary>Retire nos entrées (ligne d'état et hooks sem) ; ne touche à rien d'autre.</summary>
    public SetupResult Remove(bool dryRun = false) => Apply(remove: true, dryRun);

    private SetupResult Apply(bool remove, bool dryRun)
    {
        var read = Read();
        if (read.Problem is not null)
            return new SetupResult(false, false, null, [read.Problem + " Rien n'a été modifié : corrige le fichier (ou renomme-le) puis relance."], []);

        var root = read.Root;
        var before = root.ToJsonString(Pretty);
        var messages = new List<string>();
        var ok = remove ? RemoveFrom(root, messages) : InstallInto(root, messages);
        if (!ok) return new SetupResult(false, false, null, messages, []);

        var after = root.ToJsonString(Pretty);
        if (after == before && read.Exists)
        {
            messages.Add("Rien à changer : " + (remove ? "aucune entrée de sem dans" : "tout est déjà configuré dans") + " " + _path + ".");
            return new SetupResult(true, false, null, messages, []);
        }
        if (after == before && remove)
        {
            messages.Add("Rien à retirer : " + _path + " n'existe pas.");
            return new SetupResult(true, false, null, messages, []);
        }

        var diff = LineDiff.Compute(read.Exists ? before : "", after);
        if (dryRun) return new SetupResult(true, true, null, messages, diff);

        try
        {
            var target = ResolveTarget(_path);
            string? backup = null;
            if (read.Exists)
            {
                backup = $"{target}.sem-{_time.GetLocalNow():yyyyMMdd-HHmmss}.bak";
                File.Copy(target, backup, overwrite: true);
            }
            WriteAtomic(target, after + "\n");
            return new SetupResult(true, true, backup, messages, diff);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            messages.Add($"Écriture impossible ({ex.Message}) : le fichier n'a pas été modifié.");
            return new SetupResult(false, false, null, messages, diff);
        }
    }

    private bool InstallInto(JsonObject root, List<string> messages)
    {
        var statusLine = SemCommandLine.StatusLine(_semPath, _windows);
        var (state, foreign) = StatusLineOf(root);
        switch (state)
        {
            case StatusLineState.Missing:
                root["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = statusLine, ["refreshInterval"] = StatusLineRefreshSeconds };
                messages.Add("+ ligne d'état « sem statusline » (usage du forfait dans sem)");
                break;
            case StatusLineState.Ours:
                if (root["statusLine"] is JsonObject ours && Command(ours) is { } current && current != statusLine && SemCommandLine.IsPlain(current, "statusline") && IsStale(current))
                {
                    ours["command"] = statusLine;
                    messages.Add("~ ligne d'état : chemin de sem périmé, mis à jour");
                }
                else messages.Add("= ligne d'état déjà configurée");
                break;
            default:
                messages.Add($"⚠ Une ligne d'état existe déjà ({Shorten(foreign)}) : sem ne la remplace pas. " +
                             $"Pour afficher l'usage du forfait dans sem, appelle « {statusLine} » depuis ton script en lui passant le JSON reçu sur stdin " +
                             $"(par exemple, en début de script : input=$(cat), puis : echo \"$input\" | {statusLine} > /dev/null).");
                break;
        }

        JsonObject hooks;
        if (root["hooks"] is null) root["hooks"] = hooks = new JsonObject();
        else if (root["hooks"] is JsonObject existing) hooks = existing;
        else return Fail(messages, "« hooks » n'est pas un objet dans settings.json.");

        foreach (var name in HookProcessor.Events)
        {
            var command = SemCommandLine.Hook(_semPath, _windows, name);
            if (hooks[name] is not null && hooks[name] is not JsonArray) return Fail(messages, $"« hooks.{name} » n'est pas une liste dans settings.json.");
            var groups = hooks[name] as JsonArray ?? new JsonArray();
            var found = FindHooks(hooks, name);
            if (found.Count == 0)
            {
                groups.Add(new JsonObject
                {
                    ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command, ["timeout"] = HookTimeoutSeconds })
                });
                hooks[name] = groups;
                messages.Add($"+ hook {name} (« sem hook {name} »)");
                continue;
            }
            var updated = false;
            foreach (var entry in found)
                // Seule une commande nue « <chemin> hook <événement> » est mise à jour ; une commande personnalisée qui l'appelle n'est jamais réécrite.
                if (Command(entry) is { } current && current != command && SemCommandLine.IsPlain(current, "hook " + name) && IsStale(current))
                {
                    entry["command"] = command;
                    updated = true;
                }
            messages.Add(updated ? $"~ hook {name} : chemin de sem périmé, mis à jour" : $"= hook {name} déjà configuré");
        }
        return true;
    }

    private bool RemoveFrom(JsonObject root, List<string> messages)
    {
        var (state, command) = StatusLineOf(root);
        if (state == StatusLineState.Ours && SemCommandLine.IsPlain(command, "statusline"))
        {
            root.Remove("statusLine");
            messages.Add("- ligne d'état « sem statusline » retirée");
        }
        else if (state == StatusLineState.Ours)
            messages.Add($"⚠ la ligne d'état appelle sem dans une commande composée ({Shorten(command)}) : laissée telle quelle, retire l'appel à la main");
        else if (state == StatusLineState.Foreign) messages.Add("= la ligne d'état n'est pas celle de sem : laissée telle quelle");

        if (root["hooks"] is null) return true;
        if (root["hooks"] is not JsonObject hooks) return Fail(messages, "« hooks » n'est pas un objet dans settings.json.");

        var touched = false;
        foreach (var name in HookProcessor.Events)
        {
            if (hooks[name] is not JsonArray groups) continue;
            var removed = false;
            for (var g = groups.Count - 1; g >= 0; g--)
            {
                if (groups[g] is not JsonObject group || group["hooks"] is not JsonArray entries) continue;
                var removedHere = false;
                for (var e = entries.Count - 1; e >= 0; e--)
                    if (entries[e] is JsonObject entry && SemCommandLine.IsSemHook(Command(entry), name))
                    {
                        if (!SemCommandLine.IsPlain(Command(entry), "hook " + name))
                        {
                            messages.Add($"⚠ hook {name} : commande composée ({Shorten(Command(entry))}), laissée telle quelle ; retire l'appel à sem à la main");
                            continue;
                        }
                        entries.RemoveAt(e);
                        removedHere = removed = true;
                    }
                if (removedHere && entries.Count == 0) groups.RemoveAt(g); // un groupe qu'on vient de vider ; un groupe déjà vide n'est pas à nous
            }
            if (!removed) continue;
            touched = true;
            messages.Add($"- hook {name} retiré");
            if (groups.Count == 0) hooks.Remove(name);
        }
        if (touched && hooks.Count == 0) root.Remove("hooks");
        return true;
    }

    /// <summary>Entrées <c>{ "type": "command", "command": … }</c> de l'événement qui appellent <c>sem hook &lt;événement&gt;</c>.</summary>
    private static List<JsonObject> FindHooks(JsonObject hooks, string eventName)
    {
        var found = new List<JsonObject>();
        if (hooks[eventName] is not JsonArray groups) return found;
        foreach (var group in groups)
            if (group is JsonObject { } g && g["hooks"] is JsonArray entries)
                foreach (var entry in entries)
                    if (entry is JsonObject e && SemCommandLine.IsSemHook(Command(e), eventName)) found.Add(e);
        return found;
    }

    private static string? Command(JsonObject entry) => entry["command"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// Le programme appelé par la commande n'existe plus (sem déplacé ou réinstallé ailleurs) : seule une entrée périmée est réécrite. Une commande qui marche
    /// n'est jamais modifiée, même si elle est écrite autrement (guillemets, autre chemin vers le même sem).
    /// </summary>
    internal static bool IsStale(string command)
    {
        var path = SemCommandLine.Split(command).Program;
        if (path.StartsWith('~') || path.Contains('$') || path.Contains('%')) return false; // développé par le shell : on ne sait pas juger
        return !File.Exists(path);
    }

    private static string Shorten(string? text) => NotificationCommand.Clean(text, 80);

    private static bool Fail(List<string> messages, string message)
    {
        messages.Add(message + " Rien n'a été modifié.");
        return false;
    }

    // ---- lecture et écriture -----------------------------------------------------------------------------------------

    private sealed record ReadResult(JsonObject Root, bool Exists, string? Problem);

    private ReadResult Read()
    {
        string target;
        try
        {
            target = ResolveTarget(_path);
            if (!File.Exists(target)) return new ReadResult(new JsonObject(), false, null);
            var text = File.ReadAllText(target, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return new ReadResult(new JsonObject(), true, null);
            var node = JsonNode.Parse(text);
            return node is JsonObject root
                ? new ReadResult(root, true, null)
                : new ReadResult(new JsonObject(), true, $"{_path} ne contient pas un objet JSON.");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return new ReadResult(new JsonObject(), true, $"{_path} n'est pas du JSON valide ({ex.Message.Split('\n', 2)[0]}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ReadResult(new JsonObject(), true, $"{_path} est illisible ({ex.Message}).");
        }
    }

    /// <summary>Un settings.json lien symbolique (dotfiles) est modifié à sa destination : le lien reste un lien.</summary>
    private static string ResolveTarget(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } final) return final.FullName;
        }
        catch (IOException)
        {
            // lien cassé ou illisible : le chemin d'origine
        }
        return path;
    }

    private static void WriteAtomic(string target, string content)
    {
        var directory = System.IO.Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temporary = System.IO.Path.Combine(directory, $".settings.{Guid.NewGuid():N}.tmp");
        try
        {
            PendingStore.WritePrivate(temporary, content); // 0600 dès la création
            if (!OperatingSystem.IsWindows() && File.Exists(target))
            {
                try { File.SetUnixFileMode(temporary, File.GetUnixFileMode(target)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* droits par défaut */ }
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
