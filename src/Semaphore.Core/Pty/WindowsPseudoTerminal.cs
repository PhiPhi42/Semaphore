using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Semaphore.Core.Pty;

/// <summary>
/// ConPTY (Windows 10 1809 et après) : deux tubes, <c>CreatePseudoConsole</c>, puis <c>CreateProcess</c> avec l'attribut
/// <c>PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE</c>. Le flux de sortie est de la VT (séquences d'échappement), comme sous Unix.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPseudoTerminal : IPseudoTerminal
{
    private readonly IntPtr _console;
    private readonly IntPtr _process;
    private readonly HandleStream _input;
    private readonly HandleStream _output;
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _consoleClosed;
    private int _disposed;

    private WindowsPseudoTerminal(IntPtr console, IntPtr process, int pid, SafeFileHandle inputWrite, SafeFileHandle outputRead)
    {
        _console = console;
        _process = process;
        Pid = pid;
        _input = new HandleStream(inputWrite, canRead: false, canWrite: true);
        _output = new HandleStream(outputRead, canRead: true, canWrite: false);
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
        try
        {
            if (!WindowsNative.CreatePipe(out inputRead, out inputWrite, IntPtr.Zero, 0)
                || !WindowsNative.CreatePipe(out outputRead, out outputWrite, IntPtr.Zero, 0))
                throw new IOException($"CreatePipe a échoué (erreur Win32 {Marshal.GetLastPInvokeError()}).");
            var hr = WindowsNative.CreatePseudoConsole(WindowsNative.ToCoord(info.Cols, info.Rows), inputRead, outputWrite, 0, out console);
            if (hr != 0) throw new IOException($"CreatePseudoConsole a échoué (HRESULT 0x{hr:X8}) : Windows 10 1809 ou plus récent requis.");

            var size = IntPtr.Zero;
            WindowsNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size); // échoue volontairement : donne la taille
            attributeList = Marshal.AllocHGlobal(size);
            if (!WindowsNative.InitializeProcThreadAttributeList(attributeList, 1, 0, ref size)
                || !WindowsNative.UpdateProcThreadAttribute(attributeList, 0, WindowsNative.ProcThreadAttributePseudoConsole, console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new IOException($"Préparation des attributs de processus impossible (erreur Win32 {Marshal.GetLastPInvokeError()}).");

            var startup = new WindowsNative.StartupInfoEx
            {
                StartupInfo = new WindowsNative.StartupInfo { Size = Marshal.SizeOf<WindowsNative.StartupInfoEx>() },
                AttributeList = attributeList
            };
            envBlock = Marshal.StringToHGlobalUni(WindowsCommandLine.EnvironmentBlock(env));
            if (!WindowsNative.CreateProcessW(application, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                    WindowsNative.ExtendedStartupInfoPresent | WindowsNative.CreateUnicodeEnvironment, envBlock, info.WorkingDirectory, ref startup, out var process))
                throw new IOException($"CreateProcess a échoué (erreur Win32 {Marshal.GetLastPInvokeError()}).");
            WindowsNative.CloseHandle(process.Thread);

            // Les extrémités confiées à la console pseudo ne servent plus de ce côté-ci.
            inputRead.Dispose();
            outputWrite.Dispose();
            var terminal = new WindowsPseudoTerminal(console, process.Process, process.ProcessId, inputWrite, outputRead);
            console = IntPtr.Zero; // propriété du terminal désormais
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
            inputRead?.Dispose();
            inputWrite?.Dispose();
            outputRead?.Dispose();
            outputWrite?.Dispose();
        }
    }

    public void Resize(int cols, int rows)
    {
        if (_disposed != 0 || _consoleClosed != 0) throw new ObjectDisposedException(nameof(WindowsPseudoTerminal));
        var hr = WindowsNative.ResizePseudoConsole(_console, WindowsNative.ToCoord(Math.Clamp(cols, 1, 1000), Math.Clamp(rows, 1, 1000)));
        if (hr != 0) throw new IOException($"ResizePseudoConsole a échoué (HRESULT 0x{hr:X8}).");
    }

    public void Kill()
    {
        if (HasExited) return;
        WindowsNative.TerminateProcess(_process, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Kill();
        CloseConsole();
        _input.Dispose();
        _output.Dispose(); // la poignée n'est libérée qu'après la lecture en cours
    }

    private void WaitLoop()
    {
        WindowsNative.WaitForSingleObject(_process, WindowsNative.Infinite);
        _exit.TrySetResult(WindowsNative.GetExitCodeProcess(_process, out var code) ? unchecked((int)code) : -1);
        WindowsNative.CloseHandle(_process);
        // Ferme la console pseudo : le tube de sortie se termine une fois le reste lu. À faire hors du lecteur, car la fermeture
        // peut attendre que la sortie soit vidée (anciennes versions de Windows).
        CloseConsole();
    }

    private void CloseConsole()
    {
        if (Interlocked.Exchange(ref _consoleClosed, 1) == 0) WindowsNative.ClosePseudoConsole(_console);
    }
}
