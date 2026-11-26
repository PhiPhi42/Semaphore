namespace Semaphore.Core.Transcripts;

/// <summary>Lecture incrémentale d'un fichier JSONL (en ajout seul) : ne traite que les lignes complètes.</summary>
public static class JsonlTail
{
    public delegate void LineHandler(ReadOnlySpan<byte> line);

    /// <summary>
    /// Lit les lignes complètes à partir de <paramref name="offset"/> et renvoie le nouvel offset
    /// (juste après le dernier saut de ligne traité).
    /// </summary>
    public static long Read(string path, long offset, LineHandler handler)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        if (offset > stream.Length) offset = 0;
        stream.Seek(offset, SeekOrigin.Begin);

        var buffer = new byte[1 << 20];
        var filled = 0;
        var consumed = offset;
        while (true)
        {
            if (filled == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2); // ligne plus grande que le tampon
            var read = stream.Read(buffer, filled, buffer.Length - filled);
            if (read == 0) break;
            filled += read;

            var start = 0;
            int nl;
            while ((nl = Array.IndexOf(buffer, (byte)'\n', start, filled - start)) >= 0)
            {
                var line = new ReadOnlySpan<byte>(buffer, start, nl - start);
                if (!line.IsEmpty) handler(line);
                consumed += nl + 1 - start;
                start = nl + 1;
            }
            if (start > 0)
            {
                Buffer.BlockCopy(buffer, start, buffer, 0, filled - start);
                filled -= start;
            }
        }
        return consumed;
    }
}
