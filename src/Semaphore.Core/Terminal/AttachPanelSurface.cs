using System.Text;

namespace Semaphore.Core.Terminal;

/// <summary>
/// Côté terminal du panneau d'attache : réserve les dernières lignes (marge de défilement <c>CSI 1;n r</c>), les dessine et les redessine
/// sans jamais corrompre l'affichage du programme (voir <see cref="PanelOutputFilter"/>). Hauteur variable : 2 lignes en mode normal,
/// <see cref="AttachPanelLayout.UsageRows"/> en mode usage (si le terminal a au moins <see cref="AttachPanelLayout.UsageMinRows"/> lignes).
/// Toutes les écritures passent par un verrou unique :
/// le fil de sortie, le fil de rafraîchissement, le redimensionnement et le clavier ne s'entrecroisent jamais. Une fois <see cref="End"/> appelé,
/// plus rien n'est écrit (les rappels de redimensionnement et le fil d'entrée peuvent survivre un instant à l'attache).
/// Sans panneau (<see cref="IAttachPanel"/> absent), masqué ou terminal trop petit, la sortie est écrite telle quelle, sans filtre.
/// </summary>
internal sealed class AttachPanelSurface
{
    /// <summary>Taille minimale du terminal pour afficher le panneau.</summary>
    internal const int MinRows = 12, MinColumns = 40;

    private const string FullMargin = "\u001b[r";

    // Avant chaque effacement de ligne : attributs remis à zéro (l'effacement prend la couleur de fond courante), jeu de caractères ASCII (G0 et shift-in)
    // pour que ni le fond ni un jeu DEC de dessin de lignes laissé par le programme ne touchent le panneau. DECRC restaure ensuite l'état du programme.
    private const string CleanState = "\u001b[0m\u001b(B\u000f";

    private readonly IAttachTerminal _terminal;
    private readonly IAttachPanel? _panel;
    private readonly object _gate = new();
    private readonly PanelOutputFilter _filter;

    private string _target = "";
    private AttachPanelInfo? _info;
    private IReadOnlyList<string> _lines = [];
    private IReadOnlyList<PanelZone> _zones = [];
    private MouseModes? _terminalMouse; // modes souris que sem a demandés au terminal (null : on ne sait pas, tout réécrire)
    private bool _mouseDirty;
    private int _columns, _rows, _panelRows = AttachPanelLayout.NormalRows;
    private bool _enabled, _usageWanted, _mouseCapture, _capture, _usageActive, _usageRefused, _marginSet, _drawPending, _marginPending;
    private volatile bool _active, _closed;

    // Lus par le fil d'entrée sans le verrou (une écriture de sortie bloquée ne doit jamais bloquer la saisie, Ctrl+b d compris) : instantanés publiés sous le verrou.
    private sealed record HitState(int Top, int Bottom, IReadOnlyList<PanelZone> Zones);

    private sealed record MouseSnapshot(MouseModes Modes);

    private volatile HitState? _hit;                      // non nul : sem capture la souris (panneau affiché, capture voulue, attache en cours)
    private volatile MouseSnapshot _mouse = new(default); // modes souris demandés par la session

    internal AttachPanelSurface(IAttachTerminal terminal, IAttachPanel? panel, TimeProvider? time = null)
    {
        _terminal = terminal;
        _panel = panel;
        _filter = new PanelOutputFilter(time);
    }

    /// <summary>Un panneau est fourni (affiché ou non selon la préférence et la taille du terminal).</summary>
    internal bool Available => _panel is not null;

    /// <summary>Le panneau est affiché pour la taille actuelle et l'attache n'est pas terminée.</summary>
    internal bool Active
    {
        get
        {
            lock (_gate) return _active && !_closed;
        }
    }

    /// <summary>Le mode usage est réellement affiché (voulu, panneau affiché et terminal assez haut) : seul cas où l'usage global est collecté.</summary>
    internal bool UsageActive
    {
        get
        {
            lock (_gate) return _usageActive && !_closed;
        }
    }

