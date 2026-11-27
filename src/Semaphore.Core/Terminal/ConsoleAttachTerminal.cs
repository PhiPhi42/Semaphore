using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Semaphore.Core.Pty;

namespace Semaphore.Core.Terminal;

/// <summary>
/// Le terminal réel de l'utilisateur pour l'attache. Unix : mode brut par <c>tcgetattr</c>/<c>cfmakeraw</c>/<c>tcsetattr</c> (la structure
/// termios, différente entre macOS et Linux, est traitée comme un bloc opaque ; un <c>stty</c> lancé par <c>Process</c> verrait son effet
/// écrasé par la gestion du terminal de .NET à la fin du processus fils), lecture par <c>poll</c> pour pouvoir s'arrêter sans voler la touche
/// suivante, redimensionnement par SIGWINCH. Windows : <c>SetConsoleMode</c> (entrée VT sans ligne, écho ni touches interprétées ; sortie VT),
/// lecture par <c>ReadConsole</c> après attente, redimensionnement par sondage toutes les 250 ms.
/// </summary>
public sealed class ConsoleAttachTerminal : IAttachTerminal
{
    private readonly Stream _output = Console.OpenStandardOutput();

    private bool _alternateScreen;

    internal const string EnterAlternateScreenSequence = "\u001b[?1049h";

    /// <summary>Sortie définitive de sem : écran du shell rétabli, et entrée en win32-input-mode coupée (sinon le shell reçoit des touches illisibles).</summary>
    internal const string LeaveAlternateScreenSequence = "\u001b[?1049l" + AttachClient.Win32InputOff;

    /// <summary>Remise en état à la réception de SIGTERM ou d'une exception non gérée : marge de défilement pleine, win32-input-mode coupé.</summary>
    internal const string EmergencySequence = "\u001b[r" + AttachClient.MouseOff + AttachClient.Win32InputOff;

    public bool AlternateScreen
    {
        get => _alternateScreen;
        set
        {
            if (value == _alternateScreen) return;
            _alternateScreen = value;
            Write(System.Text.Encoding.UTF8.GetBytes(value ? EnterAlternateScreenSequence : LeaveAlternateScreenSequence));
        }
    }

    public IDisposable EnterRawMode()
    {
        var raw = OperatingSystem.IsWindows() ? WindowsConsole.EnterRaw() : UnixTerminal.EnterRaw();

        // Tué par SIGTERM (kill, fermeture de session) ou par une exception non gérée : le terminal du shell ne doit pas rester en mode brut, en écran
        // alternatif ni avec la marge de défilement du panneau d'attache. La remise en état est idempotente ; l'action par défaut (terminer) a lieu ensuite.
        void Restore()
        {
            try
            {
                Write(System.Text.Encoding.UTF8.GetBytes(EmergencySequence));
                AlternateScreen = false;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // la sortie est déjà fermée
            }
            raw.Dispose();
        }

        UnhandledExceptionEventHandler crash = (_, _) => Restore();
        AppDomain.CurrentDomain.UnhandledException += crash;
        var termination = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => Restore());
        return new RawModeScope(raw, termination, () => AppDomain.CurrentDomain.UnhandledException -= crash);
    }

    private sealed class RawModeScope(IDisposable raw, IDisposable? signal, Action unsubscribe) : IDisposable
    {
        public void Dispose()
        {
            unsubscribe();
            signal?.Dispose();
            raw.Dispose();
        }
    }

    public int Read(byte[] buffer, CancellationToken cancellation) =>
        OperatingSystem.IsWindows() ? WindowsConsole.Read(buffer, cancellation) : UnixTerminal.Read(buffer, cancellation);

    public void Write(ReadOnlySpan<byte> data)
    {
        _output.Write(data);
        _output.Flush();
    }

    public (int Cols, int Rows) Size => OperatingSystem.IsWindows() ? WindowsConsole.Size() : UnixTerminal.Size();

    public IDisposable WatchResize(Action changed) =>
        OperatingSystem.IsWindows() ? new PollingResizeWatcher(this, changed) : UnixTerminal.WatchResize(changed);
}

/// <summary>Sondage de la taille (Windows n'a pas de signal de redimensionnement pour une application console).</summary>
internal sealed class PollingResizeWatcher : IDisposable
{
    private readonly IAttachTerminal _terminal;
    private readonly Timer _timer;
    private (int, int) _last;

