using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Semaphore.Core.Host;

/// <summary>Type d'une trame du protocole client ↔ hôte.</summary>
public enum FrameType : byte
{
    /// <summary>Client → hôte : <see cref="HostRequest"/> en JSON.</summary>
    Request = 1,

    /// <summary>Hôte → client : <see cref="HostResponse"/> en JSON, une par requête.</summary>
    Response = 2,

    /// <summary>Hôte → client, après <c>attach</c> : octets bruts de la sortie de la session.</summary>
    Output = 0x10,

    /// <summary>Client → hôte, après <c>attach</c> : octets bruts d'entrée (touches) pour la session.</summary>
    Input = 0x11,

    /// <summary>Hôte → client, après <c>attach</c> : <see cref="HostEvent"/> en JSON (fin de la session, attache remplacée…).</summary>
    Event = 0x12
}

public readonly record struct Frame(FrameType Type, byte[] Payload);

/// <summary>Erreur de protocole (trame mal formée, trop grande) : la connexion n'est plus fiable et doit être fermée.</summary>
public sealed class HostProtocolException : Exception
{
    public HostProtocolException(string message) : base(message) { }
}

/// <summary>Opérations du protocole.</summary>
public static class HostOps
{
    public const string Ping = "ping";
    public const string List = "list";
    public const string Create = "create";
    public const string Write = "write";
    public const string WriteLine = "writeLine";
    public const string Resize = "resize";
    public const string Rename = "rename";
    public const string SetMetadata = "setMetadata";
    public const string Move = "move";
    public const string Restart = "restart";
    public const string Close = "close";
    public const string Attach = "attach";
    public const string Detach = "detach";
    public const string Shutdown = "shutdown";
}

public static class HostProtocol
{
    /// <summary>Version du protocole ; chaque requête la porte, l'hôte refuse une version différente.</summary>
    public const int Version = 1;

    /// <summary>Taille maximale d'une trame (garde-fou contre une longueur aberrante).</summary>
    public const int MaxPayload = 16 * 1024 * 1024;

    /// <summary>Code d'erreur d'une réponse refusée pour cause de version incompatible.</summary>
    public const string VersionMismatchCode = "version";

    /// <summary>Code d'erreur d'une réponse refusée parce que l'hôte s'arrête (inactivité) : le client relance un hôte.</summary>
    public const string StoppingCode = "stopping";

    /// <summary>Taille maximale d'une requête acceptée par l'hôte (les réponses et la sortie des sessions ne sont pas concernées).</summary>
    public const int MaxRequestPayload = 1024 * 1024;

    private const int HeaderSize = 5;

    /// <summary>Écrit une trame : longueur de la charge (4 octets, grand-boutiste), type (1 octet), charge. Un seul appel d'écriture.</summary>
    public static void WriteFrame(Stream stream, FrameType type, ReadOnlySpan<byte> payload)
    {
        stream.Write(BuildFrame(type, payload));
        stream.Flush();
    }

    /// <summary>Trame complète (en-tête et charge) prête à être écrite d'un seul bloc.</summary>
    public static byte[] BuildFrame(FrameType type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload) throw new HostProtocolException($"Trame trop grande ({payload.Length} octets).");
        var buffer = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)payload.Length);
        buffer[4] = (byte)type;
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    public static void WriteJson<T>(Stream stream, FrameType type, T message, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        WriteFrame(stream, type, JsonSerializer.SerializeToUtf8Bytes(message, info));

    /// <summary>Lit une trame ; null si le flux est terminé proprement entre deux trames.</summary>
    /// <param name="stream">Flux à lire.</param>
    /// <param name="maxPayload">Taille maximale acceptée (l'hôte limite les requêtes à <see cref="MaxRequestPayload"/>).</param>
    /// <exception cref="HostProtocolException">Flux coupé au milieu d'une trame, type inconnu ou longueur excessive.</exception>
    public static Frame? ReadFrame(Stream stream, int maxPayload = MaxPayload)
    {
        var header = new byte[HeaderSize];
        var read = ReadFully(stream, header);
        if (read == 0) return null;
        if (read < HeaderSize) throw new HostProtocolException("Connexion coupée au milieu d'une trame.");
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length > maxPayload) throw new HostProtocolException($"Trame trop grande ({length} octets).");
        if (!Enum.IsDefined((FrameType)header[4])) throw new HostProtocolException($"Type de trame inconnu ({header[4]}).");
        return new Frame((FrameType)header[4], ReadPayload(stream, (int)length));
    }

    // Par blocs : la mémoire n'est allouée qu'à mesure que les octets arrivent (une longueur annoncée n'est pas une promesse).
    private static byte[] ReadPayload(Stream stream, int length)
    {
        const int Block = 64 * 1024;
        if (length <= Block)
        {
            var small = new byte[length];
            if (ReadFully(stream, small) < length) throw new HostProtocolException("Connexion coupée au milieu d'une trame.");
            return small;
        }
        using var collected = new MemoryStream();
        var block = new byte[Block];
        while (collected.Length < length)
        {
            var n = stream.Read(block, 0, (int)Math.Min(Block, length - collected.Length));
            if (n <= 0) throw new HostProtocolException("Connexion coupée au milieu d'une trame.");
            collected.Write(block, 0, n);
        }
        return collected.ToArray();
    }

    private static int ReadFully(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}

