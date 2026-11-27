namespace Semaphore.Core.Terminal;

/// <summary>Backend tmux : enveloppe <see cref="ITmux"/> (une session Claude = une fenêtre tmux à un seul panneau).</summary>
public sealed class TmuxSessionBackend : ISessionBackend
{
    private readonly ITmux _tmux;

    public TmuxSessionBackend(ITmux tmux) => _tmux = tmux;

    public string Name => "tmux";
    public bool IsAvailable => _tmux.IsAvailable;

    public IReadOnlyList<HostedSession> List() => _tmux.ListPanes().Select(ToHosted).ToList();

    public bool GroupExists(string group) => _tmux.HasSession(group);

    public string Create(HostedSessionSpec spec) =>
        _tmux.CreateWindow(spec.Group, spec.Title, spec.WorkingDirectory, spec.Command, spec.Position);

    public void Move(string target, string destination) => _tmux.MoveWindow(target, destination);

    public void WriteLine(string id, string text, bool clearInputFirst = false) => _tmux.SendLine(id, text, clearInputFirst);

    public void SendKey(string id, SessionKey key) => _tmux.SendKey(id, key switch { SessionKey.Enter => "Enter", SessionKey.Escape => "Escape", _ => "Down" });

    public void Rename(string target, string title) => _tmux.RenameWindow(target, title);

    public void SetMetadata(string target, HostedMetadata key, string value) => _tmux.SetWindowOption(target, OptionOf(key), value);

    public void Restart(string id) => _tmux.RespawnPane(id);

    public void Close(string target) => _tmux.KillWindow(target);

    public void Go(string target) => _tmux.Go(target);

    public void Detach() => _tmux.DetachClient();

    public void ConfigureChrome(string group, string returnHint) => _tmux.ConfigureStatus(group, returnHint);

    private static string OptionOf(HostedMetadata key) => key switch
    {
        HostedMetadata.DisplayName => "@sem-name",
        HostedMetadata.DisplayNameSince => "@sem-name-since",
        HostedMetadata.AttachId => "@sem-attach",
        HostedMetadata.SessionId => "@sem-session",
        HostedMetadata.Role => "@sem-role",
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, null)
    };

    public static HostedSession ToHosted(TmuxPane pane) => new()
    {
        Id = pane.PaneId,
        Target = pane.WindowTarget,
        Group = pane.Session,
        Position = pane.WindowIndex,
        Title = pane.WindowName,
        Pid = pane.PanePid,
        Role = pane.SemRole,
        DisplayName = pane.SemName,
        DisplayNameSince = pane.SemNameSince,
        AttachId = pane.SemAttach,
        SessionId = pane.SemSession,
        ForegroundCommand = pane.CurrentCommand,
        StartCommand = pane.StartCommand,
        Exited = pane.Dead,
        InputBlocked = pane.InMode
    };
}
