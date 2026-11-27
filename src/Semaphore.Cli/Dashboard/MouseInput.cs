namespace Semaphore.Cli.Dashboard;

public enum MouseKind
{
    Press,
    Release,
    WheelUp,
    WheelDown
}

/// <summary>Événement souris (coordonnées d'écran à partir de 1).</summary>
public readonly record struct MouseEvent(MouseKind Kind, int X, int Y);

/// <summary>Décodage du suivi souris xterm en mode SGR (<c>ESC [ &lt; b ; x ; y M</c> / <c>m</c>).</summary>
public static class MouseDecoder
{
    /// <summary>Active le suivi des clics et de la molette (<c>?1000</c>) au format SGR (<c>?1006</c>).</summary>
    public const string Enable = "\u001b[?1000h\u001b[?1006h";

    public const string Disable = "\u001b[?1000l\u001b[?1006l";

    /// <summary>Décode une séquence complète. Seuls le bouton gauche (appui, relâchement) et la molette sont retenus.</summary>
    public static bool TryParse(string sequence, out MouseEvent mouse)
    {
        mouse = default;
        if (sequence.Length < 9 || !sequence.StartsWith("\u001b[<", StringComparison.Ordinal)) return false;
        var final = sequence[^1];
        if (final is not ('M' or 'm')) return false;

        var parts = sequence[3..^1].Split(';');
        if (parts.Length != 3
            || !int.TryParse(parts[0], out var code) || !int.TryParse(parts[1], out var x) || !int.TryParse(parts[2], out var y)
            || x < 1 || y < 1)
            return false;

        if ((code & 64) != 0) // molette : 64 = vers le haut, 65 = vers le bas
        {
            if (final != 'M') return false;
            mouse = new MouseEvent((code & 3) == 0 ? MouseKind.WheelUp : MouseKind.WheelDown, x, y);
            return (code & 3) <= 1;
        }
        if ((code & 32) != 0 || (code & 3) != 0) return false; // mouvement, ou autre bouton que le gauche

        mouse = new MouseEvent(final == 'M' ? MouseKind.Press : MouseKind.Release, x, y);
        return true;
    }
}

/// <summary>Une touche ou un événement souris lu sur l'entrée du terminal.</summary>
public readonly record struct InputEvent(ConsoleKeyInfo? Key, MouseEvent? Mouse);

/// <summary>
/// Lit l'entrée du terminal en distinguant les touches des séquences souris : un Échap seul reste un Échap, les flèches et
/// les autres touches ne sont pas touchées, une séquence souris est assemblée puis décodée.
/// </summary>
public sealed class InputAssembler
{
    private const int MaxSequence = 40;

    private readonly Func<bool> _available;
    private readonly Func<ConsoleKeyInfo> _read;
    private readonly Action<TimeSpan> _sleep;

    /// <param name="sleep">Courte attente (quelques ms) pour laisser arriver la suite d'une séquence après un Échap.</param>
    public InputAssembler(Func<bool> available, Func<ConsoleKeyInfo> read, Action<TimeSpan>? sleep = null)
    {
        _available = available;
        _read = read;
        _sleep = sleep ?? Thread.Sleep;
    }

    /// <summary>Lit un événement (à n'appeler que si une touche est disponible). Renvoie null pour une séquence inconnue ignorée.</summary>
    public InputEvent? Read()
    {
        var first = Normalize(_read());
        if (first.KeyChar != '\u001b') return new InputEvent(first, null);

        // Une séquence arrive d'un bloc : si rien ne suit après un court instant, c'est la touche Échap.
        for (var i = 0; i < 5 && !_available(); i++) _sleep(TimeSpan.FromMilliseconds(4));
        if (!_available()) return new InputEvent(first, null);

        var sequence = "\u001b";
        while (_available() && sequence.Length < MaxSequence)
        {
            var c = _read().KeyChar;
            sequence += c;
            if (sequence.Length == 2)
            {
                if (c is '[' or 'O') continue; // CSI ou SS3
                break; // Alt+touche ou autre : pas une séquence connue
            }
            if (sequence[1] == 'O') break; // SS3 : un seul caractère final
            if (c is >= '@' and <= '~') break; // CSI : l'octet final (M/m pour la souris, A-D, ~…) termine la séquence, rien ne colle à la touche suivante
        }
        if (MouseDecoder.TryParse(sequence, out var mouse)) return new InputEvent(null, mouse);
        return KeySequence.TryDecode(sequence, out var key) ? new InputEvent(key, null) : null;
    }