    internal PollingResizeWatcher(IAttachTerminal terminal, Action changed, TimeSpan? period = null)
    {
        _terminal = terminal;
        _last = terminal.Size;
        var every = period ?? TimeSpan.FromMilliseconds(250);
        _timer = new Timer(_ =>
        {
            var size = _terminal.Size;
            if (size == _last) return;
            _last = size;
            changed();
        }, null, every, every);
    }

    public void Dispose() => _timer.Dispose();
}

[UnsupportedOSPlatform("windows")]
internal static class UnixTerminal
{
    internal static IDisposable EnterRaw()
    {
        var saved = Marshal.AllocHGlobal(Libc.TermiosBufferSize);
        var raw = Marshal.AllocHGlobal(Libc.TermiosBufferSize);
        try
        {
            var zeros = new byte[Libc.TermiosBufferSize];
            Marshal.Copy(zeros, 0, saved, zeros.Length);
            if (Libc.tcgetattr(0, saved) != 0)
                throw new SemException("L'attache à une session demande un terminal interactif (l'entrée n'en est pas un).");
            var bytes = new byte[Libc.TermiosBufferSize];
            Marshal.Copy(saved, bytes, 0, bytes.Length);
            Marshal.Copy(bytes, 0, raw, bytes.Length);
            Libc.cfmakeraw(raw);
            if (Libc.tcsetattr(0, Libc.Tcsanow, raw) != 0)
                throw new SemException($"Impossible de passer le terminal en mode brut (errno {Marshal.GetLastPInvokeError()}).");
            return new Restore(saved);
        }
        catch
        {
            Marshal.FreeHGlobal(saved);
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(raw);
        }
    }

    private sealed class Restore : IDisposable
    {
        private IntPtr _saved;

        internal Restore(IntPtr saved) => _saved = saved;

        public void Dispose()
        {
            var saved = Interlocked.Exchange(ref _saved, IntPtr.Zero);
            if (saved == IntPtr.Zero) return;
            Libc.tcsetattr(0, Libc.Tcsanow, saved);
            Marshal.FreeHGlobal(saved);
        }
    }

    internal static int Read(byte[] buffer, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return 0;
        var fds = new Libc.PollFd { Fd = 0, Events = Libc.PollIn };
        var ready = Libc.poll(ref fds, 1, 100); // attente courte : la lecture reste interruptible
        if (ready == 0) return 0;
        if (ready < 0) return IsRetry(Marshal.GetLastPInvokeError()) ? 0 : -1;
        var read = Libc.read(0, buffer, (nuint)buffer.Length);
        if (read > 0) return (int)read;
        if (read < 0 && IsRetry(Marshal.GetLastPInvokeError())) return 0;
        return -1; // fin de fichier ou erreur : l'entrée est fermée
    }

    private static bool IsRetry(int errno) => errno is 4 or 11 or 35; // EINTR, EAGAIN (Linux), EAGAIN (macOS)

    internal static (int Cols, int Rows) Size() =>
        Libc.GetWindowSize(1) ?? Libc.GetWindowSize(0) ?? (Math.Max(1, Console.WindowWidth), Math.Max(1, Console.WindowHeight));

    internal static IDisposable WatchResize(Action changed) =>
        PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ => changed());
}

[SupportedOSPlatform("windows")]
internal static class WindowsConsole
{
    private const int StdInput = -10;
    private const int StdOutput = -11;
    private const uint ProcessedInput = 0x1, LineInput = 0x2, EchoInput = 0x4, QuickEdit = 0x40, ExtendedFlags = 0x80, VirtualTerminalInput = 0x200;
    private const uint ProcessedOutput = 0x1, VirtualTerminalProcessing = 0x4, DisableNewlineAutoReturn = 0x8;
    private const ushort KeyEvent = 1;
    private static readonly Encoder Utf8 = Encoding.UTF8.GetEncoder();

