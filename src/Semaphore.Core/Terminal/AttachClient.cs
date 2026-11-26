using System.Text;
using Semaphore.Core.Host;

namespace Semaphore.Core.Terminal;

/// <summary>Le terminal de l'utilisateur pendant une attache : mode brut, lecture/écriture d'octets, taille. Implémentations : console réelle, faux de test.</summary>
public interface IAttachTerminal
{
    /// <summary>Passe le terminal en mode brut (pas d'écho, pas de ligne, pas de touches interprétées). Libérer rétablit l'état d'avant, toujours.</summary>
    IDisposable EnterRawMode();

    /// <summary>Lit des octets d'entrée : n &gt; 0 octets lus, 0 si rien n'est arrivé (ou lecture annulée), -1 si l'entrée est fermée.</summary>
    int Read(byte[] buffer, CancellationToken cancellation);

    void Write(ReadOnlySpan<byte> data);

    (int Cols, int Rows) Size { get; }

    /// <summary>Appelle <paramref name="changed"/> quand la taille du terminal change (SIGWINCH, sondage sous Windows). Libérer arrête la surveillance.</summary>
    IDisposable WatchResize(Action changed);

    /// <summary>
    /// Écran alternatif de sem (<c>ESC[?1049h</c>/<c>l</c>) : tant qu'il est actif, le shell retrouvera son écran à la sortie de sem. L'état est celui du
    /// terminal, pas d'une attache : il dure d'une attache à l'autre et jusqu'à la sortie définitive. Écrire la valeur déjà en vigueur ne fait rien.
    /// </summary>
    bool AlternateScreen { get; set; }
}

public enum AttachExit
{
    /// <summary>Ctrl+b d : quitter sem, les sessions continuent.</summary>
    Detached,

    /// <summary>Ctrl+b 0 : retour au tableau de bord.</summary>
    Dashboard,

    /// <summary>La session attachée s'est terminée.</summary>
    SessionEnded,

    /// <summary>Un autre terminal s'est attaché à la même session (une seule attache par session).</summary>
    Replaced,

    /// <summary>La session a été fermée (<c>close</c>).</summary>
    Closed,

    /// <summary>La connexion à l'hôte a été perdue (ou le relais d'entrée a échoué).</summary>
    HostLost,

    /// <summary>L'hôte a coupé l'attache : l'affichage ne suivait plus la sortie de la session (qui continue).</summary>
    TooSlow
}

/// <summary>Issue d'une attache : pourquoi elle s'est terminée, sur quelle session, avec le message à montrer à l'utilisateur.</summary>
public sealed record AttachResult(AttachExit Exit, string Target, string? Message = null)
{
    /// <summary>Vrai si sem doit se terminer (Ctrl+b d).</summary>
    public bool QuitRequested => Exit == AttachExit.Detached;
}

/// <summary>
/// Attache le terminal de l'utilisateur à une session de l'hôte : relaie l'entrée vers la session et la sortie vers l'écran, transmet les
/// redimensionnements, interprète le préfixe <c>Ctrl+b</c> (<see cref="PrefixParser"/>). Les modes de terminal laissés par un programme
/// (souris, collage entre crochets, écran alternatif, curseur) sont réinitialisés à la sortie. Aucun émulateur de terminal : à l'attache,
/// un petit redimensionnement force le programme à tout redessiner.
/// </summary>
public sealed class AttachClient
{
    /// <summary>Souris (1000, 1002, 1003, 1006), collage entre crochets (2004), suivi du focus (1004), protocoles clavier (kitty : dépile et remet à zéro
    /// les drapeaux ; modifyOtherKeys à 0), curseur visible, puis titre « sem ». Pas de 1049 ici : quitter l'écran alternatif
    /// est l'affaire de <see cref="Run"/>, à la sortie définitive seulement (voir <see cref="AfterReset"/>).</summary>
    internal const string ResetModes =
        "\u001b[?1000l\u001b[?1002l\u001b[?1003l\u001b[?1006l\u001b[?2004l\u001b[?1004l\u001b[<9u\u001b[=0u\u001b[>4;0m\u001b[?25h\u001b]0;sem\u0007";

    internal const string AfterReset = "\u001b[?1049h";

    private static readonly TimeSpan RedrawPause = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan InputStopTimeout = TimeSpan.FromSeconds(2);

    private readonly IAttachTerminal _terminal;
    private readonly Func<IHostChannel> _open;
    private readonly Func<IReadOnlyList<HostedSession>> _list;

