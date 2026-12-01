namespace Semaphore.Core.Terminal;

/// <summary>Reconnaît la fenêtre tmux qui affiche déjà une session (attache <c>claude attach</c> ou reprise <c>claude --resume</c>).</summary>
public static class WindowMatcher
{
    /// <summary>
    /// Vrai si le panneau est dédié à cette session : option de fenêtre <c>@sem-attach</c> (jobId) ou <c>@sem-session</c>,
    /// ou, pour les fenêtres créées avant ces options, commande de démarrage « … claude attach &lt;jobId&gt; » / « … claude --resume &lt;sessionId&gt; ».
    /// </summary>
    public static bool ShowsSession(HostedSession pane, string? jobId, string sessionId)
    {
        if (jobId != null && Eq(pane.AttachId, jobId)) return true;
        if (Eq(pane.SessionId, sessionId)) return true;
        return IsAttachCommand(pane.StartCommand, jobId) || IsResumeCommand(pane.StartCommand, sessionId);
    }

    /// <summary>Id court d'une session (8 premiers caractères), celui de <c>SessionView.Id</c>.</summary>
    public static string ShortId(string sessionId) => sessionId[..Math.Min(8, sessionId.Length)];

    /// <summary>
    /// Comme <see cref="ShowsSession"/> pour une session bg : « claude attach » peut avoir été lancé avec l'id de job ou, tant que le job
    /// n'était pas connu, avec l'id court de la session.
    /// </summary>
    public static bool ShowsBackgroundSession(HostedSession pane, string? jobId, string sessionId) =>
        ShowsSession(pane, jobId, sessionId) || ShowsSession(pane, ShortId(sessionId), sessionId);

    /// <summary>Comme <see cref="Find"/>, pour une session bg (id de job ou id court).</summary>
    public static HostedSession? FindBackground(IEnumerable<HostedSession> sessions, string? jobId, string sessionId)
    {
        var matches = sessions.Where(p => ShowsBackgroundSession(p, jobId, sessionId)).ToList();
        return matches.FirstOrDefault(p => !p.Exited) ?? matches.FirstOrDefault();
    }

    /// <summary>Premier panneau vivant qui affiche la session, sinon premier panneau mort (à relancer), sinon null.</summary>
    public static HostedSession? Find(IEnumerable<HostedSession> sessions, string? jobId, string sessionId)
    {
        var matches = sessions.Where(p => ShowsSession(p, jobId, sessionId)).ToList();
        return matches.FirstOrDefault(p => !p.Exited) ?? matches.FirstOrDefault();
    }

    public static bool IsAttachCommand(string? startCommand, string? jobId) =>
        jobId != null && Tail(startCommand) is { Length: >= 3 } t && IsClaude(t[^3]) && t[^2] == "attach" && Eq(t[^1], jobId);

    public static bool IsResumeCommand(string? startCommand, string sessionId) =>
        Tail(startCommand) is { Length: >= 3 } t && IsClaude(t[^3]) && t[^2] == "--resume" && Eq(t[^1], sessionId);

    private static bool IsClaude(string token) => Path.GetFileName(token).StartsWith("claude", StringComparison.Ordinal);

    private static string[]? Tail(string? command) =>
        string.IsNullOrWhiteSpace(command)
            ? null
            : command.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim('"', '\'')).ToArray();

    private static bool Eq(string? a, string? b) => a != null && b != null && a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
