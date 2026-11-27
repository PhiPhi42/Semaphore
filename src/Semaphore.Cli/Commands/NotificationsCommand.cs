using System.ComponentModel;
using Semaphore.Core;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Semaphore.Cli.Commands;

public sealed class NotificationsSettings : CommandSettings
{
    [CommandArgument(0, "[état]")]
    [Description("on ou off. Sans argument : affiche l'état courant.")]
    public string? Value { get; init; }
}

/// <summary>Affiche ou règle les notifications système de <c>sem hook</c> (préférence <c>notifications</c> de prefs.json).</summary>
public sealed class NotificationsCommand : Command<NotificationsSettings>
{
    private readonly PreferencesStore _prefs;

    public NotificationsCommand(PreferencesStore prefs) => _prefs = prefs;

    public override int Execute(CommandContext context, NotificationsSettings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.Value))
        {
            AnsiConsole.MarkupLine(_prefs.Load().Notifications ? "Notifications système : [green]activées[/]." : "Notifications système : [yellow]désactivées[/].");
            return 0;
        }
        bool enabled;
        switch (settings.Value.Trim().ToLowerInvariant())
        {
            case "on" or "oui" or "true" or "1": enabled = true; break;
            case "off" or "non" or "false" or "0": enabled = false; break;
            default: throw new SemException($"Valeur inconnue : « {settings.Value} » (on ou off).");
        }
        _prefs.Update(p => p with { Notifications = enabled });
        AnsiConsole.MarkupLine(enabled ? "[green]✓[/] Notifications système activées." : "[green]✓[/] Notifications système désactivées (les attentes restent affichées dans le tableau de bord).");
        return 0;
    }
}
