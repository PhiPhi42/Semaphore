namespace Semaphore.Core.Sessions;

/// <summary>Masque par défaut les sessions « vides » (hors tmux, inactives, sans aucun token) : anciennes sessions ou /clear récents.</summary>
public static class SessionFilter
{
    public static bool IsEmpty(SessionView s) =>
        !s.InTmux && s.State == SessionState.Idle && s.Tokens.All == 0 && s.ContextTokens == 0;

    public static IReadOnlyList<SessionView> Visible(IReadOnlyList<SessionView> sessions, bool showAll) =>
        showAll ? sessions : sessions.Where(s => !IsEmpty(s)).ToList();
}
