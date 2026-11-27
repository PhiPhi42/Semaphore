namespace Semaphore.Core.Terminal;

/// <summary>
/// Entrée console Windows en « VT input » le temps d'un affichage (tableau de bord) : sans lui, <c>?1000h</c>/<c>?1006h</c> (suivi de la souris) n'ont aucun effet, les
/// clics arrivent en <c>MOUSE_EVENT</c> que <see cref="Console.ReadKey()"/> ignore. Avec lui, clics et molette arrivent en séquences SGR (<c>ESC[&lt;0;x;yM</c>) et les touches
/// de navigation en séquences VT, que l'assemblage de l'entrée du tableau de bord traduit. Le mode d'origine est restitué exactement à la sortie (les invites qui suivent
/// lisent le clavier normalement). Les lectures et écritures du mode sont des délégués : testable sans console.
/// </summary>
public sealed class VtInputMode(Func<uint?> read, Func<uint, bool> write)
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

    /// <summary>
    /// Passe en VT input ; libérer le résultat restitue le mode d'origine, une seule fois. Sans mode lisible (entrée redirigée) ou si le changement échoue, rien n'est
    /// modifié ni restitué (<see cref="VtInputScope.Applied"/> est faux : la souris ne doit pas être activée, ses clics ne seraient pas lus).
    /// </summary>
    /// <param name="registered">Appelé avec la portée AVANT le changement de mode : une sortie anormale (Ctrl+C) qui survient aussitôt peut déjà restituer le mode.</param>
    public VtInputScope Enter(Action<VtInputScope>? registered = null)
    {
        var original = read();
        var scope = new VtInputScope(original, write);
        registered?.Invoke(scope);
        if (original is not { } before) return scope;
        var wanted = Compute(before);
        scope.Applied = wanted == before || write(wanted);
        return scope;
    }
}

/// <summary>Mode d'entrée modifié par <see cref="VtInputMode.Enter"/> ; libérer restitue le mode d'origine, une seule fois.</summary>
public sealed class VtInputScope(uint? original, Func<uint, bool> write) : IDisposable
{
    private int _done;

    /// <summary>Le mode VT input est en vigueur.</summary>
    public bool Applied { get; internal set; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _done, 1) != 0 || !Applied || original is not { } mode) return;
        write(mode);
    }
}
