namespace Semaphore.Core.Terminal;

using Semaphore.Core.Processes;

public sealed record TmuxPane(
    string Session, int WindowIndex, string WindowName, string PaneId, int PanePid,
    string? CurrentCommand = null, bool InMode = false, string? SemName = null,
    string? StartCommand = null, bool Dead = false, string? SemAttach = null, string? SemSession = null, string? SemRole = null, long? SemNameSince = null)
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

    /// <summary>
    /// Crée une fenêtre (et la session si besoin) sans la sélectionner ; renvoie sa cible <c>session:index</c>.
    /// Sans <paramref name="index"/>, la fenêtre prend le premier index libre à partir de 1 : l'index 0 est réservé au tableau de bord.
    /// </summary>
    string CreateWindow(string session, string windowName, string workingDirectory, IReadOnlyList<string> command, int? index = null);

    /// <summary>Déplace une fenêtre vers un autre index (<c>move-window</c>), sans la sélectionner ni la fermer.</summary>
    void MoveWindow(string sourceTarget, string destinationTarget);

    /// <summary>Détache le client tmux courant : tout continue de tourner.</summary>
    void DetachClient();

    /// <summary>
    /// Tape <paramref name="text"/> littéralement dans le panneau puis valide avec Entrée. Les caractères de contrôle sont retirés.
    /// Avec <paramref name="clearInputFirst"/>, vide d'abord la ligne de saisie (fin de ligne puis effacement jusqu'au début).
    /// </summary>
    void SendLine(string paneId, string text, bool clearInputFirst = false);

    /// <summary>Envoie une touche nommée à tmux (<c>Enter</c>, <c>Escape</c>, <c>Down</c>) au panneau : jamais du texte libre.</summary>
    void SendKey(string paneId, string key);

    /// <summary>Vrai si le processus courant tourne déjà dans un client tmux.</summary>
    bool InsideTmux { get; }

    /// <summary>Bascule le client tmux courant (si <see cref="InsideTmux"/>) ou s'attache à la fenêtre.</summary>
    void Go(string windowTarget);

    /// <summary>Définit une option utilisateur de la fenêtre (<c>@sem-name</c>…).</summary>
    void SetWindowOption(string windowTarget, string option, string value);

    /// <summary>Nom de la session tmux du client courant (null hors tmux).</summary>
    string? CurrentSession();

    /// <summary>
    /// Règle la barre d'état de <paramref name="session"/> (options de cette session seulement : jamais <c>-g</c>, jamais ~/.tmux.conf) :
    /// nom de la session affichée à gauche, rappel du raccourci de retour à droite.
    /// </summary>
    void ConfigureStatus(string session, string returnHint);

    /// <summary>Renomme une fenêtre (<c>rename-window</c>) ; ne ferme jamais rien.</summary>
    void RenameWindow(string windowTarget, string name);

    /// <summary>Ferme une fenêtre (<c>kill-window</c>).</summary>
    void KillWindow(string windowTarget);

    /// <summary>Relance la commande d'origine d'un panneau mort (<c>respawn-pane -k</c>), sans créer de nouvelle fenêtre.</summary>
    void RespawnPane(string paneId);
}

