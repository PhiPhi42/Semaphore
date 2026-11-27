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
/// redimensionnements, interprète le préfixe <c>Ctrl+b</c> (<see cref="PrefixParser"/>). Avec un <see cref="IAttachPanel"/>, les deux dernières lignes
/// du terminal montrent les sessions et la session courante ; le pseudo-terminal de la session n'a alors que le reste (voir <see cref="AttachPanelSurface"/>).
/// Les modes de terminal laissés par un programme
/// (souris, collage entre crochets, écran alternatif, curseur) sont réinitialisés à la sortie. Aucun émulateur de terminal : à l'attache,
/// un petit redimensionnement force le programme à tout redessiner.
/// </summary>
public sealed class AttachClient
{
    /// <summary>Souris (1000, 1002, 1003, 1006), collage entre crochets (2004), suivi du focus (1004), protocoles clavier (kitty : dépile et remet à zéro
    /// les drapeaux ; modifyOtherKeys à 0), win32-input-mode coupé (<see cref="Win32InputOff"/>), curseur visible, puis titre « sem ». Pas de 1049 ici : quitter l'écran alternatif
    /// est l'affaire de <see cref="Run"/>, à la sortie définitive seulement (voir <see cref="AfterReset"/>).</summary>
    internal const string ResetModes =
        MouseOff + "\u001b[?2004l\u001b[?1004l" + Win32InputOff + "\u001b[<9u\u001b[=0u\u001b[>4;0m\u001b[?25h\u001b]0;sem\u0007";

    /// <summary>Tous les modes souris coupés (X10, appuis, glissés, mouvements ; encodages UTF-8, SGR, urxvt) : sem en demande avec le panneau, la session aussi.</summary>
    public const string MouseOff = "\u001b[?9l\u001b[?1000l\u001b[?1002l\u001b[?1003l\u001b[?1005l\u001b[?1006l\u001b[?1015l";

    /// <summary>
    /// Fin du mode d'entrée « win32-input-mode » de Windows Terminal (<c>?9001</c>) : le conhost d'une session hébergée l'active (<c>ESC[?9001h</c>, relayé tel quel
    /// au terminal du client) et sem ne le coupait jamais ; le shell recevait ensuite les touches sous forme de <c>ESC[72;0;0;1;0;1_</c> jusqu'à l'ouverture
    /// d'un nouvel onglet. Remis à zéro à la fin de chaque attache, à la sortie définitive et sur les sorties anormales.
    /// </summary>
    internal const string Win32InputOff = "\u001b[?9001l";

    internal const string AfterReset = "\u001b[?1049h";

    private static readonly TimeSpan RedrawPause = TimeSpan.FromMilliseconds(40);
    /// <summary>Durée pendant laquelle les événements souris encore en route sont jetés après un réglage de la souris (début d'attache, panneau masqué, capture désactivée).</summary>
    private static readonly TimeSpan MouseSettle = TimeSpan.FromMilliseconds(150);

    private static readonly TimeSpan InputStopTimeout = TimeSpan.FromSeconds(2);

    private readonly IAttachTerminal _terminal;
    private readonly Func<IHostChannel> _open;
    private readonly Func<IReadOnlyList<HostedSession>> _list;
    private readonly IAttachPanel? _panel;
    private readonly TimeSpan _panelRefresh;
    private readonly TimeProvider? _time;
    private readonly TimeSpan _silenceBeforeRedraw;
    private readonly bool _leaveAlternateScreenOnQuit;
    private int _releaseToSwallow; // win32-input-mode : relâchement de la touche de commande (Ctrl+b n) qui arrivera dans l'attache suivante
    private volatile AttachPanelInfo? _lastInfo; // dernières informations collectées : le panneau d'une nouvelle attache (n/p, 1-9) ne repart pas de rien

    // Dernière taille demandée par ce client pour chaque session (Attach, Resize) : la liste de l'hôte peut être périmée (autre terminal, demande en vol),
    // ce que ce client a lui-même demandé ne l'est pas.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Cols, int Rows)> _requested = new();

    /// <summary>Silence (aucune sortie de la session) après lequel une attache sans coup de colonnes − 1 le fait quand même : l'écran serait resté vide.</summary>
    private static readonly TimeSpan DefaultSilence = TimeSpan.FromMilliseconds(300);

