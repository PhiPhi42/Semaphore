namespace Semaphore.Core.Terminal;

/// <summary>
/// Verrou inter-processus (fichier) autour de « chercher une fenêtre puis en créer une » : deux processus sem (deux tableaux de bord,
/// un <c>sem go</c>…) ne peuvent pas créer chacun une fenêtre d'attache pour la même session en même temps.
/// </summary>
public sealed class WindowLock
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(50);

    private readonly string? _file;

    /// <param name="directory">Dossier du fichier de verrou ; null = aucun verrou (tests).</param>
    public WindowLock(string? directory) => _file = directory is null ? null : Path.Combine(directory, "windows.lock");

    /// <summary>Prend le verrou (attente de <paramref name="timeout"/> au plus ; au-delà on continue sans, par prudence).</summary>
    public IDisposable Acquire(TimeSpan timeout)
    {
        if (_file is null) return NoLock.Instance;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var waited = TimeSpan.Zero;
            while (true)
            {
                try
                {
                    return new Held(new FileStream(_file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                }
                catch (IOException) when (waited < timeout)
                {
                    Thread.Sleep(Step);
                    waited += Step;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NoLock.Instance; // le verrou est une protection supplémentaire, jamais un point de blocage
        }
    }

    private sealed class Held : IDisposable
    {
        private readonly FileStream _stream;
        public Held(FileStream stream) => _stream = stream;
        public void Dispose() => _stream.Dispose();
    }

    private sealed class NoLock : IDisposable
    {
        public static readonly NoLock Instance = new();
        public void Dispose() { }
    }
}