    // Entrée en « VT input » (console Windows) : Entrée, Tab, Retour arrière et Échap arrivent comme des caractères, sans toujours porter leur ConsoleKey.
    private static ConsoleKeyInfo Normalize(ConsoleKeyInfo key)
    {
        var named = key.KeyChar switch
        {
            '\r' => ConsoleKey.Enter,
            '\t' => ConsoleKey.Tab,
            '\b' or '\u007f' => ConsoleKey.Backspace,
            '\u001b' => ConsoleKey.Escape,
            _ => key.Key
        };
        return named == key.Key
            ? key
            : new ConsoleKeyInfo(key.KeyChar, named, key.Modifiers.HasFlag(ConsoleModifiers.Shift), key.Modifiers.HasFlag(ConsoleModifiers.Alt), key.Modifiers.HasFlag(ConsoleModifiers.Control));
    }
}

/// <summary>
/// Traduit les séquences VT des touches de navigation (reçues telles quelles quand l'entrée console est en VT input) en <see cref="ConsoleKeyInfo"/> : flèches,
/// Home/End (<c>H</c>/<c>F</c>, <c>1~</c>/<c>4~</c>, <c>7~</c>/<c>8~</c>), PageUp/PageDown, Inser/Suppr, F1 à F12, Maj+Tab ; les modificateurs sont le second paramètre
/// (<c>;2</c> Maj, <c>;3</c> Alt, <c>;5</c> Ctrl, additionnés).
/// </summary>
public static class KeySequence
{
    public static bool TryDecode(string sequence, out ConsoleKeyInfo key)
    {
        key = default;
        if (sequence.Length < 3 || sequence[0] != '\u001b') return false;
        var final = sequence[^1];

        if (sequence[1] == 'O') // SS3 : ESC O A, ESC O H, ESC O P (F1)…
        {
            if (sequence.Length != 3 || LetterKey(final) is not { } ss3) return false;
            key = new ConsoleKeyInfo('\0', ss3, false, false, false);
            return true;
        }
        if (sequence[1] != '[') return false;

        var parameters = sequence[2..^1];
        if (parameters.Any(c => c is not (>= '0' and <= '9') and not ';')) return false; // « ? », « < » : pas une touche (souris, réponses du terminal)
        var parts = parameters.Split(';');
        if (parts.Length > 2) return false;
        var number = parts[0].Length > 0 && int.TryParse(parts[0], out var n) ? n : 1;
        var modifier = parts.Length > 1 && parts[1].Length > 0 && int.TryParse(parts[1], out var m) ? m : 1;
        var mask = Math.Max(0, modifier - 1); // 1 Maj, 2 Alt, 4 Ctrl

        var shift = (mask & 1) != 0;
        ConsoleKey? named;
        if (final == '~') named = TildeKey(number);
        else if (final == 'Z') (named, shift) = (ConsoleKey.Tab, true); // Maj+Tab
        else named = LetterKey(final);
        if (named is not { } consoleKey) return false;

        key = new ConsoleKeyInfo('\0', consoleKey, shift, (mask & 2) != 0, (mask & 4) != 0);
        return true;
    }

    private static ConsoleKey? LetterKey(char final) => final switch
    {
        'A' => ConsoleKey.UpArrow,
        'B' => ConsoleKey.DownArrow,
        'C' => ConsoleKey.RightArrow,
        'D' => ConsoleKey.LeftArrow,
        'H' => ConsoleKey.Home,
        'F' => ConsoleKey.End,
        'P' => ConsoleKey.F1,
        'Q' => ConsoleKey.F2,
        'R' => ConsoleKey.F3,
        'S' => ConsoleKey.F4,
        _ => null
    };

    private static ConsoleKey? TildeKey(int number) => number switch
    {
        1 or 7 => ConsoleKey.Home,
        2 => ConsoleKey.Insert,
        3 => ConsoleKey.Delete,
        4 or 8 => ConsoleKey.End,
        5 => ConsoleKey.PageUp,
        6 => ConsoleKey.PageDown,
        11 => ConsoleKey.F1,
        12 => ConsoleKey.F2,
        13 => ConsoleKey.F3,
        14 => ConsoleKey.F4,
        15 => ConsoleKey.F5,
        17 => ConsoleKey.F6,
        18 => ConsoleKey.F7,
        19 => ConsoleKey.F8,
        20 => ConsoleKey.F9,
        21 => ConsoleKey.F10,
        23 => ConsoleKey.F11,
        24 => ConsoleKey.F12,
        _ => null
    };
}

/// <summary>Règle de clic : un clic sur la ligne déjà sélectionnée l'ouvre (un double-clic = sélection puis ouverture).</summary>
public static class MouseClick
{
    public enum Outcome
    {
        Ignore,
        Select,
        Open
    }

    public static Outcome Decide(string? clickedId, string? selectedId) =>
        clickedId is null ? Outcome.Ignore : clickedId == selectedId ? Outcome.Open : Outcome.Select;
}
