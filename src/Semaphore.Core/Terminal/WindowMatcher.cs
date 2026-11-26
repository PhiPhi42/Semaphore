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
