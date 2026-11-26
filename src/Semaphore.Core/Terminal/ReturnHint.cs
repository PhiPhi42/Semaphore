namespace Semaphore.Core.Terminal;

/// <summary>Raccourci tmux pour revenir au tableau de bord depuis une session.</summary>
public static class ReturnHint
{
    /// <summary>
    /// Hors tmux (sem a fait un <c>attach</c>) : détacher, <c>Ctrl+b d</c>. Dans tmux (<c>switch-client</c>) : fenêtre précédente,
    /// <c>Ctrl+b l</c>, ou, si le tableau de bord tourne dans une autre session tmux que celle de sem, session précédente, <c>Ctrl+b L</c>.
    /// </summary>
    public static string Shortcut(bool insideTmux, string? currentSession, string semSession) =>
        !insideTmux ? "Ctrl+b d"
        : currentSession is null || currentSession == semSession ? "Ctrl+b l"
        : "Ctrl+b L";

    public static string Text(string shortcut, string semName = "sem") => $"{shortcut} → retour à {semName}";
}