    /// <summary>
    /// sem pilote la souris du terminal (panneau affiché, capture de la souris voulue, attache en cours) : les événements souris sont à lui avant d'être, éventuellement,
    /// à la session. Sans verrou.
    /// </summary>
    internal bool MouseActive => _hit is not null;

    /// <summary>
    /// Que se trouve-t-il sous le point (colonne <paramref name="x"/>, ligne <paramref name="y"/>, à partir de 1) ? Dans le panneau (<c>InPanel</c>), avec la zone
    /// cliquable éventuelle ; hors du panneau, c'est l'écran de la session (mêmes coordonnées : le panneau est en bas). Sans verrou.
    /// </summary>
    internal (bool InPanel, PanelZone? Zone) HitTest(int x, int y)
    {
        var hit = _hit;
        if (hit is null || y < hit.Top || y > hit.Bottom) return (false, null);
        var row = y - hit.Top;
        return (true, hit.Zones.FirstOrDefault(z => z.Row == row && x - 1 >= z.Start && x - 1 < z.End));
    }

    /// <summary>Modes souris actuellement demandés par la session (suivis même quand sem pilote la souris). Sans verrou.</summary>
    internal MouseModes SessionMouseModes => _mouse.Modes;

    /// <summary>L'événement souris encodé comme la session l'a demandé, ou null (elle n'a demandé aucun suivi, ou l'événement n'est pas de ceux qu'elle veut). Sans verrou.</summary>
    internal byte[]? EncodeForSession(MouseReport report) => _mouse.Modes.Encode(report);

    private void PublishHit() => _hit = _capture && !_closed ? new HitState(_rows - _panelRows + 1, _rows, _zones) : null;

    /// <summary>Lignes du pseudo-terminal pour la taille actuelle du terminal.</summary>
    internal int PtyRowsNow
    {
        get
        {
            lock (_gate) return PtyRowsLocked();
        }
    }

    /// <summary>Hauteur actuelle du panneau (0 s'il n'est pas affiché).</summary>
    internal int PanelHeight
    {
        get
        {
            lock (_gate) return _active ? _panelRows : 0;
        }
    }

    private int PtyRowsLocked() => _active ? _rows - _panelRows : _rows;

    /// <summary>Prépare le panneau pour une session (aucune écriture) ; renvoie le nombre de lignes du pseudo-terminal.</summary>
    internal int Configure(string target, int columns, int rows, AttachPanelInfo? initial)
    {
        lock (_gate)
        {
            _target = target;
            _info = initial;
            (_columns, _rows) = (columns, rows);
            try
            {
                _enabled = _panel?.Enabled ?? false;
                _usageWanted = _panel?.UsageMode ?? false;
                _mouseCapture = _panel?.MouseCapture ?? false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                (_enabled, _usageWanted, _mouseCapture) = (true, false, true); // préférences illisibles : panneau normal affiché, souris capturée
            }
            Update();
            return PtyRowsLocked();
        }
    }

    /// <summary>Pose la marge de défilement et dessine le panneau, après l'effacement de l'écran qui ouvre l'attache.</summary>
    internal void Paint()
    {
        lock (_gate)
        {
            if (_closed || !_active) return;
            _marginPending = _drawPending = true;
            Flush([]);
        }
    }

    /// <summary>Écrit une trame de sortie de la session ; le panneau est redessiné si elle l'a effacé, et seulement quand c'est sûr.</summary>
    internal void Output(ReadOnlySpan<byte> payload)
    {
        lock (_gate)
        {
            if (_closed) return;
            // Toujours filtrée : les modes souris demandés par la session sont suivis (et retirés quand sem pilote la souris) ; sans panneau, rien d'autre n'est réécrit.
            var filtered = _filter.Process(payload);
            if (_filter.MouseChanged || _filter.TerminalReset) _mouse = new MouseSnapshot(_filter.Mouse);
            if (_active)
            {
                _drawPending |= _filter.RedrawRequested;
                _marginPending |= _filter.MarginLost;
            }
            if (_capture)
            {
                if (_filter.TerminalReset) _terminalMouse = null; // un reset complet a effacé la souris demandée par sem
                _mouseDirty |= _filter.MouseChanged || _filter.TerminalReset;
            }
            _filter.Acknowledge();
            _filter.AcknowledgeMouse();
            Flush(filtered);
        }
    }

