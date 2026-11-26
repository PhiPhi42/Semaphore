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
public sealed record UserPreferences(DensityMode Density = DensityMode.Auto, BackendKind? Backend = null);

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
            return new UserPreferences(density, Read<BackendKind>(doc.RootElement, "backend"));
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
            var values = new Dictionary<string, string> { ["density"] = preferences.Density.ToString().ToLowerInvariant() };
            if (preferences.Backend is { } backend) values["backend"] = backend.ToString().ToLowerInvariant();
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
