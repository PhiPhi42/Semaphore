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
        var first = _read();
        if (first.KeyChar != '\u001b') return new InputEvent(first, null);

        // Une séquence arrive d'un bloc : si rien ne suit après un court instant, c'est la touche Échap.
        for (var i = 0; i < 5 && !_available(); i++) _sleep(TimeSpan.FromMilliseconds(4));
        if (!_available()) return new InputEvent(first, null);

        var sequence = "\u001b";
        while (_available() && sequence.Length < MaxSequence)
        {
            var c = _read().KeyChar;
            sequence += c;
            if (sequence.Length >= 3 && sequence.StartsWith("\u001b[<", StringComparison.Ordinal))
            {
                if (c is 'M' or 'm') break; // fin d'une séquence souris
            }
            else if (sequence.Length >= 2 && sequence[1] != '[' && sequence[1] != 'O')
            {
                break; // pas une séquence CSI/SS3 : Alt+touche ou autre
            }
            else if (sequence.Length >= 3 && char.IsLetter(c) && sequence[1] is '[' or 'O')
            {
                break; // autre séquence CSI/SS3 terminée (touche de fonction non reconnue)
            }
        }
        return MouseDecoder.TryParse(sequence, out var mouse) ? new InputEvent(null, mouse) : null;
    }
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
