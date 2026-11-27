using Semaphore.Core.Host;

namespace Semaphore.Core.Terminal;

/// <summary>Backend dont <see cref="ISessionBackend.Go"/> est interactif : il s'attache dans le terminal courant et en garde l'issue.</summary>
public interface IAttachingBackend
{
    /// <summary>Issue de la dernière attache (une seule lecture), ou null s'il n'y en a pas eu.</summary>
    AttachResult? TakeLastAttach();

    /// <summary>Entrée dans sem (tableau de bord) : écran alternatif, pour que le shell retrouve son écran à la sortie.</summary>
    void EnterAlternateScreen();

    /// <summary>Sortie définitive de sem : quitte l'écran alternatif (le shell retrouve son écran). Sans effet s'il n'est pas actif.</summary>
    void LeaveAlternateScreen();
}

/// <summary>
/// Backend natif : client de l'hôte de sessions (<c>sem host</c>), identique sous Windows, macOS et Linux. Les sessions y vivent dans
/// des pseudo-terminaux ; une session terminée reste listée (<see cref="HostedSession.Exited"/>) jusqu'à sa fermeture.
/// <see cref="Go"/> attache le terminal courant à la session (<see cref="AttachClient"/>) et ne rend la main qu'à la fin de l'attache ;
/// l'issue (détachement, retour au tableau de bord, session terminée…) se lit par <see cref="TakeLastAttach"/>.
/// </summary>
public sealed class NativeSessionBackend : ISessionBackend, IAttachingBackend
{
    private readonly HostClient _client;
    private readonly IAttachTerminal? _terminal;
    private readonly IAttachPanel? _panel;
    private AttachResult? _lastAttach;

    /// <param name="terminal">Terminal de l'utilisateur pour l'attache ; sans lui, <see cref="Go"/> échoue (usage sans terminal : tests).</param>
    /// <param name="panel">Panneau d'information affiché en bas du terminal pendant l'attache ; sans lui, la session occupe tout le terminal.</param>
    public NativeSessionBackend(HostClient client, IAttachTerminal? terminal = null, IAttachPanel? panel = null)
    {
        _client = client;
        _terminal = terminal;
        _panel = panel;
    }

    /// <summary>Backend de l'utilisateur courant ; <paramref name="hostCommand"/> (<c>sem host</c>, chemin complet en premier) permet de démarrer l'hôte à la demande.</summary>
    public static NativeSessionBackend ForUser(IReadOnlyList<string>? hostCommand, HostPaths? paths = null, IAttachTerminal? terminal = null,
        IAttachPanel? panel = null)
    {
        paths ??= HostPaths.For();
        paths.EnsureDirectories(); // dossiers privés (0700) et vérifiés avant toute connexion : le client confie son environnement à l'hôte
        return new NativeSessionBackend(
            new HostClient(paths.SocketPath, hostCommand is { Count: > 0 } ? () => HostLauncher.Start(hostCommand, paths) : null, verifySocket: true), terminal, panel);
    }

    public string Name => "natif";

    public bool IsAvailable => _client.CanLaunch || HostClient.CanConnect(_client.SocketPath);

    public IReadOnlyList<HostedSession> List()
    {
        // Lister ne démarre jamais l'hôte : sans hôte, aucune session.
        var response = _client.TryCall(new HostRequest { Op = HostOps.List });
        if (response is null) return [];
        if (!response.Ok) throw new SemException(response.Error ?? "L'hôte de sessions a refusé la demande.");
        return (response.Sessions ?? []).Select(ToHosted).ToList();
    }

    public bool GroupExists(string group) => List().Any(s => s.Group == group);

    public string Create(HostedSessionSpec spec)
    {
        var (cols, rows) = TerminalSize();
        var response = _client.Call(new HostRequest
        {
            Op = HostOps.Create,
            Group = spec.Group,
            Title = spec.Title,
            Cwd = spec.WorkingDirectory,
            Command = [.. spec.Command],
            Position = spec.Position,
            Env = CurrentEnvironment(),
            Cols = cols,
            Rows = rows
        }, autoStart: true);
        return response.Target ?? throw new SemException("L'hôte n'a pas renvoyé la cible de la session.");
    }

    public void Move(string target, string destination) =>
        _client.Call(new HostRequest { Op = HostOps.Move, Target = target, Destination = destination });

