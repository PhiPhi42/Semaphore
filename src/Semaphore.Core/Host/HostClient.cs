using System.Net.Sockets;
using System.Text.Json;

namespace Semaphore.Core.Host;

/// <summary>Ce que le client d'attache utilise d'un canal vers l'hôte (remplaçable par un faux dans les tests).</summary>
public interface IHostChannel : IDisposable
{
    void Send(HostRequest request);

    /// <summary>Envoie des octets bruts à la session attachée.</summary>
    void SendInput(ReadOnlySpan<byte> data);

    /// <summary>Trame suivante ; null si la connexion est fermée. Se débloque quand le canal est libéré.</summary>
    Frame? ReadFrame();
}

/// <summary>
/// Canal ouvert vers l'hôte : requêtes JSON en série et, après <c>attach</c>, trames d'entrée/sortie. Un canal sert à l'attache
/// d'une session (une seule par session : la nouvelle remplace l'ancienne) ; les requêtes ordinaires en ouvrent un éphémère.
/// </summary>
public sealed class HostChannel : IHostChannel
{
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly object _writeLock = new();

    private HostChannel(Socket socket)
    {
        _socket = socket;
        _stream = new NetworkStream(socket, ownsSocket: false);
    }

    /// <summary>Ouvre un canal ; <see cref="SocketException"/> si aucun hôte n'écoute.</summary>
    public static HostChannel Connect(string socketPath)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            return new HostChannel(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Délai maximal d'attente d'une trame (0 : illimité).</summary>
    public TimeSpan ReceiveTimeout
    {
        get => TimeSpan.FromMilliseconds(_socket.ReceiveTimeout);
        set => _socket.ReceiveTimeout = (int)value.TotalMilliseconds;
    }

    public void Send(HostRequest request)
    {
        lock (_writeLock) HostProtocol.WriteJson(_stream, FrameType.Request, request, HostJson.Default.HostRequest);
    }

    /// <summary>Envoie des octets bruts à la session attachée.</summary>
    public void SendInput(ReadOnlySpan<byte> data)
    {
        lock (_writeLock) HostProtocol.WriteFrame(_stream, FrameType.Input, data);
    }

    /// <summary>Trame suivante ; null si l'hôte a fermé la connexion.</summary>
    public Frame? ReadFrame() => HostProtocol.ReadFrame(_stream);

    public static HostResponse ParseResponse(Frame frame) =>
        JsonSerializer.Deserialize(frame.Payload, HostJson.Default.HostResponse) ?? throw new HostProtocolException("Réponse vide.");

    public static HostEvent ParseEvent(Frame frame) =>
        JsonSerializer.Deserialize(frame.Payload, HostJson.Default.HostEvent) ?? throw new HostProtocolException("Événement vide.");

    /// <summary>Lit jusqu'à la prochaine réponse (les trames de sortie et d'événement qui la précéderaient sont ignorées).</summary>
    public HostResponse ReadResponse()
    {
        while (ReadFrame() is { } frame)
            if (frame.Type == FrameType.Response) return ParseResponse(frame);
        throw new HostProtocolException("L'hôte a fermé la connexion sans répondre.");
    }

    public void Dispose()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // déjà fermée
        }
        _socket.Dispose();
    }
}

/// <summary>
/// Client de l'hôte de sessions : une requête = une connexion. Peut démarrer l'hôte à la demande (<c>launch</c>) quand il ne répond pas.
/// </summary>
public sealed class HostClient
{
    private static readonly TimeSpan DefaultStartTimeout = TimeSpan.FromSeconds(15); // .NET démarre lentement sur une machine chargée
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(30);

    private const int MaxRestartAttempts = 5;
    private static readonly TimeSpan RestartPause = TimeSpan.FromMilliseconds(300);

    private readonly Action? _launch;
    private readonly TimeSpan _startTimeout;
    private readonly bool _verifySocket;

    /// <param name="socketPath">Socket de l'hôte.</param>
    /// <param name="launch">Démarre l'hôte (détaché) ; sans valeur, l'hôte n'est jamais démarré par le client.</param>
    /// <param name="startTimeout">Attente maximale de la disponibilité de l'hôte après son lancement.</param>
    /// <param name="verifySocket">Vérifie (Unix) le dossier de la socket (à nous, 0700, pas un lien) et la socket avant chaque connexion.</param>
    public HostClient(string socketPath, Action? launch = null, TimeSpan? startTimeout = null, bool verifySocket = false)
    {
        _verifySocket = verifySocket;
        SocketPath = socketPath;
        _launch = launch;
        _startTimeout = startTimeout ?? DefaultStartTimeout;
    }

