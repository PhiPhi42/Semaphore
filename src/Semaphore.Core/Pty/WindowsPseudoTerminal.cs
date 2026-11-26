using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Semaphore.Core.Pty;

/// <summary>
/// ConPTY (Windows 10 1809 et après) : deux tubes, <c>CreatePseudoConsole</c>, puis <c>CreateProcess</c> avec l'attribut
/// <c>PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE</c>. Le flux de sortie est de la VT (séquences d'échappement), comme sous Unix.
/// Détails qui comptent (tous rencontrés ailleurs, cf. microsoft/terminal et node-pty) :
/// <list type="bullet">
/// <item>l'enfant ne doit hériter d'aucun flux standard du parent (vstest, runner CI : sinon sa sortie part ailleurs et il tient leurs tubes
/// ouverts) : <c>STARTF_USESTDHANDLES</c> avec des poignées nulles et <c>bInheritHandles = false</c> ;</item>
/// <item>les extrémités des tubes confiées à ConPTY sont fermées côté parent dès la console créée ;</item>
/// <item>fin de l'enfant : <c>ClosePseudoConsole</c> après sa sortie, pendant que le lecteur vide le tube (sinon interblocage sur les anciens Windows) ;</item>
/// <item>un job object par session (<c>KILL_ON_JOB_CLOSE</c>) : <see cref="Kill"/> et <see cref="Dispose"/> tuent aussi les petits-enfants ;</item>
/// <item>la question de position du curseur (<c>ESC[6n</c>) que conhost pose au démarrage reçoit une réponse ici : sans émulateur de terminal
/// côté hôte, certaines versions de conhost retiennent toute la sortie de l'enfant tant qu'on n'y répond pas.</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPseudoTerminal : IPseudoTerminal
{
    // Un verrou pour tout ce qui utilise ou ferme une poignée (console pseudo, processus, job) : aucune n'est utilisée après sa fermeture.
    private readonly object _lifecycle = new();
    private readonly IntPtr _console;
    private IntPtr _process; // remis à zéro à la fermeture
    private IntPtr _job; // remis à zéro à la libération : jamais utilisé après CloseHandle
    private readonly HandleStream _input;
    private readonly Stream _output;
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _consoleClosed;
    private int _disposed;

    private WindowsPseudoTerminal(IntPtr console, IntPtr process, IntPtr job, int pid, SafeFileHandle inputWrite, SafeFileHandle outputRead)
    {
        _console = console;
        _process = process;
        _job = job;
        Pid = pid;
        _input = new HandleStream(inputWrite, canRead: false, canWrite: true);
        _output = new CursorQueryResponder(new HandleStream(outputRead, canRead: true, canWrite: false), Reply);
        new Thread(WaitLoop) { IsBackground = true, Name = $"conpty-wait-{pid}" }.Start();
    }

    public int Pid { get; }
    public Stream Output => _output;
    public Stream Input => _input;
    public bool HasExited => _exit.Task.IsCompleted;
    public Task<int> WaitForExitAsync() => _exit.Task;

    internal static WindowsPseudoTerminal Start(PtyStartInfo info)
    {
        var env = PtyCommand.EffectiveEnvironment(info);
        var exe = PtyCommand.ResolveExecutable(info.Command[0], env, info.WorkingDirectory);
        var (application, commandLine) = WindowsCommandLine.Build(exe, info.Command, Environment.GetEnvironmentVariable("ComSpec"));

        SafeFileHandle? inputRead = null, inputWrite = null, outputRead = null, outputWrite = null;
        var console = IntPtr.Zero;
        var attributeList = IntPtr.Zero;
        var envBlock = IntPtr.Zero;
        var job = IntPtr.Zero;
        try
        {
            if (!WindowsNative.CreatePipe(out inputRead, out inputWrite, IntPtr.Zero, 0)
                || !WindowsNative.CreatePipe(out outputRead, out outputWrite, IntPtr.Zero, 0))
                throw new IOException($"CreatePipe a échoué (erreur Win32 {Marshal.GetLastPInvokeError()}).");
            var hr = WindowsNative.CreatePseudoConsole(WindowsNative.ToCoord(info.Cols, info.Rows), inputRead, outputWrite, 0, out console);
            if (hr != 0) throw new IOException($"CreatePseudoConsole a échoué (HRESULT 0x{hr:X8}) : Windows 10 1809 ou plus récent requis.");
            // La console pseudo a ses propres copies : celles-ci ne servent plus de ce côté-ci (et garderaient le tube ouvert à la fin).
            inputRead.Dispose();
            outputWrite.Dispose();

            var size = IntPtr.Zero;
            WindowsNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size); // échoue volontairement : donne la taille
            attributeList = Marshal.AllocHGlobal(size);
            if (!WindowsNative.InitializeProcThreadAttributeList(attributeList, 1, 0, ref size)
                || !WindowsNative.UpdateProcThreadAttribute(attributeList, 0, WindowsNative.ProcThreadAttributePseudoConsole, console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new IOException($"Préparation des attributs de processus impossible (erreur Win32 {Marshal.GetLastPInvokeError()}).");

            // Poignées standard explicitement nulles : l'enfant prend celles de la console pseudo, jamais celles du parent.
            var startup = new WindowsNative.StartupInfoEx
            {
                StartupInfo = new WindowsNative.StartupInfo
                {
                    Size = Marshal.SizeOf<WindowsNative.StartupInfoEx>(),
                    Flags = WindowsNative.StartfUseStdHandles
                },
                AttributeList = attributeList
            };
            envBlock = Marshal.StringToHGlobalUni(WindowsCommandLine.EnvironmentBlock(env));
            // Suspendu : le processus entre dans son job avant d'avoir pu lancer le moindre petit-enfant.
            if (!WindowsNative.CreateProcessW(application, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                    WindowsNative.ExtendedStartupInfoPresent | WindowsNative.CreateUnicodeEnvironment | WindowsNative.CreateSuspended,
                    envBlock, info.WorkingDirectory, ref startup, out var process))
                throw new IOException($"CreateProcess a échoué (erreur Win32 {Marshal.GetLastPInvokeError()}).");

            job = WindowsNative.CreateKillOnCloseJob();
            if (job != IntPtr.Zero && !WindowsNative.AssignProcessToJobObject(job, process.Process))
            {
                WindowsNative.CloseHandle(job); // renfort seulement (déjà dans un job sans possibilité d'imbrication, par exemple)
                job = IntPtr.Zero;
            }
            if (WindowsNative.ResumeThread(process.Thread) == uint.MaxValue)
            {
                // Le processus resterait suspendu pour toujours : on l'arrête (avec son job) et on échoue.
                var error = Marshal.GetLastPInvokeError();
                if (job == IntPtr.Zero || !WindowsNative.TerminateJobObject(job, 1)) WindowsNative.TerminateProcess(process.Process, 1);
                WindowsNative.CloseHandle(process.Thread);
                WindowsNative.CloseHandle(process.Process);
                throw new IOException($"ResumeThread a échoué (erreur Win32 {error}) : le processus a été arrêté.");
            }
            WindowsNative.CloseHandle(process.Thread);

            var terminal = new WindowsPseudoTerminal(console, process.Process, job, process.ProcessId, inputWrite, outputRead);
            (console, job) = (IntPtr.Zero, IntPtr.Zero); // propriété du terminal désormais
            inputWrite = outputRead = null;
            return terminal;
        }
        finally
        {
            if (attributeList != IntPtr.Zero)
            {
                WindowsNative.DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }
            if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
            if (console != IntPtr.Zero) WindowsNative.ClosePseudoConsole(console);
            if (job != IntPtr.Zero) WindowsNative.CloseHandle(job);
            inputRead?.Dispose();
            inputWrite?.Dispose();
            outputRead?.Dispose();
            outputWrite?.Dispose();
        }
    }

    public void Resize(int cols, int rows)
    {
        lock (_lifecycle)
        {
            if (_disposed != 0 || _consoleClosed != 0) throw new ObjectDisposedException(nameof(WindowsPseudoTerminal));
            var hr = WindowsNative.ResizePseudoConsole(_console, WindowsNative.ToCoord(Math.Clamp(cols, 1, 1000), Math.Clamp(rows, 1, 1000)));
            if (hr != 0) throw new IOException($"ResizePseudoConsole a échoué (HRESULT 0x{hr:X8}).");
        }
    }

    /// <summary>Tue l'enfant et ses descendants (le job object les contient tous).</summary>
    public void Kill()
    {
        lock (_lifecycle)
        {
            if (_job != IntPtr.Zero && WindowsNative.TerminateJobObject(_job, 1)) return;
            if (_process != IntPtr.Zero && !HasExited) WindowsNative.TerminateProcess(_process, 1);
        }
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            Kill();
            CloseConsole();
            if (_job != IntPtr.Zero)
            {
                WindowsNative.CloseHandle(_job); // KILL_ON_JOB_CLOSE : plus rien ne survit à la session
                _job = IntPtr.Zero;
            }
        }
        _input.Dispose();
        _output.Dispose(); // la poignée n'est libérée qu'après la lecture en cours
    }

    private void Reply(byte[] data)
    {
        try
        {
            _input.Write(data);
            _input.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // le terminal se ferme
        }
    }

    private void WaitLoop()
    {
        WindowsNative.WaitForSingleObject(_process, WindowsNative.Infinite);
        _exit.TrySetResult(WindowsNative.GetExitCodeProcess(_process, out var code) ? unchecked((int)code) : -1);
        // Ferme la console pseudo : le tube de sortie se termine une fois le reste lu. À faire hors du lecteur, car la fermeture
        // peut attendre que la sortie soit vidée (anciennes versions de Windows).
        lock (_lifecycle)
        {
            CloseConsole();
            WindowsNative.CloseHandle(_process);
            _process = IntPtr.Zero;
        }
    }

    private void CloseConsole()
    {
        lock (_lifecycle)
        {
            if (_consoleClosed != 0) return;
            _consoleClosed = 1;
            WindowsNative.ClosePseudoConsole(_console);
        }
    }

    /// <summary>
    /// Répond à la demande de position du curseur (<c>ESC[6n</c>) que conhost émet au démarrage et la retire de la sortie (elle ne vient pas
    /// de l'enfant). Ne regarde que les premières lectures : ensuite, les demandes des programmes sont celles du vrai terminal.
    /// </summary>
    private sealed class CursorQueryResponder(Stream inner, Action<byte[]> reply) : Stream
    {
        private static readonly byte[] Query = [0x1B, (byte)'[', (byte)'6', (byte)'n'];
        private static readonly byte[] Answer = "\u001b[1;1R"u8.ToArray();
        private int _reads;

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (true)
            {
                var read = inner.Read(buffer, offset, count);
                if (read <= 0 || _reads >= 3) return read;
                _reads++;
                var span = buffer.AsSpan(offset, read);
                var at = span.IndexOf(Query);
                if (at < 0) return read;
                span[(at + Query.Length)..].CopyTo(span[at..]);
                read -= Query.Length;
                reply(Answer);
                if (read > 0) return read;
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
