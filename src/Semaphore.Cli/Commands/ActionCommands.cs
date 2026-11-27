using System.ComponentModel;
using Semaphore.Cli.Dashboard;
using Semaphore.Core;
using Semaphore.Core.Sessions;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Semaphore.Cli.Commands;

public sealed class NewSettings : CommandSettings
{
    [CommandArgument(0, "<projet>")]
    [Description("Nom d'un projet de ~/Projects ou chemin d'un dossier.")]
    public string Project { get; init; } = "";

    [CommandOption("-n|--name <NOM>")]
    [Description("Nom d'affichage de la session Claude.")]
    public string? Name { get; init; }

    [CommandOption("-m|--message <TEXTE>")]
    [Description("Premier message envoyé à la session.")]
    public string? Message { get; init; }

    [CommandOption("--model <MODÈLE>")]
    public string? Model { get; init; }

    [CommandOption("--effort <NIVEAU>")]
    [Description("low, medium, high, xhigh ou max.")]
    public string? Effort { get; init; }

    [CommandOption("--agent <AGENT>")]
    public string? Agent { get; init; }

    [CommandOption("--permission-mode <MODE>")]
    [Description("acceptEdits, auto, bypassPermissions, manual, dontAsk ou plan.")]
    public string? PermissionMode { get; init; }

    [CommandOption("--worktree <NOM>")]
    [Description("Crée un worktree git pour la session.")]
    public string? Worktree { get; init; }

    [CommandOption("--from <SESSION>")]
    [Description("Reprend une session existante en la dupliquant (--resume --fork-session).")]
    public string? From { get; init; }

    [CommandOption("--bg")]
    [Description("Lance la session sans basculer dessus.")]
    public bool Background { get; init; }
}

public sealed class NewCommand : Command<NewSettings>
{
    private readonly SessionCatalog _catalog;
    private readonly SessionActions _actions;
    private readonly SessionLauncher _launcher;
    private readonly DashboardCommand _dashboard;

    public NewCommand(SessionCatalog catalog, SessionActions actions, SessionLauncher launcher, DashboardCommand dashboard)
    {
        _catalog = catalog;
        _actions = actions;
        _launcher = launcher;
        _dashboard = dashboard;
    }

    public override int Execute(CommandContext context, NewSettings s, CancellationToken cancellationToken)
    {
        var request = new NewSessionRequest
        {
            Project = s.Project, Name = s.Name, Message = s.Message, Model = s.Model, Effort = s.Effort,
            Agent = s.Agent, PermissionMode = s.PermissionMode, Worktree = s.Worktree,
            From = s.From is null ? null : _catalog.Find(s.From)
        };
        var trust = _actions.TrustWarning(s.Project);
        var launched = _launcher.Launch(request);
        var target = launched.Target;
        if (launched.Warning != null) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(launched.Warning)}[/]");
        if (trust != null) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(trust)}[/]");
        AnsiConsole.MarkupLine($"[green]✓[/] Session lancée ([blue]{Markup.Escape(target)}[/]).");
        if (s.Background) return 0;
        _actions.GoToWindow(target);
        return AttachFlow.Continue(_actions, _dashboard, cancellationToken);
    }
}

public sealed class GoCommand : Command<SessionArgSettings>
{
    private readonly SessionCatalog _catalog;
    private readonly SessionActions _actions;

    private readonly DashboardCommand _dashboard;

    public GoCommand(SessionCatalog catalog, SessionActions actions, DashboardCommand dashboard)
    {
        _catalog = catalog;
        _actions = actions;
        _dashboard = dashboard;
    }

    public override int Execute(CommandContext context, SessionArgSettings settings, CancellationToken cancellationToken)
    {
        var session = _catalog.Find(settings.Session);
        AnsiConsole.MarkupLine($"[grey]Pour revenir : [/][cyan]{Markup.Escape(_actions.ReturnShortcut())}[/] [grey](tableau de bord)[/]");
        _actions.Go(session);
        return AttachFlow.Continue(_actions, _dashboard, cancellationToken);
    }
}

public sealed class SendSettings : SessionArgSettings
{
    [CommandArgument(1, "<texte>")]
    [Description("Message à envoyer (validé par Entrée).")]
    public string Text { get; init; } = "";

    [CommandOption("-y|--yes")]
    [Description("Confirme l'envoi même si la session attend une réponse.")]
    public bool Yes { get; init; }
}

/// <summary>Confirmation explicite avant d'écrire dans une session qui attend une réponse (le texte serait pris pour cette réponse).</summary>
public static class WaitingGuard
{
    public static bool Confirm(SessionView session, bool yes)
    {
        if (!session.IsWaitingForAnswer || yes) return true;
        if (!AnsiConsole.Profile.Capabilities.Interactive)
            throw new SemException($"« {session.Name} » attend une réponse : ajoute --yes pour envoyer quand même.");
        return AnsiConsole.Confirm(Prompt(session), defaultValue: false);
    }

    /// <summary>
    /// Question posée avant d'écrire dans une session qui attend une réponse. Quand l'attente est connue avec précision (question à choix, permission),
    /// elle est nommée et la touche <c>r</c> du tableau de bord est indiquée : c'est elle qui répond à la place du texte.
    /// </summary>
    public static string Prompt(SessionView session)
    {
        var name = Markup.Escape(session.Name);
        var precise = session.Choice != null || session.Request is { Kind: Semaphore.Core.Hooks.PendingKind.Permission };
        var what = session.Choice != null ? "une question à choix"
            : precise ? "une autorisation"
            : "une réponse (autorisation ou question)";
        var hint = precise ? " [grey](la touche r du tableau de bord y répond sans texte)[/]" : "";
        return $"[yellow]{name} attend {what}[/]{hint} : le texte serait pris pour cette réponse. Envoyer quand même ?";
    }
}

