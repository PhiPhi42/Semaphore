using System.ComponentModel;
using Semaphore.Core.Host;
using Semaphore.Core.Terminal;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Semaphore.Cli.Commands;

/// <summary>
/// Arrêt de l'hôte de sessions natif et de ses sessions (<c>sem host stop</c>, ou <c>sem stop</c>) : à faire avant <c>dotnet tool update</c> (sous Windows,
/// le processus de l'hôte garde les fichiers de l'outil ouverts). Les conversations restent reprenables.
/// </summary>
public static class HostStopper
{
    /// <param name="confirm">Demande confirmation (réponse oui/non) ; non appelée avec <paramref name="yes"/>.</param>
    /// <param name="interactive">Un terminal peut répondre ; sans lui, des sessions en cours exigent <c>--yes</c>.</param>
    /// <param name="write">Affichage (markup Spectre).</param>
    /// <param name="scope">Précision ajoutée au message « aucun hôte » (le dossier, avec <c>--dir</c>).</param>
    public static int Run(IHostLifecycle host, bool yes, bool interactive, Func<string, bool> confirm, Action<string> write, string scope = "")
    {
        var status = host.Status();
        if (status is null)
        {
            write($"Aucun hôte en cours{scope}.");
            return 0;
        }

        var some = status.Sessions != 0; // un nombre inconnu (hôte d'un autre protocole, négatif) demande aussi confirmation
        var count = status.Sessions < 0 ? "ses sessions" : $"ses {status.Sessions} session(s)";
        if (some && !yes)
        {
            if (!interactive)
            {
                write($"[yellow]Des sessions tournent : confirme avec --yes (aucun terminal pour demander).[/]");
                return 1;
            }
            var question = $"Arrêter l'hôte et {count} ? Les conversations restent reprenables.";
            if (!confirm(question))
            {
                write("Annulé : l'hôte continue.");
                return 1;
            }
        }

        switch (host.Stop())
        {
            case HostStopResult.NoHost:
                write("L'hôte s'était déjà arrêté.");
                return 0;
            case HostStopResult.Timeout:
                write("[red]✗[/] L'hôte ne s'est pas arrêté dans le délai (voir ~/.cache/semaphore/host.log).");
                return 1;
            default:
                write(some
                    ? $"[green]✓[/] Hôte arrêté ({(status.Sessions < 0 ? "sessions fermées" : $"{status.Sessions} session(s) fermée(s)")}). Les conversations restent reprenables : « sem go <session> » les rouvre (claude --resume)."
                    : "[green]✓[/] Hôte arrêté.");
                return 0;
        }
    }

    /// <summary>L'hôte natif de l'utilisateur, quel que soit le backend choisi (l'arrêter ne le démarre jamais).</summary>
    public static IHostLifecycle ForUser(string? dir = null) => NativeSessionBackend.ForUser(null, HostPaths.For(dir));

    public static int RunInConsole(bool yes, string? dir = null) =>
        Run(ForUser(dir), yes, interactive: !Console.IsInputRedirected, confirm: q => AnsiConsole.Confirm(Markup.Escape(q), defaultValue: false), write: AnsiConsole.MarkupLine,
            scope: dir is null ? "" : $" (dossier {Markup.Escape(dir)})");
}

public sealed class StopSettings : CommandSettings
{
    [CommandOption("-y|--yes")]
    [Description("Ne demande pas confirmation quand des sessions tournent.")]
    public bool Yes { get; init; }
}

/// <summary>Alias visible de <c>sem host stop</c>.</summary>
public sealed class StopCommand : Command<StopSettings>
{
    public override int Execute(CommandContext context, StopSettings settings, CancellationToken cancellationToken) => HostStopper.RunInConsole(settings.Yes);
}
