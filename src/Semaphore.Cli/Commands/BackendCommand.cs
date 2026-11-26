using System.ComponentModel;
using Semaphore.Core;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Semaphore.Cli.Commands;

public sealed class BackendSettings : CommandSettings
{
    [CommandArgument(0, "[backend]")]
    [Description("tmux ou native ; « auto » revient au défaut de la plateforme. Sans argument : affiche le backend courant.")]
    public string? Value { get; init; }
}

/// <summary>Affiche ou enregistre l'hébergement des sessions (préférence <c>backend</c> de prefs.json ; <c>SEM_BACKEND</c> a priorité).</summary>
public sealed class BackendCommand : Command<BackendSettings>
{
    private readonly PreferencesStore _prefs;
    private readonly BackendChoice _current;

    public BackendCommand(PreferencesStore prefs, BackendChoice current)
    {
        _prefs = prefs;
        _current = current;
    }

    public override int Execute(CommandContext context, BackendSettings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.Value))
        {
            AnsiConsole.MarkupLine($"Backend : [bold]{_current.Name}[/] [grey]({Describe(_current.Origin)})[/]");
            if (_current.Origin == BackendOrigin.Environment && _prefs.Load().Backend is { } saved)
                AnsiConsole.MarkupLine($"[grey]Préférence enregistrée : {saved.ToString().ToLowerInvariant()} (masquée par {BackendSelection.EnvironmentVariable}).[/]");
            return 0;
        }

        var value = settings.Value.Trim();
        BackendKind? chosen = null;
        if (!value.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            if (!BackendSelection.TryParse(value, out var kind))
                throw new SemException($"Backend inconnu : « {value} » (valeurs : tmux, native, auto).");
            chosen = kind;
        }

        _prefs.Update(p => p with { Backend = chosen });
        var effective = chosen ?? BackendSelection.DefaultFor(OperatingSystem.IsWindows());
        AnsiConsole.MarkupLine(chosen is null
            ? $"[green]✓[/] Préférence effacée : le défaut de la plateforme ([bold]{effective.ToString().ToLowerInvariant()}[/]) s'applique."
            : $"[green]✓[/] Backend enregistré : [bold]{effective.ToString().ToLowerInvariant()}[/].");
        AnsiConsole.MarkupLine("[grey]Il s'applique à la prochaine commande ; les sessions ouvertes dans l'autre backend y restent (tmux ou hôte natif).[/]");
        if (Environment.GetEnvironmentVariable(BackendSelection.EnvironmentVariable) is { Length: > 0 })
            AnsiConsole.MarkupLine($"[yellow]⚠ {BackendSelection.EnvironmentVariable} est défini : il a priorité sur cette préférence.[/]");
        if (effective == BackendKind.Tmux && OperatingSystem.IsWindows())
            AnsiConsole.MarkupLine("[yellow]⚠ tmux n'existe pas sous Windows : les actions sur les sessions échoueront.[/]");
        return 0;
    }

    private static string Describe(BackendOrigin origin) => origin switch
    {
        BackendOrigin.Environment => $"imposé par {BackendSelection.EnvironmentVariable}",
        BackendOrigin.Preference => "préférence enregistrée",
        _ => "défaut de la plateforme"
    };
}
