using System.ComponentModel;
using Semaphore.Core;
using Semaphore.Core.Hooks;
using Spectre.Console.Cli;

namespace Semaphore.Cli.Commands;

public sealed class HookSettings : CommandSettings
{
    [CommandArgument(0, "<événement>")]
    [Description("Événement de Claude Code : PermissionRequest ou Notification.")]
    public string Event { get; init; } = "";
}

/// <summary>
/// <c>sem hook &lt;événement&gt;</c> : hook de Claude Code (<c>PermissionRequest</c>, <c>Notification</c>). Lit le JSON sur stdin, enregistre l'attente de la
/// session (<c>~/.cache/semaphore/pending/</c>) et envoie une notification système. N'écrit rien sur stdout et ne renvoie aucune décision : Claude Code affiche sa
/// boîte normalement. Ne bloque jamais, n'échoue jamais (code 0). Appelé très souvent : il évite tout le démarrage de l'application (voir <c>Program.cs</c>).
/// </summary>
public static class HookRunner
{
    /// <summary>Exécution rapide : dépend seulement de stdin et de fichiers. Renvoie toujours 0.</summary>
    public static int Run(string eventName, Stream stdin) => Run(eventName, stdin, ClaudePaths.DefaultCacheDir(), new SystemNotifier());

    public static int Run(string eventName, Stream stdin, string cacheDirectory, INotifier notifier)
    {
        try
        {
            var preferences = new PreferencesStore(cacheDirectory);
            var processor = new HookProcessor(new PendingStore(PendingStore.DirectoryIn(cacheDirectory)), notifier, () => preferences.Load().Notifications);
            processor.Process(eventName, BoundedInput.Read(stdin));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // un hook ne doit jamais faire échouer ni bloquer Claude Code
        }
        return 0;
    }
}

public sealed class HookCommand : Command<HookSettings>
{
    public override int Execute(CommandContext context, HookSettings settings, CancellationToken cancellationToken)
    {
        if (!Console.IsInputRedirected)
        {
            Console.Out.WriteLine("sem hook lit le JSON d'un hook de Claude Code sur stdin. Voir : sem setup");
            return 0;
        }
        return HookRunner.Run(settings.Event, Console.OpenStandardInput());
    }
}
