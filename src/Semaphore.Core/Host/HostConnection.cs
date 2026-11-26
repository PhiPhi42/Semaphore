using System.Net.Sockets;
using System.Text.Json;

namespace Semaphore.Core.Host;

/// <summary>
/// Connexion d'un client à l'hôte, servie par un thread dédié : requêtes JSON en série, et, après <c>attach</c>, flux d'entrée
/// du client vers la session et flux de sortie de la session vers le client. Les écritures sont sérialisées.
/// </summary>
internal sealed class HostConnection : IDisposable
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    private readonly SessionHost _host;
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly object _writeLock = new();
    private HostSession? _attachedTo;
    private int _disposed;

    internal HostConnection(SessionHost host, Socket socket)
    {
        _host = host;
        _socket = socket;
        _socket.SendTimeout = (int)SendTimeout.TotalMilliseconds;
        _stream = new NetworkStream(socket, ownsSocket: false);
    }

    /// <summary>Session à laquelle cette connexion est attachée (ses trames d'entrée lui sont destinées).</summary>
    internal HostSession? AttachedTo
    {
        get => Volatile.Read(ref _attachedTo);
        set => Volatile.Write(ref _attachedTo, value);
    }

    internal void Serve()
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0 && HostProtocol.ReadFrame(_stream) is { } frame)
            {
                switch (frame.Type)
                {
                    case FrameType.Request:
                        HandleRequest(frame.Payload);
                        break;
                    case FrameType.Input:
                        try
                        {
                            AttachedTo?.WriteInput(frame.Payload);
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

    internal void SendResponse(HostResponse response)
    {
        lock (_writeLock)
            HostProtocol.WriteJson(_stream, FrameType.Response, response, HostJson.Default.HostResponse);
    }

    internal void SendEvent(string kind, int? exitCode) =>
        TrySend(() => HostProtocol.WriteJson(_stream, FrameType.Event, new HostEvent { Kind = kind, ExitCode = exitCode }, HostJson.Default.HostEvent));

    /// <summary>Envoie une trame ; faux (et connexion fermée) si le client ne la reçoit pas.</summary>
    internal bool TrySendFrame(FrameType type, ReadOnlySpan<byte> payload)
    {
        try
        {
            lock (_writeLock) HostProtocol.WriteFrame(_stream, type, payload);
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Dispose();
            return false;
        }
    }

    private void TrySend(Action write)
    {
        try
        {
            lock (_writeLock) write();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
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
