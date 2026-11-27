using System.ComponentModel;
using Semaphore.Core;
using Semaphore.Core.Setup;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Semaphore.Cli.Commands;

public sealed class SetupSettings : CommandSettings
{
    [CommandOption("-y|--yes")]
    [Description("Écrit sans demander confirmation.")]
    public bool Yes { get; init; }

    [CommandOption("--dry-run")]
    [Description("Affiche les différences sans rien écrire.")]
    public bool DryRun { get; init; }

    [CommandOption("--remove")]
    [Description("Retire la ligne d'état et les hooks de sem (le reste de settings.json n'est pas touché).")]
    public bool Remove { get; init; }

    [CommandOption("--sem-path <CHEMIN>")]
    [Description("Chemin de sem à écrire dans les commandes (défaut : celui qui s'exécute).")]
    public string? SemPath { get; init; }
}

/// <summary>
/// <c>sem setup</c> : configure Claude Code pour sem dans <c>~/.claude/settings.json</c> (ligne d'état <c>sem statusline</c>, hooks <c>sem hook PermissionRequest</c> et
/// <c>sem hook Notification</c>). Après confirmation seulement (<c>--yes</c> pour la passer), avec sauvegarde, sans toucher aux autres clés. <c>--remove</c> retire nos entrées.
/// </summary>
public sealed class SetupCommand : Command<SetupSettings>
{
    /// <summary>À rappeler après toute modification : Claude Code ne relit pas les hooks des sessions déjà ouvertes.</summary>
    public const string RestartNote =
        "Les sessions Claude déjà ouvertes ne prennent la ligne d'état et les hooks qu'au redémarrage : relance-les (/exit puis « sem go <session> » reprend la conversation).";

    private readonly ClaudePaths _paths;
    private readonly TimeProvider _time;

    public SetupCommand(ClaudePaths paths, TimeProvider time)
    {
        _paths = paths;
        _time = time;
    }

    /// <summary>Fichier de configuration de Claude Code pour ce chemin de sem.</summary>
    public static ClaudeSettingsFile SettingsFor(ClaudePaths paths, string semPath, TimeProvider time) =>
        new(Path.Combine(paths.Home, "settings.json"), semPath, OperatingSystem.IsWindows(), time);

    public override int Execute(CommandContext context, SetupSettings settings, CancellationToken cancellationToken)
    {
        var semPath = settings.SemPath ?? Environment.ProcessPath ?? "sem";
        if (!settings.Remove && !ClaudeSettingsFile.IsSemExecutable(semPath))
            throw new SemException($"sem setup doit être lancé par la commande « sem » installée (outil dotnet) : le programme courant est « {semPath} ». Utilise --sem-path <chemin de sem>.");

        var file = SettingsFor(_paths, semPath, _time);
        var preview = settings.Remove ? file.Remove(dryRun: true) : file.Install(dryRun: true);
        foreach (var message in preview.Messages) Write(message);
        if (!preview.Success) return 1;
        if (!preview.Changed) return 0;

        AnsiConsole.MarkupLine($"[grey]Différences dans {Markup.Escape(file.Path)} :[/]");
        foreach (var line in preview.Diff) AnsiConsole.MarkupLine(ColorDiff(line));

        if (settings.DryRun)
        {
            AnsiConsole.MarkupLine("[grey]Simulation : rien n'a été écrit.[/]");
            return 0;
        }
        if (!settings.Yes)
        {
            if (!AnsiConsole.Profile.Capabilities.Interactive || Console.IsInputRedirected)
                throw new SemException("Aucune confirmation possible sans terminal : ajoute --yes pour écrire, ou --dry-run pour voir les différences.");
            if (!AnsiConsole.Confirm(settings.Remove ? "Retirer ces entrées ?" : "Écrire ces changements ?", defaultValue: true))
            {
                AnsiConsole.MarkupLine("[grey]Annulé : rien n'a été écrit.[/]");
                return 0;
            }
        }

        var result = settings.Remove ? file.Remove() : file.Install();
        if (!result.Success)
        {
            foreach (var message in result.Messages) Write(message);
            return 1;
        }
        AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(file.Path)} mis à jour" + (result.BackupPath is null ? "." : $" (sauvegarde : {Markup.Escape(result.BackupPath)})."));
        if (!settings.Remove) AnsiConsole.MarkupLine($"[grey]{Markup.Escape(RestartNote)}[/]");
        return 0;
    }

    private static void Write(string message) =>
        AnsiConsole.MarkupLine(message.StartsWith('⚠') ? $"[yellow]{Markup.Escape(message)}[/]" : Markup.Escape(message));

    private static string ColorDiff(string line) =>
        line.StartsWith('+') ? $"[green]{Markup.Escape(line)}[/]"
        : line.StartsWith('-') ? $"[red]{Markup.Escape(line)}[/]"
        : $"[grey]{Markup.Escape(line)}[/]";
}
