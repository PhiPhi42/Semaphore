namespace Semaphore.Core.Pty;

/// <summary>Programme à lancer dans un pseudo-terminal.</summary>
/// <param name="Command">Commande et arguments (un argument = un élément, sans shell).</param>
/// <param name="WorkingDirectory">Dossier de travail du processus.</param>
/// <param name="Environment">Environnement complet du processus ; sans valeur, celui du processus courant.</param>
/// <param name="Cols">Largeur initiale, en colonnes.</param>
/// <param name="Rows">Hauteur initiale, en lignes.</param>
public sealed record PtyStartInfo(
    IReadOnlyList<string> Command,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string>? Environment = null,
    int Cols = 120,
    int Rows = 30);

/// <summary>
/// Pseudo-terminal avec son processus enfant : ConPTY sous Windows, pty Unix ailleurs. L'enfant y voit un terminal
/// (taille, mode brut, séquences d'échappement) ; l'appelant lit sa sortie et écrit son entrée.
/// </summary>
public interface IPseudoTerminal : IDisposable
{
    /// <summary>Pid réel de l'enfant.</summary>
    int Pid { get; }

    /// <summary>Sortie de l'enfant (octets bruts du terminal). La lecture rend 0 quand le terminal est fermé.</summary>
    Stream Output { get; }

    /// <summary>Entrée de l'enfant (touches, octets bruts).</summary>
    Stream Input { get; }

    bool HasExited { get; }

    /// <summary>Se termine avec le code de sortie de l'enfant (Unix : 128 + signal s'il a été tué).</summary>
    Task<int> WaitForExitAsync();

    /// <summary>Change la taille du terminal ; l'enfant en est averti (SIGWINCH, ResizePseudoConsole).</summary>
    void Resize(int cols, int rows);

    /// <summary>Arrête l'enfant (Unix : SIGHUP au groupe puis SIGKILL après un court délai ; Windows : TerminateProcess). Sans effet s'il est terminé.</summary>
    void Kill();
}

public static class PseudoTerminal
{
    /// <summary>Lance la commande dans un nouveau pseudo-terminal.</summary>
    /// <exception cref="SemException">Commande ou dossier introuvable, ou échec du lancement.</exception>
    public static IPseudoTerminal Start(PtyStartInfo info)
    {
        if (info.Command.Count == 0 || string.IsNullOrWhiteSpace(info.Command[0])) throw new SemException("Aucune commande à lancer.");
        if (!Directory.Exists(info.WorkingDirectory)) throw new SemException($"Dossier introuvable : {info.WorkingDirectory}");
        info = info with { Cols = Math.Clamp(info.Cols, 1, 1000), Rows = Math.Clamp(info.Rows, 1, 1000) };
        try
        {
            return OperatingSystem.IsWindows() ? WindowsPseudoTerminal.Start(info) : UnixPseudoTerminal.Start(info);
        }
        catch (Exception ex) when (ex is not SemException and not OutOfMemoryException)
        {
            throw new SemException($"Impossible de lancer « {info.Command[0]} » : {ex.Message}", ex);
        }
    }
}