    public string SocketPath { get; }

    /// <summary>Vrai si le client sait démarrer l'hôte.</summary>
    public bool CanLaunch => _launch is not null;

    /// <summary>Vrai si un hôte écoute sur cette socket.</summary>
    public static bool CanConnect(string socketPath)
    {
        try
        {
            using var channel = HostChannel.Connect(socketPath);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            return false;
        }
    }

    /// <summary>Ouvre un canal ; avec <paramref name="autoStart"/>, démarre l'hôte s'il ne répond pas.</summary>
    /// <exception cref="SemException">Hôte injoignable (ou impossible à démarrer), dossier ou socket non sûrs.</exception>
    public HostChannel Open(bool autoStart)
    {
        if (TryOpen() is { } channel) return channel;
        if (!autoStart || _launch is null) throw new SemException("L'hôte de sessions ne répond pas (aucune session native n'est ouverte).");

        try
        {
            _launch();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not SemException)
        {
            throw new SemException($"Impossible de démarrer l'hôte de sessions : {ex.Message}", ex);
        }
        var deadline = DateTime.UtcNow + _startTimeout;
        var delay = 25;
        while (DateTime.UtcNow < deadline)
        {
            if (TryOpen() is { } started) return started;
            Thread.Sleep(delay);
            delay = Math.Min(delay * 2, 250);
        }
        throw new SemException("L'hôte de sessions n'a pas démarré à temps (voir ~/.cache/semaphore/host.log).");
    }

    // Le client confie son environnement à l'hôte (clés d'API comprises) : le dossier et la socket sont vérifiés avant chaque connexion.
    private HostChannel? TryOpen()
    {
        if (_verifySocket) HostPaths.VerifySocket(SocketPath);
        try
        {
            return HostChannel.Connect(SocketPath);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            return null;
        }
    }

    /// <summary>Envoie la requête et renvoie la réponse, succès ou refus (<see cref="HostResponse.Ok"/>) ; null si l'hôte est injoignable et non démarré.</summary>
    /// <param name="replyTimeout">Attente maximale de la réponse (30 s par défaut).</param>
    public HostResponse? TryCall(HostRequest request, bool autoStart = false, TimeSpan? replyTimeout = null)
    {
        // Un hôte qui s'éteint (inactivité) refuse ou coupe : on laisse la socket disparaître puis on relance un hôte, quelques fois.
        for (var attempt = 0; ; attempt++)
        {
            if (_verifySocket) HostPaths.VerifySocket(SocketPath); // une erreur de sécurité se voit, elle n'est jamais prise pour « pas d'hôte »
            HostChannel channel;
            try
            {
                channel = Open(autoStart);
            }
            catch (SemException) when (!autoStart)
            {
                return null;
            }
            var retry = autoStart && attempt < MaxRestartAttempts;
            using (channel)
            {
                try
                {
                    channel.ReceiveTimeout = replyTimeout ?? ReplyTimeout;
                    channel.Send(request);
                    var response = channel.ReadResponse();
                    if (response.Code == HostProtocol.StoppingCode && retry)
                    {
                        Thread.Sleep(RestartPause);
                        continue;
                    }
                    return response;
                }
                catch (HostProtocolException) when (retry)
                {
                    Thread.Sleep(RestartPause); // fermée sans réponse : l'hôte s'arrêtait
                    continue;
                }
                catch (Exception ex) when (ex is IOException or SocketException or HostProtocolException or JsonException)
                {
                    throw new SemException($"Échange avec l'hôte de sessions impossible : {ex.Message}", ex);
                }
            }
        }
    }

    /// <summary>Comme <see cref="TryCall"/>, mais un refus de l'hôte devient une <see cref="SemException"/> et un hôte injoignable aussi.</summary>
    public HostResponse Call(HostRequest request, bool autoStart = false)
    {
        var response = TryCall(request, autoStart) ?? throw new SemException("L'hôte de sessions ne répond pas (aucune session native n'est ouverte).");
        return response.Ok ? response : throw new SemException(response.Error ?? "L'hôte de sessions a refusé la demande.");
    }
}
