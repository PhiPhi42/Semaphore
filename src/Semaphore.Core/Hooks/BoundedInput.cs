namespace Semaphore.Core.Hooks;

/// <summary>Lecture de stdin bornée en taille et en durée : un hook ne doit jamais attendre indéfiniment un tuyau que personne ne ferme.</summary>
public static class BoundedInput
{
    public const int DefaultMaxBytes = 8 << 20;
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Lit jusqu'à la fin du flux, <paramref name="maxBytes"/> octets ou <paramref name="deadline"/> ; renvoie ce qui a été lu.
    /// La lecture tourne sur un fil d'arrière-plan : si le flux ne se ferme jamais, il est simplement abandonné.
    /// </summary>
    public static byte[] Read(Stream input, TimeSpan? deadline = null, int maxBytes = DefaultMaxBytes)
    {
        var buffer = new MemoryStream();
        var gate = new object();
        var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                var chunk = new byte[8192];
                int read;
                while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
                {
                    lock (gate)
                    {
                        if (buffer.Length >= maxBytes) break;
                        buffer.Write(chunk, 0, (int)Math.Min(read, maxBytes - buffer.Length));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException or UnauthorizedAccessException)
            {
                // flux fermé ou illisible : on garde ce qui est arrivé
            }
            finally
            {
                done.Set();
            }
        })
        { IsBackground = true };
        thread.Start();
        done.Wait(deadline ?? DefaultDeadline);
        lock (gate) return buffer.ToArray();
    }
}
