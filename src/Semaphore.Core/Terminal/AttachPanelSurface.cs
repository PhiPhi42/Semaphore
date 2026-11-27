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
    private int _columns, _rows, _panelRows = AttachPanelLayout.NormalRows;
    private bool _enabled, _usageWanted, _active, _usageActive, _usageRefused, _marginSet, _drawPending, _marginPending, _closed;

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
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                (_enabled, _usageWanted) = (true, false); // préférences illisibles : panneau normal affiché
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
            if (!_active)
            {
                _terminal.Write(payload); // pas de panneau : comme avant, sans filtre
                return;
            }
            var filtered = _filter.Process(payload);
            _drawPending |= _filter.RedrawRequested;
            _marginPending |= _filter.MarginLost;
            _filter.Acknowledge();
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
            if (_closed || !_active) return;
            Flush(_filter.Expire());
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
        Save(enabled: enabled, usage: null);
        return ptyRows;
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
        Save(enabled: showed ? true : null, usage: usage);
        return ptyRows;
    }

    private void Save(bool? enabled, bool? usage)
    {
        try
        {
            if (_panel is null) return;
            if (enabled is { } e) _panel.Enabled = e;
            if (usage is { } u) _panel.UsageMode = u;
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
    // panneau apparaît.
    private void Update()
    {
        var was = _active;
        _active = _panel is not null && _enabled && _rows >= MinRows && _columns >= MinColumns;
        _usageRefused = _active && _usageWanted && _rows < AttachPanelLayout.UsageMinRows;
        _usageActive = _active && _usageWanted && !_usageRefused;
        _panelRows = _usageActive ? AttachPanelLayout.UsageRows : AttachPanelLayout.NormalRows;
        _filter.ContentRows = _active ? _rows - _panelRows : 0;
        if (_active && !was) _filter.Reset();
        if (!_active && was)
        {
            var held = _filter.Reset(); // octets d'une séquence retenue : transmis tels quels
            if (held.Length > 0) _terminal.Write(held);
            _drawPending = _marginPending = false;
        }
        if (_active) Render();
    }

    private void Render()
    {
        if (_panel is null || _info is null) return;
        try
        {
            _lines = _panel.Render(_info, _target, _columns, _usageActive, _usageRefused); // une erreur de rendu laisse les lignes précédentes (cosmétique)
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
        if ((!_drawPending && !_marginPending) || !_filter.Safe)
        {
            if (filtered.Length > 0) _terminal.Write(filtered);
            return;
        }

        var panel = Compose(_marginPending);
        var all = new byte[filtered.Length + panel.Length];
        filtered.CopyTo(all, 0);
        panel.CopyTo(all, filtered.Length);
        if (_marginPending) _marginSet = true;
        _drawPending = _marginPending = false;
        _terminal.Write(all);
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
