using System.Text;

namespace Semaphore.Core.Terminal;

/// <summary>
/// Filtre à état appliqué à la sortie d'une session pendant que le panneau d'attache occupe les deux dernières lignes du terminal du client.
/// Il ne fait pas d'émulation : il reconnaît seulement les séquences qui touchent au panneau ou qui empêchent de le dessiner sans risque.
/// <list type="bullet">
/// <item>DECSTBM (<c>CSI r</c>, <c>CSI t;b r</c>) : réécrit pour que le bas de la marge ne dépasse pas <see cref="ContentRows"/>.</item>
/// <item>Effacements d'écran (<c>CSI J</c>, <c>0J</c>, <c>2J</c>, <c>3J</c>), <c>ESC c</c>, <c>CSI ! p</c>, écran alternatif (<c>?1049</c>, <c>?1047</c>, <c>?47</c>) :
/// le panneau doit être redessiné (<see cref="RedrawRequested"/>). <c>ESC c</c>, <c>CSI ! p</c> et les changements d'écran alternatif remettent aussi la marge en
/// cause (<see cref="MarginLost"/> : les marges sont propres à chaque tampon d'écran sur certains terminaux), sauf si un DECSTBM suit dans la même trame.</item>
/// <item><see cref="Safe"/> : faux au milieu d'une séquence ou d'un caractère UTF-8 (les trames peuvent couper n'importe où), pendant une mise à jour synchronisée
/// (<c>CSI ?2026h</c> … <c>l</c>) et tant que le programme a un curseur sauvegardé qu'il n'a pas restauré (<c>ESC 7</c>/<c>CSI s</c> sans <c>ESC 8</c>/<c>CSI u</c>) :
/// injecter quoi que ce soit à ce moment-là corromprait l'affichage. Ces états ont un délai de garde (<see cref="SynchronizedLimit"/>, <see cref="StuckLimit"/>) :
/// un programme qui ne les termine jamais ne prive pas le panneau d'affichage indéfiniment.</item>
/// </list>
/// <para>
/// Les modes souris (<c>?9</c>, <c>?1000</c>, <c>?1002</c>, <c>?1003</c>, <c>?1005</c>, <c>?1006</c>, <c>?1015</c>) sont retirés de la sortie quand <see cref="InterceptMouse"/>
/// (sem pilote la souris du terminal : le panneau est affiché) et suivis dans tous les cas (<see cref="Mouse"/>).
/// </para>
/// Seules les séquences CSI dont les paramètres sont encore des chiffres et des points-virgules (si <see cref="ContentRows"/> est positif : DECSTBM) ou qui commencent
/// par « ? » quand les modes souris sont retirés sont retenues (candidates à la réécriture) ; tout le reste est transmis au fil de l'eau. <c>CAN</c> et <c>SUB</c> annulent la séquence en cours. Classe pure, non thread-safe : l'appelant sérialise les appels.
/// </summary>
public sealed class PanelOutputFilter
{
    private enum State { Ground, Esc, EscInter, Csi, Str, StrEsc }

    private const byte Escape = 0x1B, Cancel = 0x18, Substitute = 0x1A, Bell = 0x07;

    /// <summary>Durée au-delà de laquelle une mise à jour synchronisée (<c>?2026h</c>) non terminée n'empêche plus de dessiner (les terminaux la bornent aussi).</summary>
    public static readonly TimeSpan SynchronizedLimit = TimeSpan.FromSeconds(1);

    /// <summary>Durée au-delà de laquelle un curseur sauvegardé non restauré, une séquence ou une chaîne (OSC, DCS) inachevée sont considérés comme abandonnés.</summary>
    public static readonly TimeSpan StuckLimit = TimeSpan.FromSeconds(3);

    private readonly TimeProvider _time;
    private DateTimeOffset _now, _synchronizedSince, _savedSince, _unsafeSince;
    private State _state = State.Ground;
    private readonly List<byte> _held = []; // début de séquence retenu (ESC, ESC [ 12 ;…) tant qu'elle peut être réécrite
    private readonly StringBuilder _params = new();
    private readonly StringBuilder _intermediates = new();
    private bool _withhold;
    private bool _privateMode; // la CSI en cours commence par « ? » (modes privés)
    private bool _stringIsOsc; // BEL ne termine qu'une chaîne OSC ; les autres (DCS…) ne finissent que par ST
    private int _utf8;         // octets de continuation attendus pour terminer le caractère UTF-8 en cours
    private bool _synchronized;
    private bool _cursorSaved;

