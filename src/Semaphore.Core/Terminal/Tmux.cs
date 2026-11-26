namespace Semaphore.Core.Terminal;

using Semaphore.Core.Processes;

public sealed record TmuxPane(
    string Session, int WindowIndex, string WindowName, string PaneId, int PanePid,
    string? CurrentCommand = null, bool InMode = false)
{
    /// <summary>Cible de fenêtre au format tmux (<c>session:index</c>).</summary>
    public string WindowTarget => $"{Session}:{WindowIndex}";
}

public interface ITmux
{
    /// <summary>Vrai si le binaire tmux a été trouvé.</summary>
    bool IsAvailable { get; }

    /// <summary>Tous les panneaux de toutes les sessions (liste vide si aucun serveur tmux ne tourne).</summary>
    IReadOnlyList<TmuxPane> ListPanes();

    bool HasSession(string session);

    /// <summary>Crée une fenêtre (et la session si besoin) sans la sélectionner ; renvoie sa cible <c>session:index</c>.</summary>
    string CreateWindow(string session, string windowName, string workingDirectory, IReadOnlyList<string> command);

    /// <summary>
    /// Tape <paramref name="text"/> littéralement dans le panneau puis valide avec Entrée. Les caractères de contrôle sont retirés.
    /// Avec <paramref name="clearInputFirst"/>, vide d'abord la ligne de saisie (fin de ligne puis effacement jusqu'au début).
    /// </summary>
    void SendLine(string paneId, string text, bool clearInputFirst = false);

    /// <summary>Vrai si le processus courant tourne déjà dans un client tmux.</summary>
    bool InsideTmux { get; }

    /// <summary>Bascule le client tmux courant (si <see cref="InsideTmux"/>) ou s'attache à la fenêtre.</summary>
    void Go(string windowTarget);
}

public sealed class Tmux : ITmux
{
    private const string ListFormat = "#{session_name}\t#{window_index}\t#{pane_pid}\t#{pane_id}\t#{pane_in_mode}\t#{pane_current_command}\t#{window_name}";
    private const string TargetFormat = "#{session_name}:#{window_index}";

    private readonly IProcessRunner _runner;
    private readonly Lazy<string?> _binary;
    private readonly Func<string?> _tmuxEnv;

    public Tmux(IProcessRunner runner, Func<string?>? tmuxEnv = null, Func<string?>? locate = null)
    {
        _runner = runner;
        _tmuxEnv = tmuxEnv ?? (() => Environment.GetEnvironmentVariable("TMUX"));
        _binary = new Lazy<string?>(locate ?? (() => ExecutableLocator.Find("tmux")));
    }

    public bool IsAvailable => _binary.Value != null;

    public bool InsideTmux => !string.IsNullOrEmpty(_tmuxEnv());

    private string Binary => _binary.Value
        ?? throw new SemException("tmux est introuvable (PATH, /usr/local/bin, /opt/homebrew/bin). Installe-le : brew install tmux.");

    public IReadOnlyList<TmuxPane> ListPanes()
    {
        if (!IsAvailable) return [];
        var result = _runner.Run(Binary, ["list-panes", "-a", "-F", ListFormat]);
        return result.Success ? ParsePanes(result.StdOut) : []; // « no server running » : aucune fenêtre
    }

    public static IReadOnlyList<TmuxPane> ParsePanes(string output)
    {
        var panes = new List<TmuxPane>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t', 7);
            if (parts.Length < 5 || !int.TryParse(parts[1], out var index) || !int.TryParse(parts[2], out var pid)) continue;
            if (parts.Length >= 7) // session, index, pid, pane_id, in_mode, commande, nom de fenêtre
                panes.Add(new TmuxPane(parts[0], index, parts[6], parts[3], pid, parts[5], parts[4] == "1"));
            else // ancien format : session, index, pid, pane_id, nom de fenêtre
                panes.Add(new TmuxPane(parts[0], index, parts[4], parts[3], pid));
        }
        return panes;
    }

    public bool HasSession(string session) =>
        IsAvailable && _runner.Run(Binary, ["has-session", "-t", "=" + session]).Success;

    public string CreateWindow(string session, string windowName, string workingDirectory, IReadOnlyList<string> command)
    {
        var args = new List<string>();
        if (HasSession(session))
            args.AddRange(["new-window", "-d", "-t", session + ":"]);
        else
            args.AddRange(["new-session", "-d", "-s", session]);
        args.AddRange(["-n", windowName, "-c", workingDirectory, "-P", "-F", TargetFormat, "--"]);
        // tmux n'exécute en argv direct qu'à partir de deux éléments ; un seul passerait par un shell : on le force avec « env ».
        if (command.Count == 1) args.Add("env");
        args.AddRange(command);

        var result = _runner.Run(Binary, args);
        if (!result.Success)
            throw new SemException($"tmux n'a pas pu créer la fenêtre : {FirstLine(result.StdErr)}");
        var target = result.StdOut.Trim();
        KeepWindowOnFailure(target);
        return target;
    }

    /// <summary>La fenêtre reste affichée si claude s'arrête en erreur (« failed » : tmux ≥ 3.3, sinon « on »).</summary>
    private void KeepWindowOnFailure(string target)
    {
        if (!_runner.Run(Binary, ["set-option", "-w", "-t", target, "remain-on-exit", "failed"]).Success)
            _runner.Run(Binary, ["set-option", "-w", "-t", target, "remain-on-exit", "on"]);
    }

    public void SendLine(string paneId, string text, bool clearInputFirst = false)
    {
        var single = TextSanitizer.StripControl(text.Replace("\r\n", " ")).Trim();
        if (single.Length == 0) throw new SemException("Le message est vide.");
        if (clearInputFirst)
            Check(_runner.Run(Binary, ["send-keys", "-t", paneId, "C-e", "C-u"]), "l'effacement de la saisie");
        Check(_runner.Run(Binary, ["send-keys", "-t", paneId, "-l", "--", single]), "l'envoi du texte");
        Thread.Sleep(150); // laisse la TUI absorber le texte avant la validation
        Check(_runner.Run(Binary, ["send-keys", "-t", paneId, "Enter"]), "l'envoi d'Entrée");
    }

    public void Go(string windowTarget)
    {
        if (InsideTmux)
        {
            Check(_runner.Run(Binary, ["switch-client", "-t", windowTarget]), "le changement de fenêtre");
            return;
        }
        var session = windowTarget[..windowTarget.LastIndexOf(':')];
        Check(_runner.Run(Binary, ["select-window", "-t", windowTarget]), "la sélection de la fenêtre");
        _runner.RunInteractive(Binary, ["attach-session", "-t", "=" + session]); // « = » : nom exact
    }

    private static void Check(ProcessResult result, string what)
    {
        if (!result.Success) throw new SemException($"tmux : échec de {what} ({FirstLine(result.StdErr)}).");
    }

    private static string FirstLine(string s) => s.Split('\n', 2)[0].Trim();
}
