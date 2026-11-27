namespace Semaphore.Core.Terminal;

/// <summary>
/// Entrée console Windows en « VT input » le temps d'un affichage (tableau de bord) : sans lui, <c>?1000h</c>/<c>?1006h</c> (suivi de la souris) n'ont aucun effet, les
/// clics arrivent en <c>MOUSE_EVENT</c> que <see cref="Console.ReadKey()"/> ignore. Avec lui, clics et molette arrivent en séquences SGR (<c>ESC[&lt;0;x;yM</c>) et les touches
/// de navigation en séquences VT, que l'assemblage de l'entrée du tableau de bord traduit. Le mode d'origine est restitué exactement à la sortie (les invites qui suivent
/// lisent le clavier normalement). Les lectures et écritures du mode sont des délégués : testable sans console.
/// </summary>
public sealed class VtInputMode(Func<uint?> read, Action<uint> write)
{
    public const uint ProcessedInput = 0x1, QuickEdit = 0x40, ExtendedFlags = 0x80, VirtualTerminalInput = 0x200;

    /// <summary>
    /// Mode voulu : VT input et ENABLE_EXTENDED_FLAGS (requis pour changer QUICK_EDIT) ; sans QUICK_EDIT (la sélection rapide capturerait les clics) ;
    /// le reste est gardé tel quel, notamment ENABLE_PROCESSED_INPUT : Ctrl+C reste une interruption.
    /// </summary>
    public static uint Compute(uint original) => (original | VirtualTerminalInput | ExtendedFlags) & ~QuickEdit;

    /// <summary>Le mode de l'entrée de la console courante sous Windows ; null ailleurs (macOS, Linux : rien ne change).</summary>
    public static VtInputMode? ForConsole() =>
        OperatingSystem.IsWindows() ? new VtInputMode(WindowsConsole.GetInputMode, WindowsConsole.SetInputMode) : null;

    /// <summary>Passe en VT input ; libérer le résultat restitue le mode d'origine, une seule fois. Sans mode lisible (entrée redirigée), rien n'est modifié.</summary>
    public IDisposable Enter()
    {
        var original = read();
        if (original is not { } before) return new Scope(null, write);
        var wanted = Compute(before);
        if (wanted != before) write(wanted);
        return new Scope(before, write);
    }

    private sealed class Scope(uint? original, Action<uint> write) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0 || original is not { } mode) return;
            write(mode);
        }
    }
}