    [StructLayout(LayoutKind.Sequential)]
    private struct InputRecord
    {
        public ushort EventType;
        public ushort Padding;
        public int KeyDown;
        public ushort Repeat;
        public ushort VirtualKey;
        public ushort ScanCode;
        public ushort Char;
        public uint Control;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(IntPtr handle, uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekConsoleInputW(IntPtr handle, [Out] InputRecord[] records, uint length, out uint read);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadConsoleInputW(IntPtr handle, [Out] InputRecord[] records, uint length, out uint read);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadConsoleW(IntPtr handle, [Out] char[] buffer, uint length, out uint read, IntPtr inputControl);

    /// <summary>Mode d'entrée de la console, ou null si l'entrée n'est pas une console (redirigée).</summary>
    internal static uint? GetInputMode() => GetConsoleMode(GetStdHandle(StdInput), out var mode) ? mode : null;

    internal static bool SetInputMode(uint mode) => SetConsoleMode(GetStdHandle(StdInput), mode);

    internal static IDisposable EnterRaw()
    {
        var input = GetStdHandle(StdInput);
        var output = GetStdHandle(StdOutput);
        if (!GetConsoleMode(input, out var inputMode) || !GetConsoleMode(output, out var outputMode))
            throw new SemException("L'attache à une session demande une console interactive (l'entrée ou la sortie est redirigée).");

        var restore = new Restore(input, output, inputMode, outputMode);
        try
        {
            // Entrée : séquences VT (flèches, souris…), ni ligne, ni écho, ni Ctrl+C interprété (ils vont à la session).
            var rawInput = (inputMode | VirtualTerminalInput | ExtendedFlags) & ~(LineInput | EchoInput | ProcessedInput | QuickEdit);
            if (!SetConsoleMode(input, rawInput))
                throw new SemException($"Impossible de passer la console en mode brut (erreur Win32 {Marshal.GetLastPInvokeError()}).");
            var rawOutput = outputMode | ProcessedOutput | VirtualTerminalProcessing | DisableNewlineAutoReturn;
            if (!SetConsoleMode(output, rawOutput) && !SetConsoleMode(output, outputMode | ProcessedOutput | VirtualTerminalProcessing))
                throw new SemException("Cette console ne gère pas les séquences d'échappement (Windows 10 ou plus récent requis).");
            return restore;
        }
        catch
        {
            restore.Dispose();
            throw;
        }
    }

    private sealed class Restore : IDisposable
    {
        private readonly IntPtr _input, _output;
        private readonly uint _inputMode, _outputMode;
        private int _done;

        internal Restore(IntPtr input, IntPtr output, uint inputMode, uint outputMode) =>
            (_input, _output, _inputMode, _outputMode) = (input, output, inputMode, outputMode);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            SetConsoleMode(_input, _inputMode);
            SetConsoleMode(_output, _outputMode);
        }
    }

    internal static int Read(byte[] buffer, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return 0;
        var input = GetStdHandle(StdInput);
        if (WaitForSingleObject(input, 100) != 0) return 0; // délai écoulé : on revérifie l'annulation

        // ReadConsole bloquerait sur une entrée qui ne produit aucun caractère (relâchement, focus, taille, touche modificatrice seule) :
        // on la consomme ici, en regardant d'abord la première entrée sans la retirer.
        var peek = new InputRecord[1];
        if (!PeekConsoleInputW(input, peek, 1, out var count) || count == 0) return 0;
        if (!TranslatesToText(peek[0]))
        {
            ReadConsoleInputW(input, peek, 1, out _); // ReadConsoleW n'est jamais appelé sur une entrée sans caractère : il bloquerait
            return 0;
        }

        var chars = new char[Math.Max(1, buffer.Length / 4)];
        if (!ReadConsoleW(input, chars, (uint)chars.Length, out var read, IntPtr.Zero)) return -1;
        if (read == 0) return 0;
        return Utf8.GetBytes(chars, 0, (int)read, buffer, 0, flush: false);
    }

    // Une touche enfoncée avec un caractère, ou une touche de navigation / de fonction que la console traduit en séquence VT. Tout le reste
    // (relâchement, souris, focus, taille, touches modificatrices, touches sans caractère ni séquence) est consommé par ReadConsoleInput.
    private static bool TranslatesToText(InputRecord record)
    {
        if (record.EventType != KeyEvent || record.KeyDown == 0) return false;
        if (record.Char != 0) return true;
        return record.VirtualKey is (>= 0x21 and <= 0x28) or 0x2D or 0x2E or (>= 0x70 and <= 0x7B); // PgUp…flèches, Inser, Suppr, F1…F12
    }

    internal static (int Cols, int Rows) Size() => (Math.Max(1, Console.WindowWidth), Math.Max(1, Console.WindowHeight));
}