    /// <param name="open">Ouvre un canal vers l'hôte (SemException si l'hôte ne répond pas).</param>
    /// <param name="list">Sessions de l'hôte, pour le titre et la navigation <c>n</c>/<c>p</c>.</param>
    public AttachClient(IAttachTerminal terminal, Func<IHostChannel> open, Func<IReadOnlyList<HostedSession>> list)
    {
        _terminal = terminal;
        _open = open;
        _list = list;
    }

    /// <summary>Attache à <paramref name="target"/> ; <c>n</c>/<c>p</c> enchaînent d'autres sessions sans quitter le mode brut. Renvoie l'issue finale.</summary>
    /// <exception cref="SemException">Session introuvable ou hôte injoignable.</exception>
    public AttachResult Run(string target)
    {
        using var raw = _terminal.EnterRawMode();
        var enteredHere = !_terminal.AlternateScreen;
        _terminal.AlternateScreen = true; // le shell retrouvera son écran à la sortie ; on y reste d'une attache à l'autre (n/p, tableau de bord)
        var result = default(AttachResult);
        try
        {
            while (true)
            {
                var step = RunOnce(target);
                if (step.Next is null) return result = step.Result!;
                target = step.Next;
            }
        }
        finally
        {
            // Sortie définitive de sem (Ctrl+b d), ou échec de l'attache qui nous a fait entrer : écran du shell. Sinon (retour au tableau de bord,
            // fin de session) on reste en écran alternatif : le tableau de bord s'y affiche et c'est lui qui le quittera.
            if (result is { QuitRequested: true } || (result is null && enteredHere)) _terminal.AlternateScreen = false;
        }
    }

    private sealed record Step(AttachResult? Result, string? Next);

    private Step RunOnce(string target)
    {
        using var channel = _open();
        try
        {
            var (cols, rows) = _terminal.Size;
            channel.Send(new HostRequest { Op = HostOps.Attach, Target = target, Cols = cols, Rows = rows });
            var response = ReadResponse(channel) ?? throw new SemException("L'hôte de sessions a fermé la connexion.");
            if (!response.Ok) throw new SemException(response.Error ?? "L'hôte de sessions a refusé l'attache.");
            target = response.Target ?? target; // l'identifiant donné peut désigner la session par son Id

            var name = DisplayName(target);
            Write("\u001b[2J\u001b[H" + $"\u001b]0;{TextSanitizer.StripControl($"sem · {name} — {ReturnHint.Shortcut} tableau de bord")}\u0007");
            Redraw(channel, target, cols, rows);
            return Relay(channel, target, name);
        }
        finally
        {
            Write(ResetModes);
            if (_terminal.AlternateScreen) Write(AfterReset); // un programme a pu quitter l'écran alternatif : on y revient
        }
    }

    // L'hôte a déjà mis le terminal à la taille du client ; un coup de colonnes−1 puis colonnes force un redessin même à taille égale.
    private void Redraw(IHostChannel channel, string target, int cols, int rows)
    {
        if (cols < 2) return;
        channel.Send(new HostRequest { Op = HostOps.Resize, Target = target, Cols = cols - 1, Rows = rows });
        Thread.Sleep(RedrawPause);
        channel.Send(new HostRequest { Op = HostOps.Resize, Target = target, Cols = cols, Rows = rows });
    }

    private Step Relay(IHostChannel channel, string target, string name)
    {
        using var stop = new CancellationTokenSource();
        var gate = new object();
        Step? decided = null;

        void Decide(Step step)
        {
            lock (gate) decided ??= step;
            channel.Dispose(); // débloque la lecture des trames
        }

        using var watch = _terminal.WatchResize(() =>
        {
            try
            {
                var (cols, rows) = _terminal.Size;
                channel.Send(new HostRequest { Op = HostOps.Resize, Target = target, Cols = cols, Rows = rows });
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                // l'attache est déjà en train de se terminer
            }
        });
        var input = new Thread(() => ForwardInput(channel, target, stop.Token, Decide)) { IsBackground = true, Name = "sem-attache-entree" };
        input.Start();

        try
        {
            while (channel.ReadFrame() is { } frame)
            {
                if (frame.Type == FrameType.Output)
                {
                    _terminal.Write(frame.Payload);
                    continue;
                }
                if (frame.Type != FrameType.Event) continue;
                var ended = EndOf(HostChannel.ParseEvent(frame), target, name);
                if (ended is not null)
                {
                    lock (gate) decided ??= new Step(ended, null);
                    break;
                }
            }
        }
        catch (Exception ex) when (IsConnectionError(ex) || ex is HostProtocolException)
        {
            // connexion coupée : décidé ci-dessous
        }
        finally
        {
            stop.Cancel();
            input.Join(InputStopTimeout); // le fil d'entrée ne doit pas garder la main sur le terminal (le tableau de bord lit ensuite)
        }

        lock (gate)
            return decided ?? new Step(new AttachResult(AttachExit.HostLost, target, "L'hôte de sessions ne répond plus."), null);
    }

