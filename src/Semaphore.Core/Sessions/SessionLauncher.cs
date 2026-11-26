namespace Semaphore.Core.Sessions;

public sealed record LaunchResult(string Target, string? Warning);

/// <summary>
/// Lance une session et, si un nom est demandé, le transmet à Claude Code avec <c>/rename</c> : Claude ignore <c>--name</c>
/// et nomme la session « Other ». L'envoi n'a lieu que lorsque la session est prête (fichier de session présent).
/// </summary>
public sealed class SessionLauncher
{
    private const int WaitAttempts = 40; // 40 x 500 ms = 20 s au plus
    private static readonly TimeSpan WaitStep = TimeSpan.FromMilliseconds(500);

    private readonly SessionActions _actions;
    private readonly SessionCatalog _catalog;
    private readonly Action<TimeSpan> _sleep;

    public SessionLauncher(SessionActions actions, SessionCatalog catalog, Action<TimeSpan>? sleep = null)
    {
        _actions = actions;
        _catalog = catalog;
        _sleep = sleep ?? Thread.Sleep;
    }

    public LaunchResult Launch(NewSessionRequest request)
    {
        var target = _actions.CreateSession(request);
        if (string.IsNullOrWhiteSpace(request.Name)) return new LaunchResult(target, null);

        var name = request.Name.Trim();
        SessionView? ready = null;
        for (var i = 0; i < WaitAttempts && ready is null; i++)
        {
            ready = _catalog.FindReadyInWindow(target);
            if (ready is null) _sleep(WaitStep);
        }
        if (ready is null)
            return new LaunchResult(target, $"Le nom « {name} » n'a pas été transmis à Claude : la session n'est pas prête après 20 s (dossier à approuver ?). Tape /rename {name} dans la session.");

        _sleep(TimeSpan.FromSeconds(1)); // laisse l'invite de saisie s'afficher
        try
        {
            _actions.Send(ready, "/rename " + name); // mêmes vérifications de cible que « send »
            return new LaunchResult(target, null);
        }
        catch (SemException ex)
        {
            return new LaunchResult(target, $"Le nom « {name} » n'a pas été transmis à Claude : {ex.Message}");
        }
    }
}
