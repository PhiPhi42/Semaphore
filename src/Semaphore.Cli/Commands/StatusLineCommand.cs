using System.ComponentModel;
using System.Text.Json;
using Semaphore.Core;
using Semaphore.Core.Usage;
using Spectre.Console.Cli;

namespace Semaphore.Cli.Commands;

public sealed class StatusLineSettings : CommandSettings
{
    [CommandOption("--install")]
    [Description("Affiche le bloc « statusLine » à ajouter à ~/.claude/settings.json (sem ne modifie jamais ce fichier).")]
    public bool Install { get; init; }
}

/// <summary>
/// <c>sem statusline</c> : script de ligne d'état de Claude Code. Lit sur stdin le JSON de Claude Code, en extrait les limites du forfait
/// (<c>rate_limits.five_hour</c> / <c>seven_day</c>), les enregistre de façon atomique pour le tableau de bord et imprime une ligne courte.
/// Appelé très souvent : il évite tout le démarrage de l'application (voir <c>Program.cs</c>) et ne doit jamais échouer.
/// </summary>
public static class StatusLine
{
    private const int MaxInputBytes = 1 << 20;

    /// <summary>Exécution rapide : lit stdin, enregistre, imprime. Renvoie toujours 0.</summary>
    public static int Run(Stream stdin, TextWriter stdout, RateLimitStore store, DateTimeOffset now)
    {
        try
        {
            var snapshot = RateLimitStore.ParseStatusLineInput(ReadAll(stdin), now);
            if (snapshot != null)
            {
                store.Save(snapshot);
                stdout.WriteLine(snapshot.ShortLine());
            }
            else
            {
                // Pas de rate_limits (compte sans forfait, ou JSON inattendu) : on garde la dernière donnée, sans rien écrire de faux.
                stdout.WriteLine(store.Load()?.ShortLine() ?? "");
            }
        }
        catch (Exception)
        {
            // Une ligne d'état ne doit jamais faire échouer ni bloquer Claude Code.
            try { stdout.WriteLine(""); } catch (Exception) { }
        }
        return 0;
    }

    private static byte[] ReadAll(Stream input)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while (buffer.Length < MaxInputBytes && (read = input.Read(chunk, 0, chunk.Length)) > 0) buffer.Write(chunk, 0, read);
        return buffer.ToArray();
    }

    /// <summary>
    /// Chemin de <c>sem</c> tel qu'il figure dans la commande de la ligne d'état. Sous Windows, les « \ » deviennent des « / » (Git Bash mange
    /// les antislashs, et <c>C:/…/sem.exe</c> passe partout) et, sans caractère spécial, le chemin n'est PAS entouré de guillemets : une
    /// commande qui commence par une chaîne entre guillemets n'est pas exécutée par PowerShell (il faudrait « &amp; »), alors qu'un chemin nu
    /// marche dans Git Bash comme dans PowerShell. Avec un espace (nom d'utilisateur), les guillemets restent nécessaires (Git Bash seulement).
    /// Ailleurs, toujours entre guillemets.
    /// </summary>
    public static string CommandPath(string semPath, bool windows)
    {
        if (!windows) return $"\"{semPath}\"";
        var path = semPath.Replace('\\', '/');
        return path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or ':' or '+' or '@' or '~') ? path : $"\"{path}\"";
    }

    /// <summary>Bloc à ajouter à ~/.claude/settings.json pour brancher <c>sem statusline</c>.</summary>
    public static string InstallBlock(string semPath, bool? windows = null)
    {
        var command = JsonSerializer.Serialize($"{CommandPath(semPath, windows ?? OperatingSystem.IsWindows())} statusline"); // échappe les guillemets et antislashs
        return $$"""
            "statusLine": {
              "type": "command",
              "command": {{command}},
              "refreshInterval": 60
            }
            """;
    }
}

public sealed class StatusLineCommand : Command<StatusLineSettings>
{
    private readonly RateLimitStore _store;

    public StatusLineCommand(RateLimitStore store) => _store = store;

    public override int Execute(CommandContext context, StatusLineSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Install)
        {
            var semPath = Environment.ProcessPath ?? "sem";
            Console.Out.WriteLine("Pour afficher l'usage du forfait (5 h / 7 jours) dans sem, ajoute ce bloc à ~/.claude/settings.json.");
            Console.Out.WriteLine("sem ne modifie jamais ce fichier ; si une « statusLine » existe déjà, appelle « sem statusline » depuis ton script en lui passant le JSON reçu sur stdin.");
            Console.Out.WriteLine();
            Console.Out.WriteLine(StatusLine.InstallBlock(semPath));
            return 0;
        }

        if (!Console.IsInputRedirected)
        {
            Console.Out.WriteLine("sem statusline lit le JSON de Claude Code sur stdin (script de ligne d'état). Voir : sem statusline --install");
            return 0;
        }
        return StatusLine.Run(Console.OpenStandardInput(), Console.Out, _store, DateTimeOffset.UtcNow);
    }
}