public sealed class SendCommand : Command<SendSettings>
{
    private readonly SessionCatalog _catalog;
    private readonly SessionActions _actions;

    public SendCommand(SessionCatalog catalog, SessionActions actions)
    {
        _catalog = catalog;
        _actions = actions;
    }

    public override int Execute(CommandContext context, SendSettings settings, CancellationToken cancellationToken)
    {
        var session = _catalog.FindDetailed(settings.Session);
        if (!WaitingGuard.Confirm(session, settings.Yes)) { AnsiConsole.MarkupLine("[grey]Annulé.[/]"); return 0; }
        _actions.Send(session, settings.Text, allowWaiting: true);
        AnsiConsole.MarkupLine($"[green]✓[/] Message envoyé à {Markup.Escape(session.Name)}.");
        return 0;
    }
}

public sealed class CompactSettings : SessionArgSettings
{
    [CommandArgument(1, "[instructions]")]
    [Description("Instructions de résumé passées à /compact.")]
    public string? Instructions { get; init; }

    [CommandOption("-y|--yes")]
    [Description("Confirme même si la session attend une réponse.")]
    public bool Yes { get; init; }
}

public sealed class CompactCommand : Command<CompactSettings>
{
    private readonly SessionCatalog _catalog;
    private readonly SessionActions _actions;

    public CompactCommand(SessionCatalog catalog, SessionActions actions)
    {
        _catalog = catalog;
        _actions = actions;
    }

    public override int Execute(CommandContext context, CompactSettings settings, CancellationToken cancellationToken)
    {
        var session = _catalog.FindDetailed(settings.Session);
        if (!WaitingGuard.Confirm(session, settings.Yes)) { AnsiConsole.MarkupLine("[grey]Annulé.[/]"); return 0; }
        _actions.Compact(session, settings.Instructions, allowWaiting: true);
        AnsiConsole.MarkupLine($"[green]✓[/] /compact envoyé à {Markup.Escape(session.Name)}.");
        return 0;
    }
}

public sealed class CloseSettings : SessionArgSettings
{
    [CommandOption("-y|--yes")]
    [Description("Ne demande pas de confirmation.")]
    public bool Yes { get; init; }
}

/// <summary>Confirmation de fermeture, renforcée si la session travaille ou attend.</summary>
public static class CloseGuard
{
    public static string Prompt(SessionView s)
    {
        var name = Markup.Escape(s.Name);
        return s.State switch
        {
            SessionState.Running => $"[red]Claude travaille encore : la tâche sera interrompue.[/] Fermer [bold]{name}[/] ?",
            _ when s.IsWaitingForAnswer => $"[yellow]{name} attend une réponse.[/] Fermer [bold]{name}[/] quand même ?",
            _ => $"Fermer [bold]{name}[/] ?"
        };
    }

    /// <summary>Vrai si la fermeture est confirmée (--yes, ou réponse de l'utilisateur).</summary>
    public static bool Confirm(SessionView s, bool yes)
    {
        if (yes) return true;
        if (!AnsiConsole.Profile.Capabilities.Interactive)
            throw new SemException("Confirmation impossible hors terminal interactif : ajoute --yes.");
        return AnsiConsole.Confirm(Prompt(s), defaultValue: false);
    }
}

public sealed class CloseCommand : Command<CloseSettings>
{
    private readonly SessionCatalog _catalog;
    private readonly SessionActions _actions;

    public CloseCommand(SessionCatalog catalog, SessionActions actions)
    {
        _catalog = catalog;
        _actions = actions;
    }

    public override int Execute(CommandContext context, CloseSettings settings, CancellationToken cancellationToken)
    {
        var session = _catalog.FindDetailed(settings.Session);
        if (!CloseGuard.Confirm(session, settings.Yes)) { AnsiConsole.MarkupLine("[grey]Annulé.[/]"); return 0; }
        AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(_actions.Close(session, allowWaiting: true))}");
        return 0;
    }
}

public sealed class ClearSettings : SessionArgSettings
{
    [CommandOption("-y|--yes")]
    [Description("Ne demande pas de confirmation.")]
    public bool Yes { get; init; }
}

public sealed class ClearCommand : Command<ClearSettings>
{
    private readonly SessionCatalog _catalog;
    private readonly SessionActions _actions;

    public ClearCommand(SessionCatalog catalog, SessionActions actions)
    {
        _catalog = catalog;
        _actions = actions;
    }

    public override int Execute(CommandContext context, ClearSettings settings, CancellationToken cancellationToken)
    {
        var session = _catalog.FindDetailed(settings.Session);
        if (!settings.Yes)
        {
            if (!AnsiConsole.Profile.Capabilities.Interactive)
                throw new SemException("Confirmation impossible hors terminal interactif : ajoute --yes.");
            if (!AnsiConsole.Confirm($"Effacer le contexte de [bold]{Markup.Escape(session.Name)}[/] (/clear) ?", defaultValue: false))
            {
                AnsiConsole.MarkupLine("[grey]Annulé.[/]");
                return 0;
            }
        }
        if (!WaitingGuard.Confirm(session, settings.Yes)) { AnsiConsole.MarkupLine("[grey]Annulé.[/]"); return 0; }
        _actions.Clear(session, allowWaiting: true);
        AnsiConsole.MarkupLine($"[green]✓[/] /clear envoyé à {Markup.Escape(session.Name)}.");
        return 0;
    }
}