    public PanelOutputFilter(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Retire les demandes de mode souris de la session au lieu de les relayer (sem pilote la souris du terminal) ; elles sont suivies dans tous les cas.</summary>
    public bool InterceptMouse { get; set; }

    /// <summary>Modes souris actuellement demandés par la session (suivis même sans interception).</summary>
    public MouseModes Mouse { get; private set; }

    /// <summary>Les modes souris de la session ont changé depuis le dernier <see cref="AcknowledgeMouse"/>.</summary>
    public bool MouseChanged { get; private set; }

    /// <summary>Un reset complet (<c>ESC c</c>, <c>CSI ! p</c>) est passé : le terminal a perdu tous ses modes, y compris la souris que sem lui avait demandée.</summary>
    public bool TerminalReset { get; private set; }

    public void AcknowledgeMouse() => MouseChanged = TerminalReset = false;

    /// <summary>Nombre de lignes laissées au programme (lignes du terminal moins le panneau) ; 0 ou moins : aucune réécriture.</summary>
    public int ContentRows { get; set; }

    /// <summary>Vrai si le flux est à une frontière sûre : on peut y insérer des octets (panneau, sauvegarde du curseur).</summary>
    public bool Safe => _state == State.Ground && _utf8 == 0 && !_synchronized && !_cursorSaved;

    /// <summary>Une séquence qui a pu effacer ou déplacer le panneau est passée depuis le dernier <see cref="Acknowledge"/>.</summary>
    public bool RedrawRequested { get; private set; }

    /// <summary>La marge de défilement a pu être remise à zéro (<c>ESC c</c>, <c>CSI ! p</c>, changement d'écran alternatif) : le panneau doit la rétablir.</summary>
    public bool MarginLost { get; private set; }

    /// <summary>Prend en compte <see cref="RedrawRequested"/> et <see cref="MarginLost"/> (le panneau a été redessiné, ou le sera).</summary>
    public void Acknowledge() => RedrawRequested = MarginLost = false;

    /// <summary>Oublie tout l'état (le panneau n'était pas affiché, ou ne l'est plus) ; renvoie les octets retenus, à écrire tels quels.</summary>
    public byte[] Reset()
    {
        var held = _held.ToArray();
        _held.Clear();
        _state = State.Ground;
        _utf8 = 0;
        _synchronized = _cursorSaved = false;
        RedrawRequested = MarginLost = false;
        return held;
    }

    /// <summary>Applique les délais de garde (le temps passe aussi sans sortie) ; renvoie les octets retenus qui sont abandonnés, à écrire tels quels.</summary>
    public byte[] Expire()
    {
        _now = _time.GetUtcNow();
        return ExpireCore();
    }

    private byte[] ExpireCore()
    {
        if (_synchronized && _now - _synchronizedSince >= SynchronizedLimit) _synchronized = false;
        if (_cursorSaved && _now - _savedSince >= StuckLimit) _cursorSaved = false;
        if ((_state != State.Ground || _utf8 > 0) && _now - _unsafeSince >= StuckLimit)
        {
            var held = _held.ToArray();
            _held.Clear();
            _state = State.Ground;
            _utf8 = 0;
            return held;
        }
        return [];
    }

    /// <summary>Filtre une trame de sortie ; renvoie les octets à écrire sur le terminal du client (des octets peuvent être retenus jusqu'à la trame suivante).</summary>
    public byte[] Process(ReadOnlySpan<byte> data)
    {
        _now = _time.GetUtcNow();
        var output = new List<byte>(data.Length + 16);
        output.AddRange(ExpireCore());
        var i = 0;
        while (i < data.Length)
        {
            if (_state != State.Ground)
            {
                Feed(data[i++], output);
                continue;
            }
            // Au repos, le texte ordinaire est copié en bloc jusqu'au prochain ESC.
            var rest = data[i..];
            var escape = rest.IndexOf(Escape);
            var chunk = escape < 0 ? rest : rest[..escape];
            if (chunk.Length > 0)
            {
                output.AddRange(chunk);
                TrackUtf8(chunk);
                i += chunk.Length;
            }
            if (escape >= 0) Feed(data[i++], output);
        }
        return [.. output];
    }

    // Caractère UTF-8 resté ouvert à la fin d'un bloc : on cherche son octet de tête parmi les 4 derniers.
    private void TrackUtf8(ReadOnlySpan<byte> chunk)
    {
        var before = _utf8;
        for (var back = 1; back <= Math.Min(4, chunk.Length); back++)
        {
            var b = chunk[^back];
            if ((b & 0xC0) == 0x80) continue;
            var need = b >= 0xF0 ? 3 : b >= 0xE0 ? 2 : b >= 0xC0 ? 1 : 0;
            _utf8 = Math.Max(0, need - (back - 1));
            if (_utf8 > 0 && before == 0) _unsafeSince = _now;
            return;
        }
        _utf8 = chunk.Length <= 4 ? Math.Max(0, _utf8 - chunk.Length) : 0; // que des octets de continuation : ils achèvent le caractère précédent
    }

    private void Release(List<byte> output)
    {
        output.AddRange(_held);
        _held.Clear();
    }

    private void Feed(byte b, List<byte> output)
    {
        switch (_state)
        {
            case State.Ground:
                if (b == Escape)
                {
                    if (_utf8 == 0) _unsafeSince = _now;
                    _utf8 = 0; // un caractère UTF-8 interrompu par une séquence ne bloque pas le panneau
                    _held.Clear();
                    _held.Add(b);
                    _state = State.Esc;
                    return;
                }
                output.Add(b);
                TrackUtf8([b]);
                return;

            case State.Esc:
                switch (b)
                {
                    case (byte)'[':
                        _held.Add(b);
                        _params.Clear();
                        _intermediates.Clear();
                        _withhold = _held.Count == 2; // ESC déjà transmis (contrôle intercalé) : plus candidate à la réécriture
                        _privateMode = false;
                        _state = State.Csi;
                        return;
                    case (byte)']' or (byte)'P' or (byte)'X' or (byte)'^' or (byte)'_': // OSC, DCS, SOS, PM, APC : chaîne jusqu'à ST (ou BEL pour OSC)
                        Release(output);
                        output.Add(b);
                        _stringIsOsc = b == ']';
                        _state = State.Str;
                        return;
                    case Escape: // l'ESC précédent était seul
                        Release(output);
                        _held.Add(b);
                        return;
                    case Cancel or Substitute: // annulent la séquence
                        Release(output);
                        output.Add(b);
                        _state = State.Ground;
                        return;
                    case < 0x20: // autre contrôle : exécuté sans clore la séquence
                        Release(output);
                        output.Add(b);
                        return;
                    case >= 0x20 and <= 0x2F:
                        Release(output);
                        output.Add(b);
                        _state = State.EscInter;
                        return;
                    case >= 0x30 and <= 0x7E:
                        if (b == '7' && !_cursorSaved)
                        {
                            _cursorSaved = true;
                            _savedSince = _now;
                        }
                        else if (b == '8') _cursorSaved = false;
                        else if (b == 'c') HardReset();
                        Release(output);
                        output.Add(b);
                        _state = State.Ground;
                        return;
                    default: // DEL ou octet hors séquence : la séquence est abandonnée
                        Release(output);
                        _state = State.Ground;
                        Feed(b, output);
                        return;
                }

            case State.EscInter:
                if (b == Escape)
                {
                    _held.Clear();
                    _held.Add(b);
                    _state = State.Esc;
                    return;
                }
                output.Add(b);
                if (b is Cancel or Substitute or > 0x2F) _state = State.Ground; // octet final, ou séquence annulée ; un autre contrôle ne la clôt pas
                return;

            case State.Str:
                if (b == Escape)
                {
                    _held.Clear();
                    _held.Add(b);
                    _state = State.StrEsc;
                    return;
                }
                output.Add(b);
                if (b is Cancel or Substitute || b == Bell && _stringIsOsc) _state = State.Ground;
                return;

            case State.StrEsc:
                if (b == '\\')
                {
                    Release(output);
                    output.Add(b);
                    _state = State.Ground;
                    return;
                }
                if (b is Cancel or Substitute)
                {
                    Release(output);
                    output.Add(b);
                    _state = State.Ground;
                    return;
                }
                _state = State.Esc; // l'ESC retenu ouvre une nouvelle séquence
                Feed(b, output);
                return;

            case State.Csi:
                FeedCsi(b, output);
                return;
        }
    }

    private void FeedCsi(byte b, List<byte> output)
    {
        switch (b)
        {
            case >= 0x30 and <= 0x3F: // paramètres (chiffres, « ; », et « ? < = > : »)
                _params.Append((char)b);
                if (_params.Length == 1 && b == '?') _privateMode = true;
                var digit = b is >= (byte)'0' and <= (byte)'9' || b == ';';
                // Candidate à la réécriture : modes privés (« ?1000 »…) seulement si les demandes de mode souris sont retirées (sem pilote la souris), DECSTBM seulement si des
                // lignes sont réservées. Sinon rien n'est retenu : les modes sont suivis au passage et la séquence part sans attendre.
                var candidate = _privateMode ? InterceptMouse && (digit || (b == '?' && _params.Length == 1)) : digit && ContentRows > 0;
                if (_withhold && !candidate) _withhold = false; // plus candidate à la réécriture
                if (_withhold) _held.Add(b);
                else
                {
                    Release(output);
                    output.Add(b);
                }
                return;
            case >= 0x20 and <= 0x2F:
                _intermediates.Append((char)b);
                _withhold = false;
                Release(output);
                output.Add(b);
                return;
            case >= 0x40 and <= 0x7E:
                FinishCsi(b, output);
                return;
            case Escape: // séquence abandonnée par une autre
                Release(output);
                _held.Add(b);
                _state = State.Esc;
                return;
            case Cancel or Substitute: // annulent la séquence
                Release(output);
                output.Add(b);
                _state = State.Ground;
                return;
            default: // contrôle (retour chariot…) ou octet hors séquence : transmis, la séquence continue
                _withhold = false;
                Release(output);
                output.Add(b);
                return;
        }
    }

    private void FinishCsi(byte final, List<byte> output)
    {
        _state = State.Ground;
        var parameters = _params.ToString();
        var rewritten = false;

        if (_intermediates.Length == 0)
        {
            switch ((char)final)
            {
                case 'r' when _withhold && !_privateMode: // DECSTBM : les paramètres sont tous numériques (sinon la séquence n'est plus retenue)
                    RedrawRequested = true;
                    if (ContentRows > 0 && TryClampMargins(parameters, out var margins))
                    {
                        _held.Clear();
                        output.AddRange(Encoding.ASCII.GetBytes(margins));
                        rewritten = true;
                        MarginLost = false; // la marge est posée, bornée aux lignes du programme
                    }
                    break;
                case 'J' when parameters.TrimStart('?') is "" or "0" or "2" or "3":
                    RedrawRequested = true;
                    break;
                case 's' when parameters.Length == 0:
                    if (!_cursorSaved) _savedSince = _now;
                    _cursorSaved = true;
                    break;
                case 'u' when parameters.Length == 0:
                    _cursorSaved = false;
                    break;
                case 'h' or 'l' when parameters.StartsWith('?'):
                    var on = final == 'h';
                    List<string> kept = [];
                    var dropped = false;
                    foreach (var part in parameters[1..].Split(';'))
                    {
                        var drop = false;
                        if (int.TryParse(part, out var mode))
                        {
                            switch (mode)
                            {
                                case 2026:
                                    if (on && !_synchronized) _synchronizedSince = _now;
                                    _synchronized = on;
                                    break;
                                case 1049 or 1047 or 47:
                                    RedrawRequested = MarginLost = true; // chaque tampon d'écran a sa marge (iTerm2, Windows Terminal)
                                    break;
                                default:
                                    if (MouseModes.IsMouseMode(mode))
                                    {
                                        var next = Mouse.With(mode, on);
                                        if (next != Mouse)
                                        {
                                            Mouse = next;
                                            MouseChanged = true;
                                        }
                                        drop = InterceptMouse && _withhold;
                                    }
                                    break;
                            }
                        }
                        if (drop) dropped = true;
                        else kept.Add(part);
                    }
                    if (dropped)
                    {
                        _held.Clear(); // la séquence est réécrite sans les modes retirés (rien du tout s'il n'en reste aucun)
                        if (kept.Count > 0) output.AddRange(Encoding.ASCII.GetBytes($"\u001b[?{string.Join(';', kept)}{(char)final}"));
                        rewritten = true;
                    }
                    break;
            }
        }
        else if (_intermediates.ToString() == "!" && final == 'p' && parameters.Length == 0)
        {
            HardReset(); // DECSTR (réinitialisation douce) remet la marge de défilement à zéro
        }

        if (rewritten) return;
        Release(output);
        output.Add(final);
    }

    private void HardReset()
    {
        RedrawRequested = MarginLost = true;
        if (Mouse != default)
        {
            Mouse = default;
            MouseChanged = true;
        }
        TerminalReset = true;
        _cursorSaved = false;
        _synchronized = false;
    }

    // « CSI [haut] ; [bas] r » : valeurs absentes ou nulles = 1 et dernière ligne ; le bas ne dépasse jamais les lignes du programme.
    private bool TryClampMargins(string parameters, out string sequence)
    {
        sequence = "";
        var parts = parameters.Split(';');
        if (parts.Length > 2) return false;
        var top = parts[0].Length > 0 && int.TryParse(parts[0], out var t) && t > 0 ? t : 1;
        var bottom = parts.Length > 1 && parts[1].Length > 0 && int.TryParse(parts[1], out var bt) && bt > 0 ? bt : ContentRows;
        sequence = $"\u001b[{top};{Math.Min(bottom, ContentRows)}r";
        return true;
    }
}