    private void ForwardInput(IHostChannel channel, string target, CancellationToken stop, Action<Step> decide)
    {
        var parser = new PrefixParser();
        var buffer = new byte[4096];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var read = _terminal.Read(buffer, stop);
                if (read < 0)
                {
                    decide(new Step(new AttachResult(AttachExit.Detached, target), null)); // entrée fermée : on ne peut plus rien relayer
                    return;
                }
                if (read == 0) continue;
                foreach (var item in parser.Feed(buffer.AsSpan(0, read)))
                {
                    if (item.Kind == PrefixEventKind.Forward)
                    {
                        channel.SendInput(item.Data);
                        continue;
                    }
                    if (Command(item.Command, target) is { } step)
                    {
                        decide(step);
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // la lecture des trames décide de l'issue
        }
        catch (Exception ex)
        {
            // Aucune exception ne doit tuer le fil en silence : l'attache serait figée, sans entrée. On la termine proprement.
            decide(new Step(new AttachResult(AttachExit.HostLost, target, $"Le relais du clavier a échoué ({ex.GetType().Name} : {ex.Message})."), null));
        }
    }

    private Step? Command(char command, string target)
    {
        switch (command)
        {
            case 'd':
                return new Step(new AttachResult(AttachExit.Detached, target), null);
            case '0':
                return new Step(new AttachResult(AttachExit.Dashboard, target), null);
            default:
                var next = Neighbor(target, forward: command == 'n');
                return next is null ? null : new Step(null, next);
        }
    }

    /// <summary>Session suivante ou précédente du même groupe, par rang ; ni le tableau de bord ni les sessions terminées ne comptent.</summary>
    private string? Neighbor(string target, bool forward)
    {
        IReadOnlyList<HostedSession> sessions;
        try
        {
            sessions = _list();
        }
        catch (Exception ex) when (ex is SemException or IOException or ObjectDisposedException)
        {
            return null; // hôte momentanément injoignable : la touche est ignorée, l'attache continue
        }
        var current = sessions.FirstOrDefault(s => s.Target == target || s.Id == target);
        if (current is null) return null;
        var candidates = sessions.Where(s => s.Group == current.Group && !s.IsDashboard() && (!s.Exited || s.Id == current.Id))
            .OrderBy(s => s.Position).ToList();
        var index = candidates.FindIndex(s => s.Id == current.Id);
        if (index < 0 || candidates.Count < 2) return null;
        return candidates[(index + (forward ? 1 : candidates.Count - 1)) % candidates.Count].Target;
    }

    private AttachResult? EndOf(HostEvent hostEvent, string target, string name) => hostEvent.Kind switch
    {
        HostEvent.Exited => new AttachResult(AttachExit.SessionEnded, target,
            $"« {name} » s'est terminée" + (hostEvent.ExitCode is { } code ? $" (code {code})." : ".")),
        HostEvent.Replaced => new AttachResult(AttachExit.Replaced, target,
            $"« {name} » est maintenant affichée dans un autre terminal (une seule attache par session)."),
        HostEvent.Closed => new AttachResult(AttachExit.Closed, target, $"« {name} » a été fermée."),
        HostEvent.Slow => new AttachResult(AttachExit.TooSlow, target,
            $"L'affichage ne suivait plus la sortie de « {name} » : l'hôte a coupé l'attache. La session continue, rouvrez-la."),
        _ => null
    };

    private string DisplayName(string target)
    {
        try
        {
            var session = _list().FirstOrDefault(s => s.Target == target || s.Id == target);
            return TextSanitizer.StripControl(string.IsNullOrWhiteSpace(session?.DisplayName) ? session?.Title ?? target : session.DisplayName);
        }
        catch (SemException)
        {
            return target; // le titre est cosmétique
        }
    }

    private static HostResponse? ReadResponse(IHostChannel channel)
    {
        while (channel.ReadFrame() is { } frame)
            if (frame.Type == FrameType.Response) return HostChannel.ParseResponse(frame);
        return null;
    }

    private void Write(string text) => _terminal.Write(Encoding.UTF8.GetBytes(text));

    private static bool IsConnectionError(Exception ex) =>
        ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException or SemException;
}
