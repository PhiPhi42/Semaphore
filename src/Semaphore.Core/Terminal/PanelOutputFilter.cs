using System.Text;

namespace Semaphore.Core.Terminal;

/// <summary>
/// Filtre à état appliqué à la sortie d'une session pendant que le panneau d'attache occupe les deux dernières lignes du terminal du client.
/// Il ne fait pas d'émulation : il reconnaît seulement les séquences qui touchent au panneau ou qui empêchent de le dessiner sans risque.
/// <list type="bullet">
/// <item>DECSTBM (<c>CSI r</c>, <c>CSI t;b r</c>) : réécrit pour que le bas de la marge ne dépasse pas <see cref="ContentRows"/>.</item>
/// <item>Effacements d'écran (<c>CSI J</c>, <c>0J</c>, <c>2J</c>, <c>3J</c>), <c>ESC c</c>, <c>CSI ! p</c>, écran alternatif (<c>?1049</c>, <c>?1047</c>, <c>?47</c>) :
/// le panneau doit être redessiné (<see cref="RedrawRequested"/>) ; <c>ESC c</c> et <c>CSI ! p</c> remettent aussi la marge à zéro (<see cref="MarginLost"/>).</item>
/// <item><see cref="Safe"/> : faux au milieu d'une séquence ou d'un caractère UTF-8 (les trames peuvent couper n'importe où), pendant une mise à jour synchronisée
/// (<c>CSI ?2026h</c> … <c>l</c>) et tant que le programme a un curseur sauvegardé qu'il n'a pas restauré (<c>ESC 7</c>/<c>CSI s</c> sans <c>ESC 8</c>/<c>CSI u</c>) :
/// injecter quoi que ce soit à ce moment-là corromprait l'affichage.</item>
/// </list>
/// Seules les séquences CSI dont les paramètres sont encore des chiffres et des points-virgules sont retenues (candidates à la réécriture) ;
/// tout le reste est transmis au fil de l'eau. Classe pure, non thread-safe : l'appelant sérialise les appels.
/// </summary>
public sealed class PanelOutputFilter
{
    private enum State { Ground, Esc, EscInter, Csi, Str, StrEsc }

    private const byte Escape = 0x1B;

    private State _state = State.Ground;
    private readonly List<byte> _held = []; // début de séquence retenu (ESC, ESC [ 12 ;…) tant qu'elle peut être réécrite
    private readonly StringBuilder _params = new();
    private readonly StringBuilder _intermediates = new();
    private bool _withhold;
    private int _utf8; // octets de continuation attendus pour terminer le caractère UTF-8 en cours
    private bool _synchronized;
    private bool _cursorSaved;

    /// <summary>Nombre de lignes laissées au programme (lignes du terminal moins le panneau) ; 0 ou moins : aucune réécriture.</summary>
    public int ContentRows { get; set; }

    /// <summary>Vrai si le flux est à une frontière sûre : on peut y insérer des octets (panneau, sauvegarde du curseur).</summary>
    public bool Safe => _state == State.Ground && _utf8 == 0 && !_synchronized && !_cursorSaved;

    /// <summary>Une séquence qui a pu effacer ou déplacer le panneau est passée depuis le dernier <see cref="Acknowledge"/>.</summary>
    public bool RedrawRequested { get; private set; }

    /// <summary>La marge de défilement a été remise à zéro par le programme (<c>ESC c</c>, <c>CSI ! p</c>) : le panneau doit la rétablir.</summary>
    public bool MarginLost { get; private set; }

    /// <summary>Prend en compte <see cref="RedrawRequested"/> et <see cref="MarginLost"/> (le panneau a été redessiné, ou le sera).</summary>
    public void Acknowledge() => RedrawRequested = MarginLost = false;

    /// <summary>Filtre une trame de sortie ; renvoie les octets à écrire sur le terminal du client (des octets peuvent être retenus jusqu'à la trame suivante).</summary>
    public byte[] Process(ReadOnlySpan<byte> data)
    {
        var output = new List<byte>(data.Length + 16);
        foreach (var b in data) Feed(b, output);
        return [.. output];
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
                    _utf8 = 0; // un caractère UTF-8 interrompu par une séquence ne bloque pas le panneau
                    _held.Clear();
                    _held.Add(b);
                    _state = State.Esc;
                    return;
                }
                output.Add(b);
                if ((b & 0xC0) == 0x80) _utf8 = Math.Max(0, _utf8 - 1);
                else _utf8 = b >= 0xF0 ? 3 : b >= 0xE0 ? 2 : b >= 0xC0 ? 1 : 0;
                return;

            case State.Esc:
                switch (b)
                {
                    case (byte)'[':
                        _held.Add(b);
                        _params.Clear();
                        _intermediates.Clear();
                        _withhold = true;
                        _state = State.Csi;
                        return;
                    case (byte)']' or (byte)'P' or (byte)'X' or (byte)'^' or (byte)'_': // OSC, DCS, SOS, PM, APC : chaîne jusqu'à BEL ou ST
                        Release(output);
                        output.Add(b);
                        _state = State.Str;
                        return;
                    case Escape: // l'ESC précédent était seul
                        Release(output);
                        _held.Add(b);
                        return;
                    case >= 0x20 and <= 0x2F:
                        Release(output);
                        output.Add(b);
                        _state = State.EscInter;
                        return;
                    case >= 0x30 and <= 0x7E:
                        if (b == '7') _cursorSaved = true;
                        else if (b == '8') _cursorSaved = false;
                        else if (b == 'c') HardReset();
                        Release(output);
                        output.Add(b);
                        _state = State.Ground;
                        return;
                    default: // contrôle au milieu d'une séquence : elle est abandonnée
                        Release(output);
                        _state = State.Ground;
                        Feed(b, output);
                        return;
                }

            case State.EscInter:
                output.Add(b);
                if (b is < 0x20 or > 0x2F) _state = State.Ground;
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
                if (b == 0x07) _state = State.Ground;
                return;

            case State.StrEsc:
                if (b == '\\')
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
                if (_withhold && !(b is >= (byte)'0' and <= (byte)'9' || b == ';')) _withhold = false; // plus candidate à la réécriture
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
                case 'r' when _withhold: // DECSTBM : les paramètres sont tous numériques (sinon la séquence n'est plus retenue)
                    RedrawRequested = true;
                    if (ContentRows > 0 && TryClampMargins(parameters, out var margins))
                    {
                        _held.Clear();
                        output.AddRange(Encoding.ASCII.GetBytes(margins));
                        rewritten = true;
                    }
                    break;
                case 'J' when parameters.TrimStart('?') is "" or "0" or "2" or "3":
                    RedrawRequested = true;
                    break;
                case 's' when parameters.Length == 0:
                    _cursorSaved = true;
                    break;
                case 'u' when parameters.Length == 0:
                    _cursorSaved = false;
                    break;
                case 'h' or 'l' when parameters.StartsWith('?'):
                    foreach (var part in parameters[1..].Split(';'))
                        switch (part)
                        {
                            case "2026":
                                _synchronized = final == 'h';
                                break;
                            case "1049" or "1047" or "47":
                                RedrawRequested = true;
                                break;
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
