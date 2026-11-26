using System.Net.Sockets;
using System.Text.Json;

namespace Semaphore.Core.Host;

/// <summary>
/// Connexion d'un client à l'hôte, servie par un thread dédié : requêtes JSON en série, et, après <c>attach</c>, flux d'entrée du client vers
/// la session. La sortie de la session et les événements passent par une file bornée vidée par un fil d'écriture propre à la connexion : la
/// pompe du pseudo-terminal ne bloque jamais sur un client lent. Quand la file dépasse son seuil, la sortie en attente est abandonnée, un
/// événement <see cref="HostEvent.Slow"/> est envoyé et la connexion est fermée ; la session, elle, continue.
/// </summary>
internal sealed class HostConnection : IDisposable
{
    private readonly SessionHost _host;
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly object _writeLock = new(); // une trame à la fois sur la socket (réponses directes et fil d'écriture)
    private readonly object _queueLock = new();
    private readonly Queue<byte[]> _queue = new();
    private readonly long _maxQueuedBytes;
    private long _queuedBytes;
    private bool _closing; // plus rien n'est accepté ; le fil d'écriture vide ce qui reste puis ferme
    private HostSession? _attachedTo;
    private int _disposed;

    internal HostConnection(SessionHost host, Socket socket, long maxQueuedBytes, TimeSpan sendTimeout)
    {
        _host = host;
        _socket = socket;
        _maxQueuedBytes = maxQueuedBytes;
        _socket.SendTimeout = (int)sendTimeout.TotalMilliseconds;
        _stream = new NetworkStream(socket, ownsSocket: false);
        new Thread(WriteLoop) { IsBackground = true, Name = "sem-host-ecriture" }.Start();
    }

    /// <summary>Session à laquelle cette connexion est attachée (ses trames d'entrée lui sont destinées).</summary>
    internal HostSession? AttachedTo
    {
        get => Volatile.Read(ref _attachedTo);
        set => Volatile.Write(ref _attachedTo, value);
    }

    /// <summary>Retire l'attache si c'est encore à <paramref name="session"/> (une attache remplacée ne doit plus écrire dans la session).</summary>
    internal void ClearAttachment(HostSession session)
    {
        if (ReferenceEquals(AttachedTo, session)) AttachedTo = null;
    }

    internal void Serve()
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0 && HostProtocol.ReadFrame(_stream, HostProtocol.MaxRequestPayload) is { } frame)
            {
                switch (frame.Type)
                {
                    case FrameType.Request:
                        HandleRequest(frame.Payload);
                        break;
                    case FrameType.Input:
                        try
                        {
                            // Seule l'attache courante écrit : une attache remplacée ou coupée pour lenteur n'est plus écoutée.
                            if (AttachedTo is { } session && session.IsAttachedTo(this)) session.WriteInput(frame.Payload);
                        }
                        catch (SemException)
                        {
                            // session terminée : l'événement de fin l'a déjà signalé au client
                        }
                        break;
                    default:
                        throw new HostProtocolException($"Trame inattendue du client ({frame.Type}).");
                }
            }
        }
        catch (Exception ex) when (ex is HostProtocolException or IOException or SocketException or ObjectDisposedException)
        {
            _host.Log($"Connexion fermée ({ex.GetType().Name} : {ex.Message})");
        }
        catch (Exception ex)
        {
            _host.Log($"Erreur inattendue sur une connexion ({ex})");
        }
        finally
        {
            Dispose();
            _host.OnConnectionClosed(this);
        }
    }

    private void HandleRequest(byte[] payload)
    {
        HostRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(payload, HostJson.Default.HostRequest);
        }
        catch (JsonException)
        {
            request = null;
        }
        if (request is null)
        {
            SendResponse(new HostResponse { Ok = false, Code = "badrequest", Error = "Requête illisible." });
            return;
        }
        if (_host.Handle(request, this) is { } response) SendResponse(response);
    }

    /// <summary>Réponse à une requête : écrite tout de suite (le client l'attend), avant toute sortie mise en file.</summary>
    internal void SendResponse(HostResponse response)
    {
        var frame = HostProtocol.BuildFrame(FrameType.Response, JsonSerializer.SerializeToUtf8Bytes(response, HostJson.Default.HostResponse));
        lock (_writeLock) _stream.Write(frame);
    }

    internal void SendEvent(string kind, int? exitCode) =>
        Enqueue(HostProtocol.BuildFrame(FrameType.Event, JsonSerializer.SerializeToUtf8Bytes(new HostEvent { Kind = kind, ExitCode = exitCode }, HostJson.Default.HostEvent)),
            isOutput: false);

    /// <summary>Met une trame de sortie en file ; faux si le client est trop lent (connexion coupée) ou parti.</summary>
    internal bool TrySendFrame(FrameType type, ReadOnlySpan<byte> payload) => Enqueue(HostProtocol.BuildFrame(type, payload), isOutput: true);

    private bool Enqueue(byte[] frame, bool isOutput)
    {
        lock (_queueLock)
        {
            if (_closing) return false;
            if (isOutput && _queuedBytes + frame.Length > _maxQueuedBytes)
            {
                // Client qui ne lit plus : on jette ce qui attend, on le prévient (si sa socket se débloque un jour) et on ferme.
                _host.Log($"Client trop lent ({_queuedBytes} octets en attente) : déconnecté.");
                _queue.Clear();
                _queue.Enqueue(HostProtocol.BuildFrame(FrameType.Event,
                    JsonSerializer.SerializeToUtf8Bytes(new HostEvent { Kind = HostEvent.Slow }, HostJson.Default.HostEvent)));
                _queuedBytes = 0;
                _closing = true;
                Monitor.PulseAll(_queueLock);
                return false;
            }
            _queue.Enqueue(frame);
            _queuedBytes += frame.Length;
            Monitor.PulseAll(_queueLock);
            return true;
        }
    }

    private void WriteLoop()
    {
        try
        {
            while (true)
            {
                byte[] frame;
                lock (_queueLock)
                {
                    while (_queue.Count == 0)
                    {
                        if (_closing) return; // vidée : fin
                        Monitor.Wait(_queueLock);
                    }
                    frame = _queue.Dequeue();
                    _queuedBytes -= frame.Length;
                }
                lock (_writeLock) _stream.Write(frame);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // client parti, ou bloqué au-delà de l'échéance d'envoi
        }
        catch (Exception ex)
        {
            _host.Log($"Erreur inattendue du fil d'écriture ({ex})");
        }
        finally
        {
            Dispose();
        }
    }

    /// <summary>Attend (au plus <paramref name="timeout"/>) que le fil d'écriture ait vidé la file.</summary>
    internal void Drain(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (_queueLock)
                if (_queue.Count == 0) return;
            Thread.Sleep(10);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_queueLock)
        {
            _closing = true;
            _queue.Clear();
            _queuedBytes = 0;
            Monitor.PulseAll(_queueLock);
        }
        AttachedTo?.Detach(this);
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // déjà fermée par le client
        }
        _socket.Dispose();
    }
}