    public void WriteLine(string id, string text, bool clearInputFirst = false) =>
        _client.Call(new HostRequest { Op = HostOps.WriteLine, Target = id, Text = text, ClearInput = clearInputFirst });

    /// <summary>Octets bruts (touches) vers la session.</summary>
    public void Write(string id, ReadOnlySpan<byte> data) =>
        _client.Call(new HostRequest { Op = HostOps.Write, Target = id, Data = Convert.ToBase64String(data) });

    public void Resize(string id, int cols, int rows) =>
        _client.Call(new HostRequest { Op = HostOps.Resize, Target = id, Cols = cols, Rows = rows });

    public void Rename(string target, string title) =>
        _client.Call(new HostRequest { Op = HostOps.Rename, Target = target, Title = title });

    public void SetMetadata(string target, HostedMetadata key, string value) =>
        _client.Call(new HostRequest { Op = HostOps.SetMetadata, Target = target, Key = key.ToString(), Value = value });

    public void Restart(string id) => _client.Call(new HostRequest { Op = HostOps.Restart, Target = id });

    public void Close(string target) => _client.Call(new HostRequest { Op = HostOps.Close, Target = target });

    public void Go(string target)
    {
        var terminal = _terminal ?? throw new SemException("L'attache à une session demande un terminal interactif.");
        _lastAttach = new AttachClient(terminal, () => _client.Open(autoStart: false), List, _panel).Run(target);
    }

    /// <summary>Quitter sem : les sessions continuent dans l'hôte. Sans attache en cours, simple demande de sortie.</summary>
    public void Detach() => _lastAttach = new AttachResult(AttachExit.Detached, "");

    public void EnterAlternateScreen()
    {
        if (_terminal is not null) _terminal.AlternateScreen = true;
    }

    public void LeaveAlternateScreen()
    {
        if (_terminal is not null) _terminal.AlternateScreen = false;
    }

    public AttachResult? TakeLastAttach()
    {
        var result = _lastAttach;
        _lastAttach = null;
        return result;
    }

    /// <summary>Sans objet : l'hôte n'a pas de barre d'état (le tableau de bord, au lot W3, affiche son propre rappel).</summary>
    public void ConfigureChrome(string group, string returnHint)
    {
    }

    /// <summary>Arrête l'hôte et toutes ses sessions (maintenance, tests).</summary>
    public void ShutdownHost() => _ = _client.TryCall(new HostRequest { Op = HostOps.Shutdown });

    // L'hôte ne doit pas imposer son propre environnement (variables d'un terminal ancien) : chaque session reçoit celui du client.
    private static Dictionary<string, string> CurrentEnvironment()
    {
        var env = new Dictionary<string, string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && entry.Value is string value) env[key] = value;
        return env;
    }

    // Taille du terminal du client si on en a un ; l'hôte prend 120x30 sinon (l'attache redimensionne de toute façon).
    private static (int? Cols, int? Rows) TerminalSize()
    {
        try
        {
            if (!Console.IsOutputRedirected && Console.WindowWidth > 0 && Console.WindowHeight > 0) return (Console.WindowWidth, Console.WindowHeight);
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            // pas de console
        }
        return (null, null);
    }

    internal static HostedSession ToHosted(HostSessionInfo info)
    {
        string? Meta(HostedMetadata key) => info.Metadata.GetValueOrDefault(key.ToString()) is { } v && !string.IsNullOrWhiteSpace(v) ? v : null;
        return new HostedSession
        {
            Id = info.Id,
            Target = info.Target,
            Group = info.Group,
            Position = info.Position,
            Title = info.Title,
            Pid = info.Pid,
            Role = Meta(HostedMetadata.Role),
            DisplayName = Meta(HostedMetadata.DisplayName),
            DisplayNameSince = long.TryParse(Meta(HostedMetadata.DisplayNameSince), out var since) ? since : null,
            AttachId = Meta(HostedMetadata.AttachId),
            SessionId = Meta(HostedMetadata.SessionId),
            ForegroundCommand = info.ForegroundCommand,
            StartCommand = info.StartCommand,
            WorkingDirectory = info.Cwd,
            Exited = info.Exited,
            Cols = info.Cols,
            Rows = info.Rows
        };
    }
}
