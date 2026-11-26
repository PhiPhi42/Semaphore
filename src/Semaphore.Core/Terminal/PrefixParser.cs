namespace Semaphore.Core.Terminal;

public enum PrefixEventKind
{
    /// <summary>Octets à transmettre tels quels à la session.</summary>
    Forward,

    /// <summary>Commande de préfixe (<c>d</c>, <c>0</c>, <c>n</c>, <c>p</c>) : rien n'est transmis à la session.</summary>
    Command
}

public readonly record struct PrefixEvent(PrefixEventKind Kind, byte[] Data, char Command = '\0');

/// <summary>
/// Analyse l'entrée du terminal pendant une attache : <c>Ctrl+b</c> (0x02) est le préfixe, comme sous tmux. Suivi d'une commande
/// (<c>d</c> détache, <c>0</c> tableau de bord, <c>n</c>/<c>p</c> session suivante/précédente), il n'atteint pas la session ;
/// <c>Ctrl+b Ctrl+b</c> envoie un vrai 0x02 ; toute autre touche après le préfixe est ignorée (séquence d'échappement ou caractère UTF-8
/// entiers, pour ne pas laisser d'octets orphelins).
/// Hors préfixe, tout passe intact, y compris les séquences d'échappement (flèches, souris SGR et X10…) et le contenu d'un collage
/// entre crochets (<c>ESC[200~ … ESC[201~</c>) où un 0x02 n'est jamais un préfixe. Classe pure : l'état est conservé entre deux appels.
/// </summary>
public sealed class PrefixParser
{
    public const byte Prefix = 0x02;
    private const byte Escape = 0x1B;

    private enum State
    {
        Normal, Esc, Csi, Ss3,
        Paste, PasteEsc, PasteCsi,
        Pending, PendingEsc, PendingCsi, PendingSs3, PendingUtf8
    }

    private State _state = State.Normal;
    private string _params = "";
    private int _skip;

    /// <summary>Analyse un bloc d'entrée ; les événements sont dans l'ordre, les octets transmis regroupés.</summary>
    public IReadOnlyList<PrefixEvent> Feed(ReadOnlySpan<byte> input)
    {
        var events = new List<PrefixEvent>();
        var forward = new List<byte>();

        void Flush()
        {
            if (forward.Count == 0) return;
            events.Add(new PrefixEvent(PrefixEventKind.Forward, [.. forward]));
            forward.Clear();
        }

        foreach (var b in input)
        {
            switch (_state)
            {
                case State.Normal:
                    Normal(b);
                    break;
                case State.Esc:
                    forward.Add(b);
                    if (b == '[') (_state, _params) = (State.Csi, "");
                    else if (b == 'O') _state = State.Ss3;
                    else if (b != Escape) _state = State.Normal;
                    break;
                case State.Ss3:
                    forward.Add(b);
                    _state = State.Normal;
                    break;
                case State.Csi:
                    if (b < 0x20 && b != Escape)
                    {
                        _state = State.Normal; // séquence interrompue : on reprend l'analyse normale
                        Normal(b);
                        break;
                    }
                    forward.Add(b);
                    if (b == Escape) _state = State.Esc;
                    else if (b is >= 0x20 and <= 0x3F) _params += (char)b;
                    else _state = _params == "200" && b == '~' ? State.Paste : State.Normal;
                    break;
                case State.Paste:
                    forward.Add(b);
                    if (b == Escape) _state = State.PasteEsc;
                    break;
                case State.PasteEsc:
                    forward.Add(b);
                    if (b == '[') (_state, _params) = (State.PasteCsi, "");
                    else if (b != Escape) _state = State.Paste;
                    break;
                case State.PasteCsi:
                    forward.Add(b);
                    if (b == Escape) _state = State.PasteEsc;
                    else if (b is >= 0x20 and <= 0x3F) _params += (char)b;
                    else _state = _params == "201" && b == '~' ? State.Normal : State.Paste;
                    break;
                case State.Pending:
                    Pending(b);
                    break;
                case State.PendingEsc:
                    if (b == '[') (_state, _params) = (State.PendingCsi, "");
                    else if (b == 'O') _state = State.PendingSs3;
                    else if (b != Escape) _state = State.Normal; // Alt+touche : ignorée
                    break;
                case State.PendingCsi:
                    if (b is >= 0x40 and <= 0x7E || b < 0x20) _state = State.Normal; // fin de la séquence ignorée
                    break;
                case State.PendingSs3:
                    _state = State.Normal;
                    break;
                case State.PendingUtf8:
                    if (--_skip <= 0) _state = State.Normal;
                    break;
            }
        }
        // Un Échap seul (touche Échap) n'est suivi de rien dans le même bloc : sans cette remise à zéro, le prochain octet serait pris pour
        // la suite d'une séquence et le préfixe suivant serait perdu. Une séquence coupée juste après son ESC est un cas bien plus rare.
        if (_state is State.Esc or State.PendingEsc) _state = State.Normal;
        Flush();
        return events;

        void Normal(byte b)
        {
            if (b == Prefix)
            {
                _state = State.Pending;
                return;
            }
            forward.Add(b);
            if (b == Escape) _state = State.Esc;
        }

        void Pending(byte b)
        {
            switch (b)
            {
                case (byte)'d' or (byte)'0' or (byte)'n' or (byte)'p':
                    Flush();
                    events.Add(new PrefixEvent(PrefixEventKind.Command, [], (char)b));
                    _state = State.Normal;
                    break;
                case Prefix:
                    forward.Add(Prefix);
                    _state = State.Normal;
                    break;
                case Escape:
                    _state = State.PendingEsc;
                    break;
                case >= 0xC0: // début d'un caractère UTF-8 : ses octets de continuation sont ignorés avec lui
                    _skip = b >= 0xF0 ? 3 : b >= 0xE0 ? 2 : 1;
                    _state = State.PendingUtf8;
                    break;
                default:
                    _state = State.Normal;
                    break;
            }
        }
    }
}
