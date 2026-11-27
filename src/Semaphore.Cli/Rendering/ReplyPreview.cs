using Semaphore.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Semaphore.Cli.Rendering;

/// <summary>
/// Dernière réponse de Claude (la question en texte libre qu'il pose en fin de tour), affichée au-dessus du champ de saisie de l'envoi (<c>s</c>).
/// La fin du texte est gardée (c'est là que se trouve la question) ; la coupure se fait sur une ligne entière ou, à défaut, sur un mot.
/// </summary>
public static class ReplyPreview
{
    public const int DefaultMaxLines = 14;
    public const int DefaultMaxChars = 1500;

    /// <summary>Fin du texte : au plus <paramref name="maxLines"/> lignes et <paramref name="maxChars"/> caractères, précédée de « … » si le début est coupé.</summary>
    public static string Tail(string? text, int maxLines = DefaultMaxLines, int maxChars = DefaultMaxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        // Les lignes sont conservées, les caractères de contrôle (ESC, OSC…) d'une transcription ne doivent jamais atteindre le terminal.
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => TextSanitizer.StripControl(l).TrimEnd())
            .ToList();
        while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

        var kept = new List<string>();
        var chars = 0;
        var cut = false;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (kept.Count >= maxLines) { cut = true; break; }
            var cost = line.Length + 1;
            if (chars + cost > maxChars)
            {
                // Une ligne qui ne tient pas : on en garde la fin, coupée sur un mot (elle commence alors par « … »), seulement si rien n'est encore retenu.
                if (kept.Count == 0)
                {
                    var piece = WordTail(line, maxChars);
                    kept.Add(piece);
                    cut = !piece.StartsWith('…');
                }
                else cut = true;
                break;
            }
            kept.Add(line);
            chars += cost;
        }
        kept.Reverse();
        var body = string.Join('\n', kept).Trim();
        return cut ? "…\n" + body : body;
    }

    private static string WordTail(string line, int max)
    {
        if (line.Length <= max) return line;
        var tail = line[^max..];
        var space = tail.IndexOf(' ');
        return "…" + (space >= 0 && space < tail.Length - 1 ? tail[(space + 1)..] : tail);
    }

    /// <summary>Encadré de la dernière réponse, ou null s'il n'y a rien à montrer.</summary>
    public static IRenderable? Panel(string? lastReply)
    {
        var tail = Tail(lastReply);
        if (tail.Length == 0) return null;
        return new Panel(new Markup(Markup.Escape(tail))).Header(" Dernière réponse de Claude ").RoundedBorder().BorderColor(Color.Grey).Expand();
    }
}
