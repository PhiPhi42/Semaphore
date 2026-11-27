using System.Net.Sockets;
using Semaphore.Core.Pty;
using Semaphore.Core.Terminal;

namespace Semaphore.Core.Host;

/// <summary>Réglages de l'hôte de sessions.</summary>
/// <param name="SocketPath">Chemin de la socket de domaine Unix.</param>
public sealed record HostOptions(string SocketPath)
{
    /// <summary>Délai sans session ni client avant l'arrêt de l'hôte ; <see cref="TimeSpan.Zero"/> : jamais.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public Action<string>? Log { get; init; }

    /// <summary>Fabrique des pseudo-terminaux (remplaçable pour les tests).</summary>
    public Func<PtyStartInfo, IPseudoTerminal> PtyFactory { get; init; } = PseudoTerminal.Start;

    /// <summary>Version de sem, renvoyée par <c>ping</c>.</summary>
    public string Version { get; init; } = "";

    /// <summary>Sortie en attente d'un client attaché au-delà de laquelle il est déconnecté (il ne lit plus). La session, elle, continue.</summary>
    public long MaxQueuedBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Délai maximal d'envoi d'une trame à un client avant de le déconnecter.</summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Délai maximal d'une écriture dans l'entrée d'une session (enfant qui ne lit plus) avant de répondre par une erreur.</summary>
    public TimeSpan InputDeadline { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Hôte de sessions : possède les pseudo-terminaux et sert les clients sur une socket locale (protocole : <see cref="HostProtocol"/>).
/// Une exception sur une session ou une connexion est journalisée et ne touche jamais l'hôte ni les autres sessions.
/// S'arrête seul après <see cref="HostOptions.IdleTimeout"/> sans session ni client.
/// </summary>
/// <summary>Création refusée parce que l'hôte s'arrête.</summary>
internal sealed class HostStoppingException : Exception;

public sealed class SessionHost : IDisposable
{
    private readonly HostOptions _options;
    private readonly object _gate = new();
    private readonly List<HostSession> _sessions = [];
    private readonly HashSet<HostConnection> _connections = [];
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private Socket? _listener;
    private int _nextId;
    private long _lastActivity = Environment.TickCount64;
    private bool _stopping;

    public SessionHost(HostOptions options) => _options = options;

    /// <summary>Se termine quand l'hôte est arrêté (inactivité, <c>shutdown</c>, <see cref="Stop"/>).</summary>
    public Task Stopped => _stopped.Task;

    internal void Log(string message)
    {
        try
        {
            _options.Log?.Invoke(message);
        }
        catch (Exception)
        {
            // le journal ne doit jamais faire tomber l'hôte
        }
    }

    /// <summary>Ouvre la socket et commence à servir.</summary>
    /// <exception cref="SemException">Un hôte répond déjà sur cette socket, ou la socket ne peut pas être ouverte.</exception>
    public void Start()
    {
        var path = _options.SocketPath;
        if (File.Exists(path))
        {
            if (HostClient.CanConnect(path)) throw new SemException("Un hôte de sessions répond déjà sur cette socket.");
            File.Delete(path); // reste d'un hôte tombé
        }
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(32);
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            listener.Dispose();
            throw new SemException($"Impossible d'ouvrir la socket de l'hôte ({path}) : {ex.Message}", ex);
        }
        _listener = listener;
        Touch();
        _ = Task.Run(() => AcceptLoop(listener));
        if (_options.IdleTimeout > TimeSpan.Zero) _ = Task.Run(IdleLoop);
        Log($"Hôte démarré (pid {Environment.ProcessId}, socket {path}).");
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
        }
        FinishStop();
    }

