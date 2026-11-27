using System.Text.Json;

namespace Semaphore.Core;

/// <summary>Densité du tableau de bord : automatique, aérée (une ligne vide entre sessions) ou compacte.</summary>
public enum DensityMode
{
    Auto,
    Roomy,
    Compact
}

/// <summary>Préférences de l'utilisateur, mémorisées dans <c>prefs.json</c> (dossier de cache de Sémaphore).</summary>
/// <param name="Density">Densité du tableau de bord.</param>
/// <param name="Backend">Hébergement des sessions choisi par <c>sem backend</c> ; null = défaut de la plateforme.</param>
/// <param name="AttachPanel">Panneau d'information en bas de l'écran pendant une attache (backend natif) ; <c>Ctrl+b s</c> le masque ou l'affiche.</param>
/// <param name="AttachPanelUsage">Mode usage du panneau d'attache (blocs forfait, modèles, agents) ; <c>Ctrl+b u</c> le bascule.</param>
/// <param name="Notifications">Notifications système de <c>sem hook</c> (demande de permission, attente de l'utilisateur) ; <c>sem notifications off</c> les coupe.</param>
/// <param name="AskSetup">Proposer, au lancement du tableau de bord, de configurer Claude Code pour sem (ligne d'état, hooks) quand cela manque ; « j ne plus demander » le coupe.</param>
/// <param name="AttachMouse">Capture de la souris par le panneau d'attache (onglets cliquables) ; <c>Ctrl+b m</c> l'active ou la désactive (désactivée : la souris est celle de la session, comme avant 0.11.0).</param>
public sealed record UserPreferences(DensityMode Density = DensityMode.Auto, BackendKind? Backend = null, bool AttachPanel = true, bool AttachPanelUsage = false,
    bool AttachMouse = true, bool Notifications = true, bool AskSetup = true);

public sealed class PreferencesStore
{
    private readonly string? _file;

    /// <param name="directory">Dossier de stockage ; null = pas de persistance (tests).</param>
    public PreferencesStore(string? directory) => _file = directory is null ? null : Path.Combine(directory, "prefs.json");

    public UserPreferences Load()
    {
        try
        {
            if (_file is null || !File.Exists(_file)) return new UserPreferences();
            using var doc = JsonDocument.Parse(File.ReadAllBytes(_file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new UserPreferences();
            var density = Read<DensityMode>(doc.RootElement, "density") ?? DensityMode.Auto;
            var panel = !doc.RootElement.TryGetProperty("attachPanel", out var p) || p.ValueKind != JsonValueKind.False; // absent ou illisible : affiché
            var usage = doc.RootElement.TryGetProperty("attachPanelUsage", out var u) && u.ValueKind == JsonValueKind.True; // absent ou illisible : mode normal
            var mouse = !doc.RootElement.TryGetProperty("attachMouse", out var m) || m.ValueKind != JsonValueKind.False; // absent ou illisible : capture active
            var notifications = !doc.RootElement.TryGetProperty("notifications", out var n) || n.ValueKind != JsonValueKind.False; // absent ou illisible : activées
            var askSetup = !doc.RootElement.TryGetProperty("askSetup", out var a) || a.ValueKind != JsonValueKind.False; // absent ou illisible : on demande
            return new UserPreferences(density, Read<BackendKind>(doc.RootElement, "backend"), panel, usage, mouse, notifications, askSetup);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // fichier illisible : préférences par défaut
        }
        return new UserPreferences();
    }

    // Une valeur absente, mal typée ou inconnue est ignorée sans toucher aux autres préférences.
    private static T? Read<T>(JsonElement root, string name) where T : struct, Enum =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && Enum.TryParse<T>(value.GetString(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;

    /// <summary>Modifie une préférence en conservant les autres (relit le fichier avant d'écrire).</summary>
    public void Update(Func<UserPreferences, UserPreferences> change) => Save(change(Load()));

    public void Save(UserPreferences preferences)
    {
        if (_file is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var values = new Dictionary<string, object> { ["density"] = preferences.Density.ToString().ToLowerInvariant() };
            if (preferences.Backend is { } backend) values["backend"] = backend.ToString().ToLowerInvariant();
            if (!preferences.AttachPanel) values["attachPanel"] = false; // la valeur par défaut (affiché) n'est pas écrite
            if (preferences.AttachPanelUsage) values["attachPanelUsage"] = true;
            if (!preferences.AttachMouse) values["attachMouse"] = false;
            if (!preferences.Notifications) values["notifications"] = false;
            if (!preferences.AskSetup) values["askSetup"] = false;
            // Écriture atomique : fichier temporaire puis remplacement, pour qu'un lecteur (ou un second sem) ne voie jamais un fichier tronqué.
            var temporary = $"{_file}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(values));
                File.Move(temporary, _file, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort : une préférence non sauvegardée ne doit jamais gêner l'utilisation
        }
    }
}