    /// <summary>Nouvelles informations (fil de rafraîchissement) ; le panneau n'est redessiné que si ce qu'il montre change. Sans effet une fois l'attache terminée.</summary>
    internal void SetInfo(AttachPanelInfo info)
    {
        lock (_gate)
        {
            if (_closed) return;
            _info = info.Usage is null && _info?.Usage is { } known ? info with { Usage = known } : info; // hors mode usage la collecte n'en renvoie pas : on garde le dernier connu
            if (!_active) return;
            var previous = _lines;
            Render();
            if (!previous.SequenceEqual(_lines)) _drawPending = true;
            Flush(_filter.Expire());
        }
    }

    /// <summary>
    /// Horloge du fil de rafraîchissement : applique les délais de garde du filtre (mise à jour synchronisée ou curseur sauvegardé jamais terminés…)
    /// et dessine ce qui était reporté.
    /// </summary>
    internal void Tick()
    {
        lock (_gate)
        {
            if (_closed) return;
            Flush(_filter.Expire()); // octets retenus abandonnés, même sans panneau
        }
    }

    /// <summary>Le terminal a changé de taille ; renvoie le nombre de lignes du pseudo-terminal.</summary>
    internal int Resize(int columns, int rows)
    {
        lock (_gate)
        {
            if (_closed) return PtyRowsLocked();
            Relayout(columns, rows);
            return PtyRowsLocked();
        }
    }

    /// <summary>
    /// <c>Ctrl+b s</c> : masque ou affiche le panneau ; renvoie le nombre de lignes du pseudo-terminal. La préférence est enregistrée hors du verrou
    /// (écriture de fichier) : le fil de sortie n'attend pas le disque.
    /// </summary>
    internal int Toggle(int columns, int rows)
    {
        bool enabled;
        int ptyRows;
        lock (_gate)
        {
            if (_closed) return PtyRowsLocked();
            _enabled = !_enabled;
            enabled = _enabled;
            Relayout(columns, rows);
            ptyRows = PtyRowsLocked();
        }
        Save(enabled: enabled, usage: null, mouse: null);
        return ptyRows;
    }

    /// <summary>
    /// <c>Ctrl+b m</c> : le panneau capture la souris ou la laisse à la session (préférence mémorisée). Désactivée, les onglets ne sont plus cliquables et les modes souris
    /// de la session sont relayés directement, comme avant 0.11.0. La taille du pseudo-terminal ne change pas.
    /// </summary>
    internal void ToggleMouse()
    {
        bool capture;
        lock (_gate)
        {
            if (_closed) return;
            _mouseCapture = !_mouseCapture;
            capture = _mouseCapture;
            Update();
            Flush([]);
        }
        Save(enabled: null, usage: null, mouse: capture);
    }

    /// <summary>
    /// <c>Ctrl+b u</c> : bascule le mode usage (panneau affiché au passage s'il était masqué) ; renvoie le nombre de lignes du pseudo-terminal : un seul
    /// changement de taille par bascule. Sur un terminal trop bas, le mode est mémorisé mais refusé (mode normal, indication dans la ligne de la session).
    /// </summary>
    internal int ToggleUsage(int columns, int rows)
    {
        bool usage, showed;
        int ptyRows;
        lock (_gate)
        {
            if (_closed) return PtyRowsLocked();
            showed = !_enabled;
            _usageWanted = showed || !_usageWanted; // panneau masqué : il réapparaît en mode usage, quelle que soit la préférence
            usage = _usageWanted;
            _enabled = true;
            Relayout(columns, rows);
            ptyRows = PtyRowsLocked();
        }
        Save(enabled: showed ? true : null, usage: usage, mouse: null);
        return ptyRows;
    }

