using Semaphore.Core.Pty;
using Semaphore.Core.Terminal;

namespace Semaphore.Core.Host;

/// <summary>
/// Une session de l'hôte : un pseudo-terminal et son enfant, plus les informations de classement (groupe, rang, titre,
/// métadonnées). Groupe, rang et titre ne changent que sous le verrou de l'hôte ; le reste de l'état sous le verrou de la session.
/// Une session terminée reste dans l'hôte (comme <c>remain-on-exit</c> sous tmux) jusqu'à <c>close</c>.
/// </summary>
internal sealed class HostSession
{
    private const int DefaultCols = 120;
    private const int DefaultRows = 30;

    private readonly object _lock = new();
    private readonly object _inputLock = new();
    private readonly object _lifecycle = new(); // création, relance et fermeture de l'enfant : une seule à la fois
    private readonly Action<string> _log;
    private readonly TimeSpan _inputDeadline;
    private bool _closed; // fermée (close, arrêt de l'hôte) : plus aucun enfant ne doit être lancé
    private IPseudoTerminal? _pty;
    private HostConnection? _attached;
    private bool _exited;
    private int? _exitCode;
    private int _pid;
    private int _cols;
    private int _rows;

    internal HostSession(string id, string group, int position, string title, string cwd, IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string>? env, int? cols, int? rows, Action<string> log, TimeSpan inputDeadline)
    {
        _inputDeadline = inputDeadline;
        Id = id;
        Group = group;
        Position = position;
        Title = title;
        Cwd = cwd;
        Command = command;
        Env = env;
        _cols = cols ?? DefaultCols;
        _rows = rows ?? DefaultRows;
        _log = log;
    }

    internal string Id { get; }
    internal string Group { get; set; }
    internal int Position { get; set; }
    internal string Title { get; set; }
    internal string Cwd { get; }
    internal IReadOnlyList<string> Command { get; }
    internal IReadOnlyDictionary<string, string>? Env { get; }
    private readonly Dictionary<string, string> _metadata = [];
    internal string Target => $"{Group}:{Position}";

    /// <summary>Lance l'enfant dans un nouveau pseudo-terminal (création ou relance).</summary>
    /// <exception cref="SemException">Lancement impossible.</exception>
    internal void StartPty(Func<PtyStartInfo, IPseudoTerminal> factory)
    {
        lock (_lifecycle)
        {
            if (_closed) throw new SemException("La session est fermée.");
            StartPtyLocked(factory);
        }
    }