/// <summary>Requête JSON. Seuls les champs utiles à l'opération <see cref="Op"/> sont renseignés.</summary>
public sealed class HostRequest
{
    public int V { get; set; } = HostProtocol.Version;
    public string Op { get; set; } = "";

    /// <summary>Identifiant ou cible (<c>groupe:rang</c>) de la session visée.</summary>
    public string? Target { get; set; }

    public string? Group { get; set; }
    public string? Title { get; set; }
    public string? Cwd { get; set; }
    public List<string>? Command { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public int? Position { get; set; }

    /// <summary>write : octets bruts, en base64 ; writeLine : texte à taper.</summary>
    public string? Data { get; set; }

    public string? Text { get; set; }

    /// <summary>writeLine : vide d'abord la ligne de saisie (Ctrl+E, Ctrl+U).</summary>
    public bool ClearInput { get; set; }

    public int? Cols { get; set; }
    public int? Rows { get; set; }

    /// <summary>move : cible de destination (<c>groupe:rang</c>).</summary>
    public string? Destination { get; set; }

    /// <summary>setMetadata : clé (nom de <see cref="Semaphore.Core.Terminal.HostedMetadata"/>) et valeur.</summary>
    public string? Key { get; set; }

    public string? Value { get; set; }
}

public sealed class HostSessionInfo
{
    public string Id { get; set; } = "";
    public string Target { get; set; } = "";
    public string Group { get; set; } = "";
    public int Position { get; set; }
    public string Title { get; set; } = "";
    public int Pid { get; set; }
    public string? ForegroundCommand { get; set; }
    public string? StartCommand { get; set; }
    public string? Cwd { get; set; }
    public bool Exited { get; set; }
    public int? ExitCode { get; set; }
    public int Cols { get; set; }
    public int Rows { get; set; }
    public bool Attached { get; set; }
    public Dictionary<string, string> Metadata { get; set; } = [];
}

public sealed class HostResponse
{
    /// <summary>Version du protocole de l'hôte (toujours renseignée, même pour un refus).</summary>
    public int V { get; set; } = HostProtocol.Version;

    public bool Ok { get; set; }
    public string? Error { get; set; }

    /// <summary>Code d'erreur lisible par machine (<see cref="HostProtocol.VersionMismatchCode"/>…).</summary>
    public string? Code { get; set; }

    public string? Target { get; set; }
    public string? Id { get; set; }
    public string? HostVersion { get; set; }
    public int? HostPid { get; set; }
    public List<HostSessionInfo>? Sessions { get; set; }
}

/// <summary>Événement poussé à la connexion attachée à une session.</summary>
public sealed class HostEvent
{
    public const string Exited = "exited";
    public const string Replaced = "replaced";
    public const string Closed = "closed";

    /// <summary>Le client ne lisait plus la sortie assez vite : l'hôte a coupé l'attache (la session continue).</summary>
    public const string Slow = "slow";

    public string Kind { get; set; } = "";
    public int? ExitCode { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HostRequest))]
[JsonSerializable(typeof(HostResponse))]
[JsonSerializable(typeof(HostEvent))]
public sealed partial class HostJson : JsonSerializerContext
{
}
