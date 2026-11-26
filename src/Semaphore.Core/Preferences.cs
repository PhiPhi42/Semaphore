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
public sealed record UserPreferences(DensityMode Density = DensityMode.Auto);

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
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("density", out var d) && d.ValueKind == JsonValueKind.String
                && Enum.TryParse<DensityMode>(d.GetString(), ignoreCase: true, out var mode))
                return new UserPreferences(mode);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // fichier illisible : préférences par défaut
        }
        return new UserPreferences();
    }

    public void Save(UserPreferences preferences)
    {
        if (_file is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, JsonSerializer.Serialize(new { density = preferences.Density.ToString().ToLowerInvariant() }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort : une préférence non sauvegardée ne doit jamais gêner l'utilisation
        }
    }
}