public sealed class Tmux : ITmux
{
    private const string ListFormat = "#{session_name}\t#{window_index}\t#{pane_pid}\t#{pane_id}\t#{pane_in_mode}\t#{pane_current_command}\t#{@sem-name}\t#{@sem-attach}\t#{@sem-session}\t#{pane_dead}\t#{pane_start_command}\t#{@sem-role}\t#{@sem-name-since}\t#{window_name}";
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
            var parts = line.TrimEnd('\r').Split('\t', 14);
            if (parts.Length < 5 || !int.TryParse(parts[1], out var index) || !int.TryParse(parts[2], out var pid)) continue;
            if (parts.Length >= 14) // session, index, pid, pane_id, in_mode, commande, @sem-name, @sem-attach, @sem-session, dead, start_command, @sem-role, @sem-name-since, fenêtre
                panes.Add(new TmuxPane(parts[0], index, parts[13], parts[3], pid, parts[5], parts[4] == "1", NullIfEmpty(parts[6]),
                    NullIfEmpty(parts[10]), parts[9] == "1", NullIfEmpty(parts[7]), NullIfEmpty(parts[8]), NullIfEmpty(parts[11]),
                    long.TryParse(parts[12], out var since) ? since : null));
            else if (parts.Length == 13) // avant @sem-name-since : session, index, pid, pane_id, in_mode, commande, @sem-name, @sem-attach, @sem-session, dead, start_command, @sem-role, fenêtre
                panes.Add(new TmuxPane(parts[0], index, parts[12], parts[3], pid, parts[5], parts[4] == "1", NullIfEmpty(parts[6]),
                    NullIfEmpty(parts[10]), parts[9] == "1", NullIfEmpty(parts[7]), NullIfEmpty(parts[8]), NullIfEmpty(parts[11])));
            else if (parts.Length == 12) // avant @sem-role
                panes.Add(new TmuxPane(parts[0], index, parts[11], parts[3], pid, parts[5], parts[4] == "1", NullIfEmpty(parts[6]),
                    NullIfEmpty(parts[10]), parts[9] == "1", NullIfEmpty(parts[7]), NullIfEmpty(parts[8])));
            else if (parts.Length >= 8) // session, index, pid, pane_id, in_mode, commande, @sem-name, nom de fenêtre
                panes.Add(new TmuxPane(parts[0], index, string.Join('\t', parts[7..]), parts[3], pid, parts[5], parts[4] == "1", NullIfEmpty(parts[6])));
            else if (parts.Length == 7) // session, index, pid, pane_id, in_mode, commande, nom de fenêtre
                panes.Add(new TmuxPane(parts[0], index, parts[6], parts[3], pid, parts[5], parts[4] == "1"));
            else // ancien format : session, index, pid, pane_id, nom de fenêtre
                panes.Add(new TmuxPane(parts[0], index, parts[4], parts[3], pid));
        }
        return panes;
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public string? CurrentSession()
    {
        if (!InsideTmux || !IsAvailable) return null;
        var result = _runner.Run(Binary, ["display-message", "-p", "#{session_name}"]);
        return result.Success && result.StdOut.Trim() is { Length: > 0 } name ? name : null;
    }

    public void ConfigureStatus(string session, string returnHint)
    {
        var target = "=" + session; // « = » : correspondance exacte ; une option de session exige « =nom: » (avec les deux-points)
        var hint = TextSanitizer.StripControl(returnHint).Replace("#", "##"); // « # » est spécial dans les formats tmux
        // Une seule invocation : « ; » comme argument séparé enchaîne les commandes tmux, sans shell.
        var args = new List<string>();
        void Set(string option, string value)
        {
            if (args.Count > 0) args.Add(";");
            args.AddRange(["set-option", "-t", target + ":", option, value]);
        }
        Set("status-style", "bg=colour235,fg=colour252");
        // Pas de nom à gauche : la fenêtre courante est déjà mise en évidence dans la liste des fenêtres.
        Set("status-left-length", "0");
        Set("status-left", "");
        Set("status-right-length", "80");
        Set("status-right", $" {hint} ");
        Set("status-right-style", "fg=colour180");
        Set("mouse", "on"); // clic sur une fenêtre de la barre, molette ; propre à la session sem (jamais en global)

        // « window-status-format » est une option de fenêtre : on la règle sur chaque fenêtre de la session (jamais en global).
        var windows = _runner.Run(Binary, ["list-windows", "-t", target, "-F", "#{session_name}:#{window_index}"]);
        if (windows.Success)
            foreach (var window in windows.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                args.Add(";");
                args.AddRange(WindowFormatArgs("=" + window.Trim()));
            }

        var result = _runner.Run(Binary, args);
        if (!result.Success) throw new SemException($"tmux : échec du réglage de la barre d'état ({FirstLine(result.StdErr)}).");
    }

    private const string WindowLabel = "#I #{?#{@sem-name},#{@sem-name},#W}";

    /// <summary>Format des fenêtres dans la barre : « numéro nom » ; la fenêtre courante en évidence.</summary>
    private static List<string> WindowFormatArgs(string windowTarget) =>
    [
        "set-option", "-w", "-t", windowTarget, "window-status-format", $" {WindowLabel} ",
        ";",
        "set-option", "-w", "-t", windowTarget, "window-status-current-format", $"#[fg=colour235,bg=colour180,bold] {WindowLabel} #[default]"
    ];

    public void RenameWindow(string windowTarget, string name)
    {
        var result = _runner.Run(Binary, ["rename-window", "-t", windowTarget, TextSanitizer.StripControl(name)]);
        if (!result.Success) throw new SemException($"tmux : échec du renommage de la fenêtre ({FirstLine(result.StdErr)}).");
    }

    public void KillWindow(string windowTarget)
    {
        var result = _runner.Run(Binary, ["kill-window", "-t", windowTarget]);
        if (!result.Success) throw new SemException($"tmux : échec de la fermeture de la fenêtre ({FirstLine(result.StdErr)}).");
    }

    public void RespawnPane(string paneId)
    {
        var result = _runner.Run(Binary, ["respawn-pane", "-k", "-t", paneId]);
        if (!result.Success) throw new SemException($"tmux : échec de la relance du panneau ({FirstLine(result.StdErr)}).");
    }

    public void SetWindowOption(string windowTarget, string option, string value)
    {
        var result = _runner.Run(Binary, ["set-option", "-w", "-t", windowTarget, option, TextSanitizer.StripControl(value)]);
        if (!result.Success) throw new SemException($"tmux : échec de l'enregistrement de {option} ({FirstLine(result.StdErr)}).");
    }

    public bool HasSession(string session) =>
        IsAvailable && _runner.Run(Binary, ["has-session", "-t", "=" + session]).Success;

    public string CreateWindow(string session, string windowName, string workingDirectory, IReadOnlyList<string> command, int? index = null)
    {
        var args = new List<string>();
        if (HasSession(session))
            args.AddRange(["new-window", "-d", "-t", $"{session}:{index ?? FirstFreeIndex(session)}"]);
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
        _runner.Run(Binary, WindowFormatArgs(target)); // affichage cosmétique : un échec est sans conséquence
        return target;
    }

    // Premier index libre à partir de 1 : l'index 0 appartient au tableau de bord.
    private int FirstFreeIndex(string session)
    {
        var used = new HashSet<int>();
        var result = _runner.Run(Binary, ["list-windows", "-t", "=" + session, "-F", "#{window_index}"]);
        if (result.Success)
            foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(line.Trim(), out var i)) used.Add(i);
        var free = 1;
        while (used.Contains(free)) free++;
        return free;
    }

    public void MoveWindow(string sourceTarget, string destinationTarget)
    {
        var result = _runner.Run(Binary, ["move-window", "-d", "-s", "=" + sourceTarget, "-t", "=" + destinationTarget]);
        if (!result.Success) throw new SemException($"tmux : échec du déplacement de la fenêtre ({FirstLine(result.StdErr)}).");
    }

    public void DetachClient()
    {
        var result = _runner.Run(Binary, ["detach-client"]);
        if (!result.Success) throw new SemException($"tmux : échec du détachement ({FirstLine(result.StdErr)}).");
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

    public void SendKey(string paneId, string key)
    {
        if (key is not ("Enter" or "Escape" or "Down")) throw new SemException($"Touche non autorisée : {key}.");
        Check(_runner.Run(Binary, ["send-keys", "-t", paneId, key]), $"l'envoi de la touche {key}");
    }

    public void Go(string windowTarget)
    {
        var session = windowTarget[..windowTarget.LastIndexOf(':')];
        var exact = "=" + windowTarget; // « = » : nom de session exact
        if (InsideTmux)
        {
            // Même session : simple sélection de fenêtre (Ctrl+b l, Ctrl+b 0… fonctionnent) ; sinon, changement de session.
            if (CurrentSession() == session) Check(_runner.Run(Binary, ["select-window", "-t", exact]), "la sélection de la fenêtre");
            else Check(_runner.Run(Binary, ["switch-client", "-t", exact]), "le changement de fenêtre");
            return;
        }
        Check(_runner.Run(Binary, ["select-window", "-t", exact]), "la sélection de la fenêtre");
        _runner.RunInteractive(Binary, ["attach-session", "-t", "=" + session]); // « = » : nom exact
    }

    private static void Check(ProcessResult result, string what)
    {
        if (!result.Success) throw new SemException($"tmux : échec de {what} ({FirstLine(result.StdErr)}).");
    }

    private static string FirstLine(string s) => s.Split('\n', 2)[0].Trim();
}
