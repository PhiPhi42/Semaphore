using System.ComponentModel;
using Semaphore.Core.Host;
using Spectre.Console.Cli;

namespace Semaphore.Cli.Commands;

public sealed class HostSettings : CommandSettings
{
    [CommandArgument(0, "[action]")]
    [Description("« stop » : arrête l'hôte et ses sessions (à faire avant dotnet tool update). Sans action : sert l'hôte (usage interne).")]
    public string? Action { get; init; }

    [CommandOption("-y|--yes")]
    [Description("Avec « stop » : ne demande pas confirmation quand des sessions tournent.")]
    public bool Yes { get; init; }

    [CommandOption("--dir <DOSSIER>")]
    [Description("Dossier de la socket, du fichier pid et du journal (défaut : ~/.cache/semaphore).")]
    public string? Dir { get; init; }

    [CommandOption("--idle <SECONDES>")]
    [Description("Arrêt après ce délai sans session ni client (défaut 30 ; 0 : jamais).")]
    public int IdleSeconds { get; init; } = 30;
}

/// <summary>Hôte de sessions (usage interne) : démarré à la demande par sem, il s'éteint seul quand plus rien ne tourne.</summary>
public sealed class HostCommand : Command<HostSettings>
{
    public override int Execute(CommandContext context, HostSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Action is "stop") return HostStopper.RunInConsole(settings.Yes, settings.Dir);
        if (settings.Action is not null)
        {
            Spectre.Console.AnsiConsole.MarkupLine($"[red]✗[/] Action inconnue : « {Spectre.Console.Markup.Escape(settings.Action)} » (seule « stop » existe).");
            return 1;
        }
        return HostDaemon.Run(HostPaths.For(settings.Dir), TimeSpan.FromSeconds(Math.Max(0, settings.IdleSeconds)), AppInfo.Version);
    }
}