    // L'arrêt est décidé (et _stopping posé) par l'appelant sous le verrou de l'hôte : ensuite plus aucune création n'est acceptée.
    private void FinishStop()
    {
        List<HostSession> sessions;
        List<HostConnection> connections;
        lock (_gate)
        {
            sessions = [.. _sessions];
            connections = [.. _connections];
        }
        _cts.Cancel();
        try
        {
            _listener?.Dispose();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // déjà fermée
        }
        foreach (var session in sessions) Guarded(session.Terminate);
        try
        {
            Task.WaitAll(sessions.Select(s => s.WaitForExit()).ToArray(), TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // un enfant qui ne répond plus ne retarde pas l'arrêt
        }
        foreach (var connection in connections) Guarded(() => connection.Drain(TimeSpan.FromMilliseconds(300))); // laisse partir les événements de fin
        foreach (var connection in connections) Guarded(connection.Dispose);
        try
        {
            File.Delete(_options.SocketPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // sera retirée au prochain démarrage
        }
        Log("Hôte arrêté.");
        _stopped.TrySetResult();
    }

    public void Dispose() => Stop();

    private void Guarded(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log($"Erreur ignorée à l'arrêt ({ex.GetType().Name} : {ex.Message})");
        }
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);

    private async Task AcceptLoop(Socket listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var socket = await listener.AcceptAsync(_cts.Token).ConfigureAwait(false);
                var connection = new HostConnection(this, socket, _options.MaxQueuedBytes, _options.SendTimeout);
                lock (_gate)
                {
                    if (_stopping)
                    {
                        connection.Dispose();
                        return;
                    }
                    _connections.Add(connection);
                }
                Touch();
                new Thread(connection.Serve) { IsBackground = true, Name = "sem-host-connexion" }.Start();
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log($"Acceptation en échec ({ex.GetType().Name} : {ex.Message})");
                try
                {
                    await Task.Delay(200, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task IdleLoop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                // Décision et drapeau dans le même verrou : une création qui arrive après est refusée (le client relance un hôte).
                bool idle;
                lock (_gate)
                {
                    idle = !_stopping && _sessions.Count == 0 && _connections.Count == 0
                        && TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastActivity)) >= _options.IdleTimeout;
                    if (idle) _stopping = true;
                }
                if (!idle) continue;
                Log("Aucune session ni client : arrêt de l'hôte.");
                FinishStop();
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // arrêt demandé
        }
    }

    internal void OnConnectionClosed(HostConnection connection)
    {
        lock (_gate) _connections.Remove(connection);
        Touch();
    }

    /// <summary>Traite une requête ; null quand la réponse a déjà été écrite (attach : elle doit précéder la sortie).</summary>
    internal HostResponse? Handle(HostRequest request, HostConnection connection)
    {
        // Ping et arrêt restent possibles entre versions de protocole : on peut toujours savoir quelle version tourne et arrêter l'hôte pour passer à la nouvelle.
        if (request.V != HostProtocol.Version && request.Op is not (HostOps.Ping or HostOps.Shutdown))
            return Refused(HostProtocol.VersionMismatchCode,
                $"Version de protocole incompatible : l'hôte parle la version {HostProtocol.Version}, ce client la version {request.V}. " +
                "Mets sem à jour des deux côtés, puis arrête l'hôte (fermer ses sessions suffit : il s'éteint seul après quelques secondes).");
        try
        {
            return request.Op switch
            {
                HostOps.Ping => Ok(new HostResponse { HostVersion = _options.Version, HostPid = Environment.ProcessId }),
                HostOps.List => List(),
                HostOps.Create => Create(request),
                HostOps.Write => WithSession(request, s => s.WriteInput(Convert.FromBase64String(request.Data ?? ""))),
                HostOps.WriteLine => WithSession(request, s => s.WriteLine(request.Text ?? "", request.ClearInput)),
                HostOps.Resize => WithSession(request, s => s.Resize(request.Cols ?? 0, request.Rows ?? 0)),
                HostOps.Rename => Rename(request),
                HostOps.SetMetadata => SetMetadata(request),
                HostOps.Move => Move(request),
                HostOps.Restart => WithSession(request, s => s.Restart(_options.PtyFactory)),
                HostOps.Close => Close(request),
                HostOps.Attach => Attach(request, connection),
                HostOps.Detach => Detach(connection),
                HostOps.Shutdown => RequestShutdown(),
                _ => Refused("unknown", $"Opération inconnue : {request.Op}")
            };
        }
        catch (HostStoppingException)
        {
            return Refused(HostProtocol.StoppingCode, "L'hôte s'arrête : réessayez, un nouvel hôte sera démarré.");
        }
        catch (SemException ex)
        {
            return Refused("error", ex.Message);
        }
        catch (FormatException)
        {
            return Refused("badrequest", "Données illisibles (base64 attendu).");
        }
        catch (Exception ex)
        {
            Log($"Erreur interne sur « {request.Op} » ({ex})");
            return Refused("internal", $"Erreur interne de l'hôte : {ex.Message}");
        }
    }

    private static HostResponse Ok(HostResponse? response = null)
    {
        response ??= new HostResponse();
        response.Ok = true;
        return response;
    }

    private static HostResponse Refused(string code, string message) => new() { Ok = false, Code = code, Error = message };

    private HostResponse List()
    {
        lock (_gate)
            return Ok(new HostResponse
            {
                Sessions = _sessions.OrderBy(s => s.Group, StringComparer.Ordinal).ThenBy(s => s.Position).Select(s => s.ToInfo()).ToList()
            });
    }