    private void Save(bool? enabled, bool? usage, bool? mouse)
    {
        try
        {
            if (_panel is null) return;
            if (enabled is { } e) _panel.Enabled = e;
            if (usage is { } u) _panel.UsageMode = u;
            if (mouse is { } m) _panel.MouseCapture = m;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // préférence non enregistrée : le changement vaut pour cette attache
        }
    }

    /// <summary>
    /// Fin de l'attache : marge pleine et panneau effacé, pour que le tableau de bord s'affiche normalement. <paramref name="reenterAlternateScreen"/>
    /// (retour en écran alternatif de sem) est écrit entre deux remises à zéro : le programme a pu changer de tampon d'écran, chacun a sa marge.
    /// </summary>
    internal void End(string reenterAlternateScreen = "")
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _hit = null;
            var text = new StringBuilder();
            if (_marginSet) text.Append(ReleaseText(clearPanel: true, saveCursor: false));
            text.Append(reenterAlternateScreen);
            if (_marginSet && reenterAlternateScreen.Length > 0) text.Append(ReleaseText(clearPanel: true, saveCursor: false));
            _marginSet = false;
            if (text.Length > 0) _terminal.Write(Encoding.UTF8.GetBytes(text.ToString()));
        }
    }

    // Nouvelle taille et/ou nouvel état voulu (panneau, mode usage) : recalcule si le panneau est affiché, sa hauteur et ce qu'il faut écrire.
    private void Relayout(int columns, int rows)
    {
        var wasActive = _active;
        var (oldRows, oldHeight) = (_rows, _panelRows);
        (_columns, _rows) = (columns, rows);
        Update();
        if (wasActive)
        {
            // Les anciennes lignes du panneau qui ne sont plus dans le nouveau (terminal agrandi : elles sont maintenant au milieu de l'écran ; panneau plus
            // bas ou masqué : elles reviennent à la session) sont effacées ; la session se redessine ensuite (le pseudo-terminal a changé de taille).
            var from = oldRows - oldHeight + 1;
            var to = Math.Min(oldRows, rows);
            var keepFrom = _active ? rows - _panelRows + 1 : rows + 1;
            var last = Math.Min(to, keepFrom - 1);
            if (last >= from) _terminal.Write(Encoding.UTF8.GetBytes(ClearText(from, last, _filter.Safe)));
        }
        if (_active) _marginPending = _drawPending = true;
        else if (wasActive)
        {
            _terminal.Write(Encoding.UTF8.GetBytes(ReleaseText(clearPanel: false, saveCursor: _filter.Safe)));
            _marginSet = false;
        }
        Flush([]);
    }

    // Recalcule si le panneau est affiché (préférence, taille), son mode et sa hauteur, et prépare ce qu'il montre ; le filtre repart de zéro quand le
    // panneau apparaît (les octets qu'il retenait sont écrits, jamais jetés).
    private void Update()
    {
        var was = _active;
        var wasCapture = _capture;
        _active = _panel is not null && _enabled && _rows >= MinRows && _columns >= MinColumns;
        _capture = _active && _mouseCapture;
        _usageRefused = _active && _usageWanted && _rows < AttachPanelLayout.UsageMinRows;
        _usageActive = _active && _usageWanted && !_usageRefused;
        _panelRows = _usageActive ? AttachPanelLayout.UsageRows : AttachPanelLayout.NormalRows;
        _filter.ContentRows = _active ? _rows - _panelRows : 0;
        _filter.InterceptMouse = _capture; // sem pilote la souris du terminal : les demandes de la session sont suivies mais pas relayées
        if (_active != was)
        {
            var held = _filter.Reset(); // octets d'une séquence retenue : transmis tels quels, quel que soit le sens du changement
            if (held.Length > 0) _terminal.Write(held);
            if (!_active) _drawPending = _marginPending = false;
        }
        if (_capture && !wasCapture)
        {
            (_terminalMouse, _mouseDirty) = (null, true); // on ne sait pas ce que la session avait demandé au terminal : tout réécrire
        }
        else if (!_capture && wasCapture)
        {
            // La souris du terminal est rendue à la session : exactement les modes qu'elle a demandés (relayés directement à partir de maintenant).
            _terminal.Write(Encoding.ASCII.GetBytes(_filter.Mouse.Absolute()));
            (_terminalMouse, _mouseDirty) = (null, false);
        }
        if (_active) Render();
        PublishHit();
    }

    private void Render()
    {
        if (_panel is null || _info is null) return;
        try
        {
            var frame = _panel.RenderFrame(_info, _target, _columns, _usageActive, _usageRefused); // une erreur de rendu laisse le panneau précédent (cosmétique)
            (_lines, _zones) = (frame.Lines, frame.Zones);
            PublishHit();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // le panneau ne doit jamais casser l'attache
        }
    }

    // Marge pleine et, au besoin, panneau effacé. Le curseur du programme n'est sauvegardé que si cela ne remplace pas une sauvegarde à lui ;
    // sinon il se redessinera (la taille a changé). La remise de la marge ramène le curseur en haut à gauche : la sauvegarde vient avant.
    private string ReleaseText(bool clearPanel, bool saveCursor)
    {
        var text = new StringBuilder();
        if (saveCursor) text.Append("\u001b7");
        text.Append(FullMargin);
        if (clearPanel && _rows >= _panelRows) text.Append(ClearLines(_rows - _panelRows + 1, _rows));
        if (saveCursor) text.Append("\u001b8");
        return text.ToString();
    }

    private static string ClearLines(int from, int to)
    {
        var text = new StringBuilder();
        for (var row = from; row <= to; row++) text.Append(CleanState).Append($"\u001b[{row};1H\u001b[2K");
        return text.ToString();
    }

    private static string ClearText(int from, int to, bool saveCursor) => saveCursor ? $"\u001b7{ClearLines(from, to)}\u001b8" : ClearLines(from, to);

    // Écrit les octets filtrés, suivis du panneau si un redessin est en attente et que le flux est à une frontière sûre.
    private void Flush(byte[] filtered)
    {
        if (!_active)
        {
            _drawPending = _marginPending = false;
            if (filtered.Length > 0) _terminal.Write(filtered);
            return;
        }
        var safe = _filter.Safe;
        var draw = safe && (_drawPending || _marginPending);
        var mouse = safe && _capture ? TakeMouseText() : [];
        if (!draw && mouse.Length == 0)
        {
            if (filtered.Length > 0) _terminal.Write(filtered);
            return;
        }

        var panel = draw ? Compose(_marginPending) : [];
        var all = new byte[filtered.Length + panel.Length + mouse.Length];
        filtered.CopyTo(all, 0);
        panel.CopyTo(all, filtered.Length);
        mouse.CopyTo(all, filtered.Length + panel.Length);
        if (draw)
        {
            if (_marginPending) _marginSet = true;
            _drawPending = _marginPending = false;
        }
        _terminal.Write(all);
    }

    // Modes souris à demander au terminal : ceux du panneau (clics, molette en SGR) plus les glissés ou mouvements que la session a demandés.
    private byte[] TakeMouseText()
    {
        if (!_mouseDirty) return [];
        var desired = MouseModes.ForPanel(_filter.Mouse);
        var text = _terminalMouse is { } current ? MouseModes.Diff(current, desired) : desired.Absolute();
        (_terminalMouse, _mouseDirty) = (desired, false);
        return Encoding.ASCII.GetBytes(text);
    }

    // Curseur sauvegardé (DECSC) puis restauré (DECRC, avec attributs, jeu de caractères et mode d'origine) : la position du programme n'est pas touchée.
    // Le mode d'origine est coupé pour que le positionnement soit absolu, même si le programme l'a activé.
    private byte[] Compose(bool margin)
    {
        var text = new StringBuilder("\u001b7\u001b[?6l");
        if (margin) text.Append($"\u001b[1;{_rows - _panelRows}r");
        for (var i = 0; i < _panelRows; i++)
            text.Append(CleanState).Append($"\u001b[{_rows - _panelRows + 1 + i};1H\u001b[2K").Append(i < _lines.Count ? _lines[i] : "").Append("\u001b[0m");
        text.Append("\u001b8");
        return Encoding.UTF8.GetBytes(text.ToString());
    }
}
