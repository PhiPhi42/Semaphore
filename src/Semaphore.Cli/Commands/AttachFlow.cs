using Semaphore.Cli.Dashboard;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Spectre.Console;

namespace Semaphore.Cli.Commands;

/// <summary>
/// Suite d'une attache (backend natif) pour les commandes qui attachent sans être le tableau de bord (<c>sem go</c>, <c>sem new</c>) :
/// détachement (Ctrl+b d) = on quitte ; retour au tableau de bord (Ctrl+b 0) ou fin de la session = on ouvre le tableau de bord.
/// Sous tmux (aucune issue d'attache), il n'y a rien à faire.
/// </summary>
public static class AttachFlow
{
    public static int Continue(SessionActions actions, DashboardCommand dashboard, CancellationToken cancellation)
    {
        if (actions.TakeAttachResult() is not { } result || result.QuitRequested) return 0;
        if (result.Message is { } message) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(message)}[/]");
        return dashboard.RunLocal(inner: false, cancellation);
    }
}