    private HostResponse Create(HostRequest request)
    {
        var group = request.Group?.Trim();
        if (string.IsNullOrEmpty(group)) throw new SemException("Groupe de session manquant.");
        if (request.Command is not { Count: > 0 }) throw new SemException("Aucune commande à lancer.");
        if (string.IsNullOrWhiteSpace(request.Cwd)) throw new SemException("Dossier de travail manquant.");

        lock (_gate)
        {
            if (_stopping) throw new HostStoppingException();
            var position = request.Position ?? FirstFreePosition(group);
            if (position < 0) throw new SemException("Rang de session invalide.");
            if (IsTaken(group, position)) throw new SemException($"Le rang {position} est déjà pris dans « {group} ».");

            var session = new HostSession($"s{++_nextId}", group, position, TextSanitizer.StripControl(request.Title), request.Cwd, request.Command,
                request.Env, request.Cols, request.Rows, Log, _options.InputDeadline);
            session.StartPty(_options.PtyFactory);
            _sessions.Add(session);
            Touch();
            Log($"Session {session.Id} créée ({session.Target}, {request.Command[0]}).");
            return Ok(new HostResponse { Id = session.Id, Target = session.Target });
        }
    }

    private int FirstFreePosition(string group)
    {
        var free = 1; // le rang 0 appartient au tableau de bord
        while (IsTaken(group, free)) free++;
        return free;
    }

    private bool IsTaken(string group, int position) => _sessions.Any(s => s.Group == group && s.Position == position);

    private HostSession Find(string? target)
    {
        lock (_gate)
            return FindLocked(target);
    }

    // « s3 » (identifiant) ou « groupe:rang ».
    private HostSession FindLocked(string? target)
    {
        if (string.IsNullOrEmpty(target)) throw new SemException("Session non précisée.");
        var found = _sessions.FirstOrDefault(s => s.Id == target) ?? _sessions.FirstOrDefault(s => s.Target == target);
        return found ?? throw new SemException($"Session introuvable : {target}");
    }

    private HostResponse WithSession(HostRequest request, Action<HostSession> action)
    {
        action(Find(request.Target));
        return Ok();
    }

    private HostResponse Rename(HostRequest request)
    {
        lock (_gate)
            FindLocked(request.Target).Title = TextSanitizer.StripControl(request.Title);
        return Ok();
    }

    private HostResponse SetMetadata(HostRequest request)
    {
        if (!Enum.TryParse<HostedMetadata>(request.Key, ignoreCase: false, out var key) || !Enum.IsDefined(key))
            throw new SemException($"Métadonnée inconnue : {request.Key}");
        var value = TextSanitizer.StripControl(request.Value);
        Find(request.Target).SetMetadata(key.ToString(), value);
        return Ok();
    }

    private HostResponse Move(HostRequest request)
    {
        var destination = request.Destination ?? "";
        var colon = destination.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(destination[(colon + 1)..], out var position) || position < 0)
            throw new SemException($"Destination invalide : {destination}");
        var group = destination[..colon];
        lock (_gate)
        {
            var session = FindLocked(request.Target);
            if (session.Group == group && session.Position == position) return Ok();
            if (IsTaken(group, position)) throw new SemException($"Le rang {position} est déjà pris dans « {group} ».");
            (session.Group, session.Position) = (group, position);
        }
        return Ok();
    }

    private HostResponse Close(HostRequest request)
    {
        HostSession session;
        lock (_gate)
        {
            session = FindLocked(request.Target);
            _sessions.Remove(session);
            Touch();
        }
        session.Terminate();
        Log($"Session {session.Id} fermée.");
        return Ok();
    }

    private HostResponse? Attach(HostRequest request, HostConnection connection)
    {
        var session = Find(request.Target);
        connection.AttachedTo?.Detach(connection);
        connection.AttachedTo = session;
        session.Attach(connection, request.Cols, request.Rows, Ok(new HostResponse { Id = session.Id, Target = session.Target }));
        return null;
    }

    private HostResponse Detach(HostConnection connection)
    {
        connection.AttachedTo?.Detach(connection);
        connection.AttachedTo = null;
        return Ok();
    }

    private HostResponse RequestShutdown()
    {
        Log("Arrêt demandé par un client.");
        _ = Task.Run(async () =>
        {
            await Task.Delay(100).ConfigureAwait(false); // laisse partir la réponse
            Stop();
        });
        return Ok();
    }
}
