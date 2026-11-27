namespace Semaphore.Core.Terminal;

public enum PrefixEventKind
{
    /// <summary>Octets à transmettre tels quels à la session.</summary>
    Forward,

    /// <summary>Commande de préfixe (<c>d</c>, <c>0</c> à <c>9</c>, <c>n</c>, <c>p</c>, <c>s</c>, <c>u</c>) : rien n'est transmis à la session.</summary>
    Command
}

public readonly record struct PrefixEvent(PrefixEventKind Kind, byte[] Data, char Command = '\0');

/// <summary>
/// Analyse l'entrée du terminal pendant une attache : <c>Ctrl+b</c> (0x02) est le préfixe, comme sous tmux. Suivi d'une commande
/// (<c>d</c> détache, <c>0</c> tableau de bord, <c>1</c> à <c>9</c> session numéro N, <c>n</c>/<c>p</c> session suivante/précédente,
/// <c>s</c> masque ou affiche le panneau, <c>u</c> bascule son mode usage), il n'atteint pas la session ;
/// <c>Ctrl+b Ctrl+b</c> envoie un vrai Ctrl+b ; toute autre touche après le préfixe est ignorée (séquence d'échappement ou caractère UTF-8
/// entiers, pour ne pas laisser d'octets orphelins).
/// <para>
/// Les terminaux qui gèrent le protocole clavier kitty (CSI u) ou modifyOtherKeys, que Claude Code peut activer (iTerm2, Windows Terminal…),
/// n'envoient plus 0x02 : Ctrl+b arrive en <c>ESC[98;5u</c> (éventuellement <c>ESC[98;5:1u</c>, avec type d'événement) ou <c>ESC[27;5;98~</c>.
/// Ces formes sont reconnues comme le préfixe, de même que d, 0, n et p sans modificateur sous la forme <c>ESC[100u</c>… après lui ; dans ces
/// protocoles, Ctrl+b Ctrl+b renvoie à la session la séquence encodée d'origine (la seconde). Les relâchements de touche (type d'événement 3)
/// de la touche préfixe sont avalés.
/// </para>
/// <para>
/// Hors préfixe, tout passe intact, y compris les autres séquences d'échappement (flèches, souris SGR et X10…) et le contenu d'un collage entre
/// crochets (<c>ESC[200~ … ESC[201~</c>) où un 0x02 n'est jamais un préfixe. Une séquence CSI complète n'est transmise qu'une fois reconnue
/// (pour pouvoir la prendre pour le préfixe) ; coupée entre deux blocs, elle est transmise au fil de l'eau. Classe pure : l'état est conservé
/// entre deux appels.
/// </para>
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
    private readonly List<byte> _seq = []; // séquence d'échappement en cours, retenue jusqu'à sa fin
    private bool _passthrough;              // la séquence en cours a déjà été transmise en partie (coupée entre deux blocs)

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

        void FlushSequence()
        {
            forward.AddRange(_seq);
            _seq.Clear();
        }

        void StartEscape(byte b)
        {
            _seq.Clear();
            _seq.Add(b);
            _passthrough = false;
            _state = State.Esc;
        }

        void Normal(byte b)
        {
            if (b == Prefix) _state = State.Pending;
            else if (b == Escape) StartEscape(b);
            else forward.Add(b);
        }

        foreach (var b in input)
        {
            switch (_state)
            {
                case State.Normal:
                    Normal(b);
                    break;
                case State.Esc:
                    if (b == '[')
                    {
                        _seq.Add(b);
                        (_state, _params) = (State.Csi, "");
                    }
                    else if (b == Escape)
                    {
                        FlushSequence(); // l'ESC précédent était seul
                        StartEscape(b);
                    }
                    else
                    {
                        FlushSequence();
                        forward.Add(b);
                        _state = b == 'O' ? State.Ss3 : State.Normal;
                    }
                    break;
                case State.Ss3:
                    forward.Add(b);
                    _state = State.Normal;
                    break;
                case State.Csi:
                    if (b < 0x20 && b != Escape)
                    {
                        FlushSequence(); // séquence interrompue : on reprend l'analyse normale
                        _state = State.Normal;
                        Normal(b);
                    }
                    else if (b == Escape)
                    {
                        FlushSequence();
                        StartEscape(b);
                    }
                    else if (b is >= 0x20 and <= 0x3F)
                    {
                        _params += (char)b;
                        if (_passthrough) forward.Add(b);
                        else _seq.Add(b);
                    }
                    else
                    {
                        EndOfCsi(b);
                    }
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
                    if (b == '[')
                    {
                        _seq.Add(b);
                        (_state, _params) = (State.PendingCsi, "");
                    }
                    else if (b == 'O') _state = State.PendingSs3;
                    else if (b == Escape)
                    {
                        _seq.Clear();
                        _seq.Add(b);
                    }
                    else _state = State.Normal; // Alt+touche : ignorée
                    break;
                case State.PendingCsi:
                    if (b < 0x20)
                    {
                        _state = State.Normal; // interrompue : ignorée
                    }
                    else if (b is >= 0x20 and <= 0x3F)
                    {
                        _params += (char)b;
                        _seq.Add(b);
                    }
                    else
                    {
                        _seq.Add(b);
                        EndOfPendingCsi(b);
                    }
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
        if (_state == State.Esc)
        {
            FlushSequence();
            _state = State.Normal;
        }
        else if (_state == State.PendingEsc)
        {
            _seq.Clear();
            _state = State.Normal;
        }
        else if (_state == State.Csi && _seq.Count > 0)
        {
            // CSI coupée entre deux blocs : ce qu'on retient est transmis maintenant, la suite le sera au fil de l'eau (jamais prise pour le préfixe).
            FlushSequence();
            _passthrough = true;
        }
        Flush();
        return events;

        // Fin d'une séquence CSI hors préfixe : le préfixe encodé (CSI u, modifyOtherKeys) ou une séquence à transmettre.
        void EndOfCsi(byte final)
        {
            if (_passthrough)
            {
                forward.Add(final);
                _state = _params == "200" && final == '~' ? State.Paste : State.Normal;
                return;
            }
            _seq.Add(final);
            if (TryDecodeKey(_params, (char)final, out var key) && key.IsCtrlB)
            {
                _seq.Clear();
                // Le relâchement de la touche préfixe est avalé avec elle ; un appui (ou une répétition) ouvre le préfixe.
                _state = key.EventType == 3 ? State.Normal : State.Pending;
                return;
            }
            FlushSequence();
            _state = _params == "200" && final == '~' ? State.Paste : State.Normal;
        }

        // Fin d'une séquence CSI après le préfixe : touche encodée (commande, Ctrl+b répété) ou touche ignorée.
        void EndOfPendingCsi(byte final)
        {
            var sequence = _seq.ToArray();
            _seq.Clear();
            _state = State.Normal;
            if (!TryDecodeKey(_params, (char)final, out var key)) return; // autre séquence : ignorée en entier
            if (key.EventType == 3)
            {
                _state = State.Pending; // relâchement (de la touche préfixe, typiquement) : on attend toujours la commande
                return;
            }
            if (key.IsCtrlB)
            {
                Flush();
                events.Add(new PrefixEvent(PrefixEventKind.Forward, sequence)); // Ctrl+b Ctrl+b : la séquence encodée d'origine
                return;
            }
            if (key.Modifiers == 0 && CommandOf(key.Code) is { } command)
            {
                Flush();
                events.Add(new PrefixEvent(PrefixEventKind.Command, [], command));
            }
        }

        void Pending(byte b)
        {
            switch (b)
            {
                case (byte)'d' or (byte)'n' or (byte)'p' or (byte)'s' or (byte)'u' or (>= (byte)'0' and <= (byte)'9'):
                    Flush();
                    events.Add(new PrefixEvent(PrefixEventKind.Command, [], (char)b));
                    _state = State.Normal;
                    break;
                case Prefix:
                    forward.Add(Prefix);
                    _state = State.Normal;
                    break;
                case Escape:
                    _seq.Clear();
                    _seq.Add(b);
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

    private static char? CommandOf(int code) => code switch
    {
        'd' or 'n' or 'p' or 's' or 'u' or (>= '0' and <= '9') => (char)code,
        _ => null
    };

    private readonly record struct Key(int Code, int Modifiers, int EventType)
    {
        /// <summary>Ctrl seul (les verrous majuscules et numérique ne comptent pas).</summary>
        internal bool IsCtrlB => Code == 'b' && Modifiers == 4;
    }

    /// <summary>
    /// Touche encodée en CSI u (<c>code;modificateurs:événement[;texte]u</c>) ou modifyOtherKeys (<c>27;modificateurs;code~</c>). Le champ des
    /// modificateurs vaut 1 + masque (Maj 1, Alt 2, Ctrl 4, Super 8, Hyper 16, Méta 32, Verr. maj 64, Verr. num 128) ; on renvoie le masque sans les verrous.
    /// </summary>
    private static bool TryDecodeKey(string parameters, char final, out Key key)
    {
        key = default;
        var fields = parameters.Split(';');
        int code, modField = 1, eventType = 1;
        if (final == 'u')
        {
            if (!int.TryParse(fields[0].Split(':')[0], out code)) return false;
            if (fields.Length > 1 && fields[1].Length > 0)
            {
                var sub = fields[1].Split(':');
                if (!int.TryParse(sub[0], out modField)) return false;
                if (sub.Length > 1 && !int.TryParse(sub[1], out eventType)) return false;
            }
        }
        else if (final == '~' && fields.Length >= 3 && fields[0] == "27")
        {
            if (!int.TryParse(fields[1], out modField) || !int.TryParse(fields[2], out code)) return false;
        }
        else
        {
            return false;
        }
        if (modField < 1) return false;
        key = new Key(code, (modField - 1) & ~(64 | 128), eventType);
        return true;
    }
}
