using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Semaphore.Core.Processes;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Success => ExitCode == 0;
}

/// <summary>Abstraction des appels externes (tmux, claude, ps) pour pouvoir les simuler.</summary>
public interface IProcessRunner
{
    /// <summary>Exécute un programme et capture sa sortie. Les arguments ne passent jamais par un shell.</summary>
    ProcessResult Run(string fileName, IReadOnlyList<string> args, string? workingDirectory = null, TimeSpan? timeout = null);

    /// <summary>Exécute un programme en héritant du terminal courant (stdin/stdout/stderr) et attend sa fin.</summary>
    int RunInteractive(string fileName, IReadOnlyList<string> args, string? workingDirectory = null);
}

public sealed class ProcessRunner : IProcessRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? workingDirectory = null, TimeSpan? timeout = null)
    {
        var psi = Build(fileName, args, workingDirectory);
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;

        try
        {
            using var process = Process.Start(psi) ?? throw new SemException($"Impossible de lancer « {fileName} ».");
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout ?? DefaultTimeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new ProcessResult(124, "", $"« {fileName} » n'a pas répondu à temps.");
            }
            process.WaitForExit(); // vide les flux asynchrones
            return new ProcessResult(process.ExitCode, stdout.Result, stderr.Result);
        }
        catch (Win32Exception ex)
        {
            return new ProcessResult(127, "", $"Impossible de lancer « {fileName} » : {ex.Message}");
        }
    }

    public int RunInteractive(string fileName, IReadOnlyList<string> args, string? workingDirectory = null)
    {
        var psi = Build(fileName, args, workingDirectory);
        try
        {
            using var process = Process.Start(psi) ?? throw new SemException($"Impossible de lancer « {fileName} ».");
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Win32Exception ex)
        {
            throw new SemException($"Impossible de lancer « {fileName} » : {ex.Message}", ex);
        }
    }

    private static ProcessStartInfo Build(string fileName, IReadOnlyList<string> args, string? workingDirectory)
    {
        var psi = new ProcessStartInfo(fileName) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (!string.IsNullOrEmpty(workingDirectory)) psi.WorkingDirectory = workingDirectory;
        return psi;
    }
}
