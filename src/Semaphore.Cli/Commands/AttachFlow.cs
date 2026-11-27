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
        using var guard = dashboard.GuardTerminal(); // Ctrl+C, SIGTERM ou exception pendant la question : écran du shell rétabli
        try
        {
            while (actions.TakeAttachResult() is { } result)
            {
                if (result.QuitRequested)
                {
                    // Ctrl+b d : avec des sessions en cours, on demande si on garde l'hôte ou si on arrête tout (écran alternatif encore actif) ; Échap : retour à la session.
                    if (dashboard.ConfirmQuit(clearScreen: true))
                    {
                        actions.LeaveAlternateScreen();
                        dashboard.PrintExitMessage();
                        return 0;
                    }
                    if (!dashboard.ReturnToSession(result.Target)) return dashboard.RunLocal(inner: false, cancellation);
                    continue;
                }
                if (result.Message is { } message) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(message)}[/]");
                return dashboard.RunLocal(inner: false, cancellation);
            }
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            actions.LeaveAlternateScreen(); // l'écran alternatif ne doit pas rester actif si la question ou le retour échouent
            throw;
        }
    }
}