    /// <param name="open">Ouvre un canal vers l'hôte (SemException si l'hôte ne répond pas).</param>
    /// <param name="list">Sessions de l'hôte, pour le titre et la navigation <c>n</c>/<c>p</c>/<c>1</c>…<c>9</c>.</param>
    /// <param name="panel">Panneau d'information en bas du terminal ; sans lui, la session occupe tout le terminal.</param>
    /// <param name="panelRefresh">Période de rafraîchissement du panneau (2 s par défaut) ; <see cref="Timeout.InfiniteTimeSpan"/> : pas de rafraîchissement (tests).</param>
    /// <param name="time">Horloge des délais de garde du panneau (tests).</param>
    /// <param name="leaveAlternateScreenOnQuit">Ctrl+b d quitte l'écran alternatif (défaut) ; sinon l'appelant le fait (après la question « tout arrêter ? »).</param>
    /// <param name="silenceBeforeRedraw">Silence de la session après l'attache au bout duquel un redessin est forcé si l'attache n'en a pas provoqué (300 ms par défaut) ;
    /// <see cref="Timeout.InfiniteTimeSpan"/> : jamais (tests).</param>
    public AttachClient(IAttachTerminal terminal, Func<IHostChannel> open, Func<IReadOnlyList<HostedSession>> list, IAttachPanel? panel = null,
        TimeSpan? panelRefresh = null, TimeProvider? time = null, TimeSpan? silenceBeforeRedraw = null, bool leaveAlternateScreenOnQuit = true)
    {
        _leaveAlternateScreenOnQuit = leaveAlternateScreenOnQuit;
        _silenceBeforeRedraw = silenceBeforeRedraw ?? DefaultSilence;
        _time = time;
        _terminal = terminal;
        _open = open;
        _list = list;
        _panel = panel;
        _panelRefresh = panelRefresh ?? TimeSpan.FromSeconds(2);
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
            if (result is { QuitRequested: true } && _leaveAlternateScreenOnQuit || (result is null && enteredHere)) _terminal.AlternateScreen = false;
        }
    }

    private sealed record Step(AttachResult? Result, string? Next);

    private Step RunOnce(string target)
    {
        using var channel = _open();
        var surface = new AttachPanelSurface(_terminal, _panel, _time);
        try
        {
            var (cols, rows) = _terminal.Size;
            var hosted = SafeList(); // une seule lecture de l'hôte pour l'attache : taille du pseudo-terminal, nom, panneau
            var last = _lastInfo;
            var ptyRows = surface.Configure(target, cols, rows,
                surface.Available && hosted is not null ? new AttachPanelInfo(hosted, last?.Views ?? [], last?.Limits, last?.Usage) : null);
            var current = hosted?.FirstOrDefault(s => s.Target == target || s.Id == target);
            var sizeKey = current?.Id ?? target;
            var asked = _requested.TryGetValue(sizeKey, out var previous) ? previous : ((int, int)?)null;
            channel.Send(new HostRequest { Op = HostOps.Attach, Target = target, Cols = cols, Rows = ptyRows });
            _requested[sizeKey] = (cols, ptyRows);
            var response = ReadResponse(channel) ?? throw new SemException("L'hôte de sessions a fermé la connexion.");
            if (!response.Ok) throw new SemException(response.Error ?? "L'hôte de sessions a refusé l'attache.");
            target = response.Target ?? target; // l'identifiant donné peut désigner la session par son Id

            var name = DisplayName(target, hosted);
            Write("\u001b[2J\u001b[H" + $"\u001b]0;{TextSanitizer.StripControl($"sem · {name} — {ReturnHint.Shortcut} tableau de bord")}\u0007");
            surface.Paint();
            // Chaque redimensionnement fait tout redessiner à Claude Code (coûteux sous Windows) : l'attache à la taille voulue en est déjà un quand le
            // pseudo-terminal n'avait pas cette taille ; le coup de colonnes − 1 n'est utile que s'il l'avait déjà. On ne se fie à la taille de la liste que si
            // elle est connue et cohérente avec ce que ce client a lui-même demandé ; sinon (ou si elle est égale à la taille voulue), le coup est donné.
            // Une liste périmée qui laisserait l'écran vide est rattrapée par le silence de la session (voir Relay).
            var listed = current is { Cols: > 0, Rows: > 0 } ? (current.Cols, current.Rows) : ((int, int)?)null;
            var trusted = listed is not null && (asked is null || asked == listed);
            var kick = !trusted || listed == (cols, ptyRows);
            if (kick) Redraw(channel, sizeKey, target, cols, ptyRows);
            return Relay(channel, target, sizeKey, name, surface, redrawIfSilent: !kick);
        }
        finally
        {
            Write(ResetModes);
            // Un programme a pu quitter l'écran alternatif : on y revient (AfterReset). Marge pleine et panneau effacé, avant de rendre la main au tableau
            // de bord, sur chacun des deux tampons d'écran (chacun a sa marge).
            surface.End(_terminal.AlternateScreen ? AfterReset : "");
        }
    }

    private IReadOnlyList<HostedSession>? SafeList()
    {
        try
        {
            return _list();
        }
        catch (Exception ex) when (ex is SemException or IOException or ObjectDisposedException)
        {
            return null; // le panneau est cosmétique
        }
    }

    // L'hôte a déjà mis le terminal à la taille du client ; un coup de colonnes−1 puis colonnes force un redessin même à taille égale.
    private void Redraw(IHostChannel channel, string sizeKey, string target, int cols, int rows)
    {
        if (cols < 2) return;
        SendResize(channel, sizeKey, target, cols - 1, rows);
        Thread.Sleep(RedrawPause);
        SendResize(channel, sizeKey, target, cols, rows);
    }

    // Toute demande de taille passe ici : elle est mémorisée pour juger de la liste de l'hôte à la prochaine attache.
    private void SendResize(IHostChannel channel, string sizeKey, string target, int cols, int rows)
    {
        _requested[sizeKey] = (cols, rows);
        channel.Send(new HostRequest { Op = HostOps.Resize, Target = target, Cols = cols, Rows = rows });
    }

    private Step Relay(IHostChannel channel, string target, string sizeKey, string name, AttachPanelSurface surface, bool redrawIfSilent)
    {
        var outputSeen = 0;
        using var stop = new CancellationTokenSource();
        var refreshStop = new CancellationTokenSource(); // jamais libéré : le fil de rafraîchissement peut survivre à Relay
        var gate = new object();
        var resizeGate = new object(); // les demandes de taille partent à l'hôte dans l'ordre où la surface les a calculées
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
                lock (resizeGate)
                {
                    var (cols, rows) = _terminal.Size;
                    SendResize(channel, sizeKey, target, cols, surface.Resize(cols, rows));
                }
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                // l'attache est déjà en train de se terminer
            }
        });
        var input = new Thread(() => ForwardInput(channel, target, sizeKey, stop.Token, Decide, surface, resizeGate)) { IsBackground = true, Name = "sem-attache-entree" };
        input.Start();

        // Attache sans coup de colonnes − 1 (la liste de l'hôte disait que le pseudo-terminal n'avait pas la taille voulue) : si la session ne dit rien, la liste
        // était périmée, aucun redessin n'a eu lieu et l'écran resterait vide. On donne le coup.
        Timer? silence = null;
        if (redrawIfSilent && _silenceBeforeRedraw != Timeout.InfiniteTimeSpan)
            silence = new Timer(_ =>
            {
                if (Volatile.Read(ref outputSeen) != 0) return;
                try
                {
                    lock (resizeGate)
                    {
                        var cols = _terminal.Size.Cols;
                        Redraw(channel, sizeKey, target, cols, surface.PtyRowsNow);
                    }
                }
                catch (Exception ex) when (IsConnectionError(ex))
                {
                    // l'attache est déjà en train de se terminer
                }
            }, null, _silenceBeforeRedraw, Timeout.InfiniteTimeSpan);

        Thread? refresh = null;
        if (surface.Available && _panelRefresh != Timeout.InfiniteTimeSpan)
        {
            refresh = new Thread(() => RefreshPanel(surface, target, refreshStop.Token)) { IsBackground = true, Name = "sem-attache-panneau" };
            refresh.Start();
        }

        try
        {
            while (channel.ReadFrame() is { } frame)
            {
                if (frame.Type == FrameType.Output)
                {
                    Volatile.Write(ref outputSeen, 1);
                    surface.Output(frame.Payload);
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
            silence?.Dispose();
            stop.Cancel();
            refreshStop.Cancel();
            input.Join(InputStopTimeout); // le fil d'entrée ne doit pas garder la main sur le terminal (le tableau de bord lit ensuite)
            refresh?.Join(InputStopTimeout); // une collecte lente n'est pas attendue : son résultat est ignoré (AttachPanelSurface.End) et le catalogue sérialise ses lectures
        }

        lock (gate)
            return decided ?? new Step(new AttachResult(AttachExit.HostLost, target, "L'hôte de sessions ne répond plus."), null);
    }

    // Collecte des informations du panneau sur un fil de fond, jamais sur le fil de sortie. Une erreur laisse l'ancienne valeur (cosmétique).
    // Le fil peut survivre à l'attache (collecte lente) : tout est dans le try, et son jeton n'est jamais libéré.
    private void RefreshPanel(AttachPanelSurface surface, string target, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (surface.Active) // panneau masqué ou terminal trop petit : rien à montrer, rien à collecter
                    {
                        var info = _panel!.Collect(_list(), target, stop, surface.UsageActive); // l'usage global (coûteux) n'est calculé qu'en mode usage
                        _lastInfo = info;
                        if (!stop.IsCancellationRequested) surface.SetInfo(info);
                    }
                    surface.Tick();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // hôte injoignable, claude agents en échec, fichier illisible, terminal fermé… : on réessaie à la prochaine période
                }
                if (stop.WaitHandle.WaitOne(_panelRefresh)) return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // le panneau est cosmétique : ce fil ne doit jamais faire tomber le processus
        }
    }

    private void ForwardInput(IHostChannel channel, string target, string sizeKey, CancellationToken stop, Action<Step> decide, AttachPanelSurface surface,
        object resizeGate)
    {
        var parser = new PrefixParser { SwallowUpVk = Volatile.Read(ref _releaseToSwallow) };
        var router = new MouseInputRouter(); // événements souris SGR isolés de l'entrée tant que le panneau pilote la souris du terminal
        router.DropMouseFor(MouseSettle); // la souris vient d'être coupée ou réglée (tableau de bord, session précédente) : les événements encore en route sont jetés
        var buffer = new byte[4096];

        // Événement souris : sur le panneau, un clic gauche sur un onglet change de session (ou revient au tableau de bord) et tout le reste est à sem ; ailleurs,
        // l'événement va à la session si elle a demandé la souris, dans l'encodage demandé, sinon il est ignoré (molette comprise).
        bool HandleMouse(MouseReport report)
        {
            var (inPanel, zone) = surface.HitTest(report.X, report.Y);
            if (inPanel)
            {
                if (report.IsLeftPress && zone is not null && ClickStep(zone, target) is { } click)
                {
                    decide(click);
                    return true;
                }
                return false;
            }
            if (surface.EncodeForSession(report) is { } bytes) channel.SendInput(bytes);
            return false;
        }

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
                // Rien de nouveau : ce qui était retenu (début de séquence souris qui n'a pas eu de suite) est rendu.
                foreach (var chunk in read == 0 ? router.Flush() : router.Process(buffer.AsSpan(0, read), surface.MouseActive))
                {
                    if (chunk.Mouse is { } report)
                    {
                        if (HandleMouse(report)) return;
                        continue;
                    }
                    foreach (var item in parser.Feed(chunk.Data!))
                    {
                        if (item.Kind == PrefixEventKind.Forward)
                        {
                            channel.SendInput(item.Data);
                            continue;
                        }
                        if (item.Command is 's' or 'u')
                        {
                            var captured = surface.MouseActive;
                            if (surface.Available) ToggleSurface(channel, target, sizeKey, surface, resizeGate, usage: item.Command == 'u');
                            if (captured && !surface.MouseActive) router.DropMouseFor(MouseSettle); // panneau masqué : pas d'événement brut vers la session
                            continue;
                        }
                        if (item.Command == 'm')
                        {
                            if (surface.Available)
                            {
                                var captured = surface.MouseActive;
                                surface.ToggleMouse();
                                if (captured && !surface.MouseActive) router.DropMouseFor(MouseSettle);
                            }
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
        finally
        {
            Volatile.Write(ref _releaseToSwallow, parser.SwallowUpVk); // le relâchement de la commande qui change de session arrive dans l'attache suivante
        }
    }

    // Clic sur un onglet : comme Ctrl+b 0 (tableau de bord) ou Ctrl+b N (session) ; sur la session courante, rien.
    private Step? ClickStep(PanelZone zone, string target)
    {
        if (zone.Kind == PanelZoneKind.Dashboard) return new Step(new AttachResult(AttachExit.Dashboard, target), null);
        if (zone.Target is null || TabsOf(target) is not { } found) return null;
        var (tabs, current) = found;
        if (zone.Target == current.Target || !tabs.Any(t => t.Target == zone.Target)) return null;
        return new Step(null, zone.Target);
    }

    // Ctrl+b s : le panneau apparaît ou disparaît ; Ctrl+b u : il passe du mode normal au mode usage (ou inversement). Le pseudo-terminal de la session
    // gagne ou perd les lignes correspondantes.
    private void ToggleSurface(IHostChannel channel, string target, string sizeKey, AttachPanelSurface surface, object resizeGate, bool usage)
    {
        try
        {
            lock (resizeGate)
            {
                var (cols, rows) = _terminal.Size; // taille courante, pas celle du dernier redimensionnement vu
                var before = surface.PtyRowsNow;
                var ptyRows = usage ? surface.ToggleUsage(cols, rows) : surface.Toggle(cols, rows);
                // Un seul changement de taille par bascule, et aucun si le pseudo-terminal garde sa taille (terminal trop bas pour le mode usage) :
                // chaque redimensionnement fait tout redessiner à la session.
                if (ptyRows != before) SendResize(channel, sizeKey, target, cols, ptyRows);
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // l'attache est déjà en train de se terminer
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
            case >= '1' and <= '9':
                return Nth(target, command - '0') is { } numbered ? new Step(null, numbered) : null;
            default:
                return Neighbor(target, forward: command == 'n') is { } next ? new Step(null, next) : null;
        }
    }

    // Sessions du groupe dans l'ordre de navigation (voir AttachNavigation) avec la session courante ; null si l'hôte ne répond pas ou ne connaît pas la session.
    private (IReadOnlyList<HostedSession> Tabs, HostedSession Current)? TabsOf(string target)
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
        var tabs = AttachNavigation.Tabs(sessions, target);
        return current is null || tabs.Count == 0 ? null : (tabs, current);
    }

    /// <summary>Session suivante ou précédente du même groupe, par rang ; ni le tableau de bord ni les sessions terminées ne comptent.</summary>
    private string? Neighbor(string target, bool forward)
    {
        if (TabsOf(target) is not { } found) return null;
        var (tabs, current) = found;
        var index = tabs.ToList().FindIndex(s => s.Id == current.Id);
        if (index < 0 || tabs.Count < 2) return null;
        return tabs[(index + (forward ? 1 : tabs.Count - 1)) % tabs.Count].Target;
    }

    /// <summary>Session numéro <paramref name="number"/> (à partir de 1) du groupe, dans l'ordre des onglets du panneau ; null si elle n'existe pas ou si c'est la courante.</summary>
    private string? Nth(string target, int number)
    {
        if (TabsOf(target) is not { } found || number > found.Tabs.Count) return null;
        var (tabs, current) = found;
        var chosen = tabs[number - 1];
        return chosen.Id == current.Id ? null : chosen.Target;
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

    private static string DisplayName(string target, IReadOnlyList<HostedSession>? hosted)
    {
        var session = hosted?.FirstOrDefault(s => s.Target == target || s.Id == target); // le titre est cosmétique : sans liste, la cible
        return TextSanitizer.StripControl(string.IsNullOrWhiteSpace(session?.DisplayName) ? session?.Title ?? target : session.DisplayName);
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