    private void StartPtyLocked(Func<PtyStartInfo, IPseudoTerminal> factory)
    {
        int cols, rows;
        lock (_lock) (cols, rows) = (_cols, _rows);
        var pty = factory(new PtyStartInfo(Command, Cwd, Env, cols, rows));
        lock (_lock)
        {
            _pty = pty;
            _pid = pty.Pid;
            _exited = false;
            _exitCode = null;
        }
        var pump = Task.Factory.StartNew(() => Pump(pty), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _ = WatchExit(pty, pump);
    }

    internal HostSessionInfo ToInfo()
    {
        lock (_lock)
        {
            var info = new HostSessionInfo
            {
                Id = Id,
                Target = Target,
                Group = Group,
                Position = Position,
                Title = Title,
                Pid = _pid,
                ForegroundCommand = ExecutableName(Command[0]),
                StartCommand = string.Join(' ', Command),
                Cwd = Cwd,
                Exited = _exited,
                ExitCode = _exitCode,
                Cols = _cols,
                Rows = _rows,
                Attached = _attached is not null,
                Metadata = new Dictionary<string, string>(_metadata)
            };
            return info;
        }
    }

    internal void SetMetadata(string key, string value)
    {
        lock (_lock) _metadata[key] = value;
    }

    /// <summary>Octets bruts vers l'entrée de l'enfant.</summary>
    internal void WriteInput(ReadOnlySpan<byte> data)
    {
        var pty = LivePty();
        var bytes = data.ToArray();
        WithDeadline(() =>
        {
            lock (_inputLock) WriteTo(pty, bytes);
        });
    }

    /// <summary>
    /// Exécute l'écriture avec une échéance : un enfant qui ne lit plus son entrée (tube plein) ne doit pas figer l'appelant, ni garder le verrou
    /// d'entrée pour toujours. L'écriture bloquée continue en tâche de fond (et libérera le verrou si l'enfant reprend ou disparaît).
    /// </summary>
    private void WithDeadline(Action write)
    {
        var task = Task.Run(write);
        try
        {
            if (!task.Wait(_inputDeadline))
                throw new SemException("La session ne lit plus son entrée (écriture bloquée) : le message n'a pas été envoyé de façon fiable.");
        }
        catch (AggregateException ex) when (ex.InnerException is IOException or ObjectDisposedException)
        {
            throw new SemException("Écriture impossible : la session est terminée.", ex.InnerException);
        }
    }

    /// <summary>Même sémantique que <c>Tmux.SendLine</c> : texte sur une ligne, pause, puis Entrée ; vide la saisie d'abord si demandé.</summary>
    internal void WriteLine(string text, bool clearInputFirst)
    {
        var single = TextSanitizer.StripControl(text.Replace("\r\n", " ")).Trim();
        if (single.Length == 0) throw new SemException("Le message est vide.");
        var pty = LivePty();
        WithDeadline(() =>
        {
            lock (_inputLock)
            {
                if (clearInputFirst) WriteTo(pty, "\u0005\u0015"u8); // Ctrl+E, Ctrl+U
                WriteTo(pty, System.Text.Encoding.UTF8.GetBytes(single));
                Thread.Sleep(150); // laisse la TUI absorber le texte avant la validation
                WriteTo(pty, "\r"u8);
            }
        });
    }

    internal void Resize(int cols, int rows)
    {
        if (cols < 1 || rows < 1) throw new SemException("Taille de terminal invalide.");
        IPseudoTerminal? pty;
        lock (_lock)
        {
            (_cols, _rows) = (cols, rows);
            pty = _exited ? null : _pty;
        }
        try
        {
            pty?.Resize(cols, rows);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _log($"{Id} : redimensionnement ignoré ({ex.Message})");
        }
    }

    /// <summary>Relance la commande d'origine ; une session encore en vie est d'abord arrêtée (comme <c>respawn-pane -k</c>).</summary>
    internal void Restart(Func<PtyStartInfo, IPseudoTerminal> factory)
    {
        lock (_lifecycle) // deux relances concurrentes se suivent ; une fermeture ne s'intercale pas
        {
            if (_closed) throw new SemException("La session est fermée.");
            IPseudoTerminal? old;
            lock (_lock)
            {
                old = _pty;
                _pty = null; // l'ancien enfant n'est plus la session : ni sortie, ni événement de fin
                _exited = true;
            }
            if (old is not null)
            {
                old.Kill();
                try
                {
                    old.WaitForExitAsync().Wait(TimeSpan.FromSeconds(5));
                }
                catch (AggregateException)
                {
                    // l'attente de fin n'échoue pas en pratique ; la relance continue de toute façon
                }
            }
            StartPtyLocked(factory);
        }
    }

    /// <summary>Attache la connexion (la précédente est remplacée) et redimensionne le terminal à la taille du client. La réponse est écrite avant toute sortie.</summary>
    internal void Attach(HostConnection connection, int? cols, int? rows, HostResponse response)
    {
        HostConnection? previous;
        int? exitCode;
        bool exited;
        lock (_lock)
        {
            previous = _attached;
            connection.SendResponse(response); // avant de devenir la destination de la sortie
            _attached = connection;
            (exited, exitCode) = (_exited, _exitCode);
        }
        if (cols is > 0 && rows is > 0) Resize(cols.Value, rows.Value);
        if (previous is not null && !ReferenceEquals(previous, connection))
        {
            previous.ClearAttachment(this); // l'ancienne attache n'écrit plus dans la session
            previous.SendEvent(HostEvent.Replaced, null);
        }
        if (exited) connection.SendEvent(HostEvent.Exited, exitCode);
    }

    /// <summary>Vrai si <paramref name="connection"/> est l'attache courante de la session.</summary>
    internal bool IsAttachedTo(HostConnection connection)
    {
        lock (_lock) return ReferenceEquals(_attached, connection);
    }

    internal void Detach(HostConnection connection)
    {
        lock (_lock)
            if (ReferenceEquals(_attached, connection)) _attached = null;
    }

    /// <summary>Arrête l'enfant et prévient la connexion attachée (fermeture ou arrêt de l'hôte).</summary>
    internal void Terminate()
    {
        IPseudoTerminal? pty;
        HostConnection? attached;
        lock (_lifecycle)
        {
            _closed = true; // une relance ou une création en cours ne lancera plus rien après nous
            lock (_lock)
            {
                pty = _pty;
                attached = _attached;
                _attached = null;
            }
            pty?.Kill();
        }
        attached?.SendEvent(HostEvent.Closed, null);
    }

    /// <summary>Se termine quand l'enfant courant est parti (ou tout de suite s'il n'y en a pas).</summary>
    internal Task WaitForExit()
    {
        IPseudoTerminal? pty;
        lock (_lock) pty = _pty;
        return pty?.WaitForExitAsync() ?? Task.CompletedTask;
    }

    private IPseudoTerminal LivePty()
    {
        lock (_lock)
            return !_exited && _pty is { } pty ? pty : throw new SemException("La session est terminée.");
    }

    private static void WriteTo(IPseudoTerminal pty, ReadOnlySpan<byte> data)
    {
        pty.Input.Write(data);
        pty.Input.Flush();
    }

    private void Pump(IPseudoTerminal pty)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = pty.Output.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                Forward(pty, buffer.AsSpan(0, read));
            }
        }
        catch (Exception ex)
        {
            _log($"{Id} : lecture de la sortie interrompue ({ex.GetType().Name} : {ex.Message})");
        }
    }

    // La sortie est toujours lue, attachée ou non : un enfant dont le terminal n'est plus vidé finirait par se bloquer.
    private void Forward(IPseudoTerminal pty, ReadOnlySpan<byte> chunk)
    {
        HostConnection? target;
        lock (_lock) target = ReferenceEquals(_pty, pty) ? _attached : null;
        if (target is null || target.TrySendFrame(FrameType.Output, chunk)) return;
        lock (_lock)
            if (ReferenceEquals(_attached, target)) _attached = null; // client disparu ou trop lent
    }

    private async Task WatchExit(IPseudoTerminal pty, Task pump)
    {
        try
        {
            var code = await pty.WaitForExitAsync().ConfigureAwait(false);
            HostConnection? attached = null;
            var current = false;
            lock (_lock)
            {
                if (ReferenceEquals(_pty, pty))
                {
                    current = true;
                    _exited = true;
                    _exitCode = code;
                    attached = _attached;
                }
            }
            if (current)
            {
                // Laisse la fin de la sortie partir avant l'événement (un petit délai si un petit-enfant garde le terminal ouvert).
                await Task.WhenAny(pump, Task.Delay(2000)).ConfigureAwait(false);
                attached?.SendEvent(HostEvent.Exited, code);
            }
        }
        catch (Exception ex)
        {
            _log($"{Id} : suivi de la fin de la session en échec ({ex.GetType().Name} : {ex.Message})");
        }
        finally
        {
            try
            {
                pty.Dispose();
            }
            catch (Exception ex)
            {
                _log($"{Id} : libération du terminal en échec ({ex.GetType().Name} : {ex.Message})");
            }
        }
    }

    private static string ExecutableName(string command) =>
        OperatingSystem.IsWindows() ? Path.GetFileNameWithoutExtension(command) : Path.GetFileName(command);
}
