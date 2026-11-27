using System.Text;

namespace Semaphore.Core.Terminal;

/// <summary>
/// Modes souris demandés par la session (<c>?9</c> X10, <c>?1000</c> appuis, <c>?1002</c> glissés, <c>?1003</c> tous mouvements ; encodages <c>?1005</c> UTF-8,
/// <c>?1006</c> SGR, <c>?1015</c> urxvt). Avec le panneau d'attache, c'est sem qui pilote la souris du terminal : ces demandes sont interceptées et suivies ici.
/// </summary>
public readonly record struct MouseModes(bool X10, bool Press, bool Drag, bool Any, bool Utf8, bool Sgr, bool Urxvt)
{
    /// <summary>Un mode de suivi (clics, glissés, mouvements) est demandé : la session veut recevoir des événements souris.</summary>
    public bool Tracking => X10 || Press || Drag || Any;

    public static bool IsMouseMode(int mode) => mode is 9 or 1000 or 1002 or 1003 or 1005 or 1006 or 1015;

    public MouseModes With(int mode, bool on) => mode switch
    {
        9 => this with { X10 = on },
        1000 => this with { Press = on },
        1002 => this with { Drag = on },
        1003 => this with { Any = on },
        1005 => this with { Utf8 = on },
        1006 => this with { Sgr = on },
        1015 => this with { Urxvt = on },
        _ => this
    };

    private IEnumerable<(int Mode, bool On)> All() =>
        [(9, X10), (1000, Press), (1002, Drag), (1003, Any), (1005, Utf8), (1006, Sgr), (1015, Urxvt)];

    /// <summary>Séquences qui mettent le terminal dans exactement cet état, chaque mode étant écrit explicitement (on ne sait pas dans quel état il est).</summary>
    public string Absolute() => string.Concat(All().Select(m => $"\u001b[?{m.Mode}{(m.On ? 'h' : 'l')}"));

    /// <summary>Séquences qui font passer le terminal de <paramref name="from"/> à <paramref name="to"/> (seuls les modes qui changent).</summary>
    public static string Diff(MouseModes from, MouseModes to) =>
        string.Concat(from.All().Zip(to.All(), (a, b) => (a, b)).Where(p => p.a.On != p.b.On).Select(p => $"\u001b[?{p.b.Mode}{(p.b.On ? 'h' : 'l')}"));

    /// <summary>
    /// Modes que sem demande au terminal tant que le panneau est affiché : clics et molette (<c>?1000</c>) en SGR (<c>?1006</c>, seul encodage que sem décode), plus les
    /// glissés ou mouvements si la session les a demandés (elle recevra alors ses événements, ré-encodés comme elle l'a demandé).
    /// </summary>
    public static MouseModes ForPanel(MouseModes session) => new(false, true, session.Drag, session.Any, false, true, false);

    /// <summary>
    /// L'événement tel que la session l'a demandé : SGR, sinon X10 ou UTF-8 (<c>?1005</c>) si les coordonnées le permettent ; null (événement ignoré) si la session n'a
    /// demandé aucun suivi, si ce type d'événement n'est pas demandé, si l'encodage est urxvt (non géré) ou si les coordonnées dépassent ce que l'encodage sait écrire.
    /// </summary>
    public byte[]? Encode(MouseReport report)
    {
        if (!Tracking) return null;
        var motion = (report.Code & 32) != 0;
        var wheel = (report.Code & 64) != 0;
        if (motion)
        {
            var held = (report.Code & 3) != 3;
            if (!(Any || (Drag && held))) return null;
        }
        else if (X10 && !Press && !Drag && !Any && (report.Release || wheel))
        {
            return null; // mode X10 : appuis seulement
        }

        if (Sgr) return Encoding.ASCII.GetBytes($"\u001b[<{report.Code};{report.X};{report.Y}{(report.Release ? 'm' : 'M')}");
        if (Urxvt && !Utf8) return null;

        var cb = report.Release && !wheel ? (report.Code & ~3) | 3 : report.Code; // hors SGR, un relâchement est le « bouton 3 »
        if (Utf8)
        {
            if (cb + 32 > 2047 || report.X + 32 > 2047 || report.Y + 32 > 2047) return null;
            var text = $"\u001b[M{char.ConvertFromUtf32(cb + 32)}{char.ConvertFromUtf32(report.X + 32)}{char.ConvertFromUtf32(report.Y + 32)}";
            return Encoding.UTF8.GetBytes(text);
        }
        if (cb + 32 > 255 || report.X + 32 > 255 || report.Y + 32 > 255) return null;
        return [0x1B, (byte)'[', (byte)'M', (byte)(cb + 32), (byte)(report.X + 32), (byte)(report.Y + 32)];
    }
}

/// <summary>Événement souris SGR reçu du terminal (<c>ESC[&lt;code;x;yM</c> ou <c>m</c>) : coordonnées d'écran à partir de 1.</summary>
public readonly record struct MouseReport(int Code, int X, int Y, bool Release)
{
    /// <summary>Appui du bouton gauche (ni mouvement, ni molette, ni autre bouton ; les modificateurs sont permis).</summary>
    public bool IsLeftPress => !Release && (Code & (3 | 32 | 64)) == 0;
}

