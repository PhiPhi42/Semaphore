namespace Semaphore.Core.Sessions;

/// <summary>
/// Masque par défaut les sessions « vides » : hors tmux, inactives, sans aucun token, en arrière-plan ou non, ET au nom automatique
/// (<c>nameSource</c> « derived » ou absent). Une session nommée par l'utilisateur, ou en arrière-plan, reste toujours affichée.
/// </summary>
public static class SessionFilter
{
    public static bool IsEmpty(SessionView s) =>
        !s.InTmux && s.State == SessionState.Idle && s.Tokens.All == 0 && s.ContextTokens == 0
        && !s.IsBackground && (string.IsNullOrEmpty(s.NameSource) || s.NameSource.Equals("derived", StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<SessionView> Visible(IReadOnlyList<SessionView> sessions, bool showAll) =>
        showAll ? sessions : sessions.Where(s => !IsEmpty(s)).ToList();
}
