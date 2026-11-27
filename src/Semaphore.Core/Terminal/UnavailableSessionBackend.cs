namespace Semaphore.Core.Terminal;

/// <summary>
/// Backend des plateformes sans hébergement de sessions (Windows, en attendant l'hôte natif du lot W2) : aucune session,
/// et toute action échoue avec un message clair. Les commandes de lecture (<c>ls</c>, <c>show</c>…) fonctionnent sans lui.
/// </summary>
public sealed class UnavailableSessionBackend : ISessionBackend
{
    public const string DefaultReason = "Les sessions hébergées ne sont pas disponibles sur cette machine.";

    public const string TmuxOnWindowsReason = "tmux n'existe pas sous Windows : choisis l'hôte natif avec « sem backend native ».";

    private readonly string _reason;

    public UnavailableSessionBackend(string? reason = null) => _reason = reason ?? DefaultReason;

    public string Name => "indisponible";
    public bool IsAvailable => false;

    public IReadOnlyList<HostedSession> List() => [];
    public bool GroupExists(string group) => false;

    public string Create(HostedSessionSpec spec) => throw Unavailable();
    public void Move(string target, string destination) => throw Unavailable();
    public void WriteLine(string id, string text, bool clearInputFirst = false) => throw Unavailable();
    public void SendKey(string id, SessionKey key) => throw Unavailable();
    public void Rename(string target, string title) => throw Unavailable();
    public void SetMetadata(string target, HostedMetadata key, string value) => throw Unavailable();
    public void Restart(string id) => throw Unavailable();
    public void Close(string target) => throw Unavailable();
    public void Go(string target) => throw Unavailable();
    public void Detach() => throw Unavailable();
    public void ConfigureChrome(string group, string returnHint) => throw Unavailable();

    private SemException Unavailable() => new(_reason);
}