/// <summary>Morceau d'entrée : des octets à transmettre à l'analyse du préfixe, ou un événement souris à traiter.</summary>
public readonly record struct InputChunk(byte[]? Data, MouseReport? Mouse);

/// <summary>
/// Isole les événements souris SGR (<c>ESC[&lt;b;x;yM</c>/<c>m</c>) de l'entrée du terminal quand sem pilote la souris (panneau affiché). Les séquences coupées entre deux
/// lectures sont reconstituées : à partir de <c>ESC [</c>, le début est retenu jusqu'à la lecture suivante (ou <see cref="Flush"/> si rien ne suit). Un <c>ESC</c> seul
/// (touche Échap) n'est jamais retenu. Sans interception, tout passe tel quel.
/// </summary>
public sealed class MouseInputRouter
{
    private const int MaxSequence = 32;
    private readonly List<byte> _held = [];
    private long _dropUntil;

    /// <summary>
    /// Jette les événements souris pendant <paramref name="window"/> tant que sem ne les capture pas (sans interception) : après avoir coupé la souris (masquage du panneau, capture désactivée, début d'une
    /// attache), ceux qui étaient encore en route ne doivent pas arriver bruts à la session.
    /// </summary>
    public void DropMouseFor(TimeSpan window) => Volatile.Write(ref _dropUntil, Environment.TickCount64 + (long)window.TotalMilliseconds);

    /// <summary>Sépare l'entrée en octets ordinaires et événements souris, dans l'ordre.</summary>
    /// <param name="intercept">Le panneau pilote la souris : les événements sont isolés ; sinon tout passe tel quel (et ce qui était retenu est rendu).</param>
    public IReadOnlyList<InputChunk> Process(ReadOnlySpan<byte> data, bool intercept)
    {
        List<byte> buffer = [.. _held, .. data];
        _held.Clear();
        List<InputChunk> chunks = [];
        var dropping = !intercept && Environment.TickCount64 < Volatile.Read(ref _dropUntil); // quand sem capture la souris, les événements sont à lui : rien à jeter
        if (!intercept && !dropping)
        {
            if (buffer.Count > 0) chunks.Add(new InputChunk([.. buffer], null));
            return chunks;
        }

        List<byte> plain = [];
        void FlushPlain()
        {
            if (plain.Count == 0) return;
            chunks.Add(new InputChunk([.. plain], null));
            plain.Clear();
        }

        var i = 0;
        while (i < buffer.Count)
        {
            if (buffer[i] != 0x1B)
            {
                plain.Add(buffer[i++]);
                continue;
            }
            switch (TryParse(buffer, i, out var report, out var length))
            {
                case Parse.Complete:
                    FlushPlain();
                    if (!dropping) chunks.Add(new InputChunk(null, report));
                    i += length;
                    break;
                case Parse.Incomplete:
                    _held.AddRange(buffer.GetRange(i, buffer.Count - i)); // début de séquence souris : la suite arrive avec la lecture suivante
                    i = buffer.Count;
                    break;
                default:
                    plain.Add(buffer[i++]);
                    break;
            }
        }
        FlushPlain();
        return chunks;
    }

    /// <summary>Rend ce qui était retenu (la suite n'est pas venue : ce n'était pas une séquence souris).</summary>
    public IReadOnlyList<InputChunk> Flush()
    {
        if (_held.Count == 0) return [];
        var data = _held.ToArray();
        _held.Clear();
        return [new InputChunk(data, null)];
    }

    private enum Parse { No, Incomplete, Complete }

    private static Parse TryParse(List<byte> buffer, int start, out MouseReport report, out int length)
    {
        report = default;
        length = 0;
        if (start + 1 >= buffer.Count) return Parse.No; // ESC seul en fin de lecture : la touche Échap
        if (buffer[start + 1] != '[') return Parse.No;
        if (start + 2 >= buffer.Count) return Parse.Incomplete;
        if (buffer[start + 2] != '<') return Parse.No;

        var numbers = new List<int>();
        var current = -1;
        for (var j = start + 3; j < buffer.Count; j++)
        {
            var c = buffer[j];
            if (j - start >= MaxSequence) return Parse.No;
            if (c is >= (byte)'0' and <= (byte)'9')
            {
                current = Math.Max(current, 0) * 10 + (c - '0');
                if (current > 100_000) return Parse.No;
            }
            else if (c == ';')
            {
                if (current < 0) return Parse.No;
                numbers.Add(current);
                current = -1;
            }
            else if (c is (byte)'M' or (byte)'m')
            {
                if (current < 0) return Parse.No;
                numbers.Add(current);
                if (numbers.Count != 3 || numbers[1] < 1 || numbers[2] < 1) return Parse.No;
                report = new MouseReport(numbers[0], numbers[1], numbers[2], c == 'm');
                length = j - start + 1;
                return Parse.Complete;
            }
            else
            {
                return Parse.No;
            }
        }
        return Parse.Incomplete;
    }
}
