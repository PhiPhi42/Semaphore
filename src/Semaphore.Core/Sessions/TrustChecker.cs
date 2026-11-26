using System.Text.Json;

namespace Semaphore.Core.Sessions;

/// <summary>
/// Dit si Claude Code a déjà reçu la confiance de l'utilisateur pour un dossier (champ
/// <c>projects[&lt;dossier&gt;].hasTrustDialogAccepted</c> de <c>~/.claude.json</c>, hérité des dossiers parents).
/// Sémaphore ne valide jamais cette confiance à la place de l'utilisateur.
/// </summary>
public sealed class TrustChecker
{
    public const string Warning =
        "Claude va demander si vous faites confiance à ce dossier : basculez sur la session pour répondre.";

    private readonly string _configFile;
    private readonly bool _windowsPaths;

    /// <param name="windowsPaths">Chemins Windows (clés écrites avec « / » ou « \ », casse ignorée) ; par défaut, selon la plateforme.</param>
    public TrustChecker(ClaudePaths paths, bool? windowsPaths = null)
    {
        _configFile = paths.GlobalConfigFile;
        _windowsPaths = windowsPaths ?? OperatingSystem.IsWindows();
    }

    /// <summary>Vrai/faux, ou null si la configuration est illisible (on ne peut pas conclure : pas d'avertissement).</summary>
    public bool? IsTrusted(string directory)
    {
        try
        {
            if (!File.Exists(_configFile)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(_configFile));
            if (!doc.RootElement.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Object) return false;

            // Claude considère un dossier comme approuvé si lui ou l'un de ses parents l'est.
            var dir = _windowsPaths ? Path.GetFullPath(directory).TrimEnd('/', '\\') : Path.GetFullPath(directory).TrimEnd('/');
            while (!string.IsNullOrEmpty(dir))
            {
                if (TryGetProject(projects, dir, _windowsPaths, out var project)
                    && project.ValueKind == JsonValueKind.Object
                    && project.TryGetProperty("hasTrustDialogAccepted", out var accepted)
                    && accepted.ValueKind == JsonValueKind.True)
                    return true;
                dir = Path.GetDirectoryName(dir) is { Length: > 1 } parent ? parent : "";
            }
            return false;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Sous Windows, la clé peut être écrite avec des « / » (C:/Users/…) comme avec des « \ », et la lettre de lecteur en
    // minuscule ou en majuscule : on compare sans casse et sans tenir compte du séparateur. Ailleurs, comparaison exacte.
    internal static bool TryGetProject(JsonElement projects, string dir, bool windowsPaths, out JsonElement project)
    {
        if (!windowsPaths) return projects.TryGetProperty(dir, out project);

        var wanted = dir.Replace('\\', '/');
        foreach (var property in projects.EnumerateObject())
            if (string.Equals(property.Name.Replace('\\', '/'), wanted, StringComparison.OrdinalIgnoreCase))
            {
                project = property.Value;
                return true;
            }
        project = default;
        return false;
    }

    /// <summary>Message d'avertissement si le dossier n'est pas approuvé, sinon null.</summary>
    public string? WarningFor(string directory) => IsTrusted(directory) == false ? Warning : null;
}
