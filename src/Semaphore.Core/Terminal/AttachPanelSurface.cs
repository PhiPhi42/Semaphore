using System.Text;

namespace Semaphore.Core.Terminal;

/// <summary>
/// Côté terminal du panneau d'attache : réserve les deux dernières lignes (marge de défilement <c>CSI 1;n r</c>), les dessine et les redessine
/// sans jamais corrompre l'affichage du programme (voir <see cref="PanelOutputFilter"/>). Toutes les écritures passent par un verrou unique :
/// le fil de sortie, le fil de rafraîchissement, le redimensionnement et le clavier ne s'entrecroisent jamais.
/// Sans panneau (<see cref="IAttachPanel"/> absent) ou terminal trop petit, la sortie est écrite telle quelle.
/// </summary>
internal sealed class AttachPanelSurface
{
    /// <summary>Lignes occupées par le panneau.</summary>
    internal const int PanelRows = 2;

    /// <summary>Taille minimale du terminal pour afficher le panneau.</summary>
    internal const int MinRows = 12, MinColumns = 40;

    private const string FullMargin = "\u001b[r";

    private readonly IAttachTerminal _terminal;
    private readonly IAttachPanel? _panel;
    private readonly object _gate = new();
    private readonly PanelOutputFilter _filter = new();

    private string _target = "";
    private AttachPanelInfo? _info;
    private IReadOnlyList<string> _lines = [];
    private int _columns, _rows;
    private bool _enabled, _active, _marginSet, _drawPending, _marginPending, _closed;

    internal AttachPanelSurface(IAttachTerminal terminal, IAttachPanel? panel)
    {
        _terminal = terminal;
        _panel = panel;
    }

    /// <summary>Un panneau est fourni (affiché ou non selon la préférence et la taille du terminal).</summary>
    internal bool Available => _panel is not null;

    /// <summary>Le panneau est affiché pour la taille actuelle.</summary>
    internal bool Active
    {
        get
        {
            lock (_gate) return _active;
        }
    }

    /// <summary>Lignes à donner au pseudo-terminal de la session pour un terminal de <paramref name="rows"/> lignes.</summary>
    internal static int PtyRows(int rows, bool panelActive) => panelActive ? rows - PanelRows : rows;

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
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _enabled = true; // préférence illisible : affiché
            }
            Update();
            return PtyRows(_rows, _active);
        }
    }

    /// <summary>Pose la marge de défilement et dessine le panneau, après l'effacement de l'écran qui ouvre l'attache.</summary>
    internal void Paint()
    {
        lock (_gate)
        {
            if (!_active) return;
            _marginPending = _drawPending = true;
            Flush([]);
        }
    }

    /// <summary>Écrit une trame de sortie de la session ; le panneau est redessiné si elle l'a effacé, et seulement quand c'est sûr.</summary>
    internal void Output(ReadOnlySpan<byte> payload)
    {
        lock (_gate)
        {
            if (_panel is null)
            {
                _terminal.Write(payload);
                return;
            }
            var filtered = _filter.Process(payload);
            _drawPending |= _filter.RedrawRequested;
            _marginPending |= _filter.MarginLost;
            _filter.Acknowledge();
            Flush(filtered);
        }
    }

    /// <summary>Nouvelles informations (fil de rafraîchissement) ; sans effet une fois l'attache terminée.</summary>
    internal void SetInfo(AttachPanelInfo info)
    {
        lock (_gate)
        {
            if (_closed) return;
            _info = info;
            if (!_active) return;
            Render();
            _drawPending = true;
            Flush([]);
        }
    }

    /// <summary>Le terminal a changé de taille ; renvoie le nombre de lignes du pseudo-terminal.</summary>
    internal int Resize(int columns, int rows)
    {
        lock (_gate)
        {
            (_columns, _rows) = (columns, rows);
            var wasActive = _active;
            Update();
            if (_active) _marginPending = _drawPending = true;
            else if (wasActive) Release();
            Flush([]);
            return PtyRows(_rows, _active);
        }
    }

    /// <summary><c>Ctrl+b s</c> : masque ou affiche le panneau (préférence mémorisée) ; renvoie le nombre de lignes du pseudo-terminal.</summary>
    internal int Toggle()
    {
        lock (_gate)
        {
            _enabled = !_enabled;
            try
            {
                if (_panel is not null) _panel.Enabled = _enabled;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // préférence non enregistrée : le changement vaut pour cette attache
            }
            var wasActive = _active;
            Update();
            if (_active) _marginPending = _drawPending = true;
            else if (wasActive) Release(clearPanel: true);
            Flush([]);
            return PtyRows(_rows, _active);
        }
    }

    /// <summary>Fin de l'attache : marge pleine et panneau effacé, pour que le tableau de bord s'affiche normalement.</summary>
    internal void End()
    {
        lock (_gate)
        {
            _closed = true;
            if (_marginSet) Release(clearPanel: true);
        }
    }

    // Recalcule si le panneau est affiché (préférence, taille) et prépare ce qu'il montre.
    private void Update()
    {
        _active = _panel is not null && _enabled && _rows >= MinRows && _columns >= MinColumns;
        _filter.ContentRows = _active ? _rows - PanelRows : 0;
        if (_active) Render();
    }

    private void Render()
    {
        if (_panel is null || _info is null) return;
        try
        {
            _lines = _panel.Render(_info, _target, _columns); // une erreur de rendu laisse les lignes précédentes (cosmétique)
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // le panneau ne doit jamais casser l'attache
        }
    }

    // Marge pleine et, au besoin, panneau effacé (le terminal sait déjà que sa taille a changé : pas de positionnement hasardeux sinon).
    private void Release(bool clearPanel = false)
    {
        // Le curseur du programme n'est sauvegardé que si cela ne remplace pas une sauvegarde à lui ; sinon il se redessinera (la taille a changé).
        // La remise de la marge ramène le curseur en haut à gauche : la sauvegarde vient avant.
        var save = _filter.Safe;
        var text = new StringBuilder();
        if (save) text.Append("\u001b7");
        text.Append(FullMargin);
        if (clearPanel && _rows >= PanelRows) text.Append($"\u001b[{_rows - 1};1H\u001b[2K\u001b[{_rows};1H\u001b[2K");
        if (save) text.Append("\u001b8");
        _marginSet = false;
        _drawPending = _marginPending = false;
        _terminal.Write(Encoding.UTF8.GetBytes(text.ToString()));
    }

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

    // Curseur sauvegardé (DECSC) puis restauré (DECRC, avec attributs et mode d'origine) : la position du programme n'est pas touchée.
    // Le mode d'origine est coupé pour que le positionnement soit absolu, même si le programme l'a activé.
    private byte[] Compose(bool margin)
    {
        var text = new StringBuilder("\u001b7\u001b[?6l");
        if (margin) text.Append($"\u001b[1;{_rows - PanelRows}r");
        for (var i = 0; i < PanelRows; i++)
            text.Append($"\u001b[{_rows - PanelRows + 1 + i};1H\u001b[2K").Append(i < _lines.Count ? _lines[i] : "").Append("\u001b[0m");
        text.Append("\u001b8");
        return Encoding.UTF8.GetBytes(text.ToString());
    }
}
