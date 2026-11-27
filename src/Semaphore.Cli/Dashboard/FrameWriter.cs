using System.Text;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Semaphore.Cli.Dashboard;

/// <summary>
/// Rend un <see cref="IRenderable"/> hors écran en lignes de texte avec séquences ANSI (console Spectre sur un <see cref="StringWriter"/>, même largeur,
/// même système de couleurs et même gestion d'Unicode que la console réelle). Aucune écriture sur le terminal.
/// </summary>
public sealed class OffscreenRenderer
{
    private readonly StringWriter _writer = new();
    private readonly IAnsiConsole _console;

    /// <param name="real">Console réelle dont on reprend les capacités (couleurs, Unicode).</param>
    public OffscreenRenderer(IAnsiConsole real)
    {
        _console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = real.Profile.Capabilities.ColorSystem switch
            {
                ColorSystem.NoColors => ColorSystemSupport.NoColors,
                ColorSystem.Legacy => ColorSystemSupport.Legacy,
                ColorSystem.Standard => ColorSystemSupport.Standard,
                ColorSystem.EightBit => ColorSystemSupport.EightBit,
                _ => ColorSystemSupport.TrueColor
            },
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(_writer)
        });
        _console.Profile.Encoding = Encoding.UTF8;
        _console.Profile.Capabilities.Unicode = real.Profile.Capabilities.Unicode;
    }

    /// <summary>Lignes du rendu, au plus <paramref name="height"/> (le bas est rogné), sans saut de ligne.</summary>
    public IReadOnlyList<string> Render(IRenderable renderable, int width, int height)
    {
        _writer.GetStringBuilder().Clear();
        _console.Profile.Width = width;
        _console.Profile.Height = height;
        _console.Write(renderable);
        var lines = _writer.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1); // saut de ligne final
        return lines.Count > height ? lines.GetRange(0, height) : lines;
    }
}

/// <summary>
/// Écrit une image de l'écran en ne touchant que ce qui a changé : chaque ligne modifiée est repositionnée (<c>CUP</c>), effacée (<c>EL</c>, avant l'écriture :
/// effacer après une ligne pleine largeur toucherait le dernier caractère, laissé en attente de retour à la ligne) puis réécrite, le tout dans une seule chaîne
/// (un seul appel d'écriture). Image identique : rien. Image complète (première, après un effacement ou un changement de taille) : écran effacé puis toutes les
/// lignes. Une image de rattrapage (toutes les lignes réécrites, sans effacer l'écran) est faite au plus toutes les <see cref="CatchUpEvery"/> : une
/// ligne abîmée par un événement extérieur ne reste pas affichée indéfiniment.
/// </summary>
public sealed class FrameDiffer(TimeProvider? time = null, TimeSpan? catchUpEvery = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private List<string>? _previous;
    private DateTimeOffset _lastFull;

    /// <summary>Délai entre deux images de rattrapage.</summary>
    public TimeSpan CatchUpEvery { get; } = catchUpEvery ?? TimeSpan.FromSeconds(10);

    /// <summary>Lignes de la dernière image (0 avant la première) : le curseur se place en dessous à la sortie.</summary>
    public int LineCount => _previous?.Count ?? 0;

    /// <summary>Oublie l'image précédente : la prochaine mise à jour est complète (écran modifié par ailleurs, taille changée).</summary>
    public void Invalidate() => _previous = null;

    /// <summary>Texte à écrire pour passer à <paramref name="lines"/> ; vide si rien n'a changé.</summary>
    public string Update(IReadOnlyList<string> lines)
    {
        var now = _time.GetUtcNow();
        var text = new StringBuilder();
        if (_previous is null)
        {
            text.Append("\u001b[2J");
            for (var i = 0; i < lines.Count; i++) AppendLine(text, i, lines[i]);
            _lastFull = now;
        }
        else
        {
            var all = now - _lastFull >= CatchUpEvery; // rattrapage : tout réécrire, sans effacer l'écran (pas de clignotement)
            for (var i = 0; i < lines.Count; i++)
                if (all || i >= _previous.Count || _previous[i] != lines[i]) AppendLine(text, i, lines[i]);
            for (var i = lines.Count; i < _previous.Count; i++) text.Append($"\u001b[{i + 1};1H\u001b[2K"); // lignes disparues
            if (all) _lastFull = now;
        }
        _previous = [.. lines];
        return text.ToString();
    }

    /// <summary>
    /// À la sortie de l'affichage : retour à la ligne automatique rétabli (les invites qui suivent en ont besoin) et curseur sous l'image, pour que
    /// les invites écrites sans effacer l'écran ne s'impriment pas sur le tableau.
    /// </summary>
    public string Exit() => $"\u001b[?7h\u001b[{Math.Max(1, LineCount)};1H\r\n";

    /// <summary>Coupe le retour à la ligne automatique : une ligne pleine largeur ne fait jamais défiler l'écran.</summary>
    public const string DisableWrap = "\u001b[?7l";

    // Position, effacement de la ligne, texte, style remis à zéro : une ligne ne dépend jamais de la précédente.
    private static void AppendLine(StringBuilder text, int index, string line) => text.Append($"\u001b[{index + 1};1H\u001b[2K{line}\u001b[0m");
}

/// <summary>
/// Boucle d'affichage du tableau de bord : toutes les entrées disponibles sont traitées avant un seul rendu (une rafale de flèches ne produit pas une
/// image par touche), l'image n'est refaite que si une entrée, un rafraîchissement des données ou un changement de taille l'a rendu nécessaire.
/// Les dépendances sont des fonctions : la boucle se teste sans terminal.
/// </summary>
public sealed class LiveLoop(
    Func<bool> inputAvailable, Func<bool> handleInput, Func<int> version, Func<(int Width, int Height)> size,
    Action invalidate, Action<(int Width, int Height)> draw, Func<bool> cancelled, Action idle)
{
    /// <summary>Entrées traitées au plus entre deux images (une saisie continue ne doit pas figer l'affichage).</summary>
    public const int MaxBatch = 256;

    /// <summary>Boucle jusqu'à ce que <c>handleInput</c> demande de s'arrêter (renvoie vrai) ou que l'exécution soit annulée.</summary>
    public void Run()
    {
        var shown = version();
        var lastSize = size();
        var redraw = true; // première image
        while (!cancelled())
        {
            var current = size();
            if (current != lastSize)
            {
                lastSize = current;
                invalidate(); // le terminal a réorganisé son contenu : image complète
                redraw = true;
            }

            for (var batch = 0; batch < MaxBatch && inputAvailable(); batch++)
            {
                redraw = true;
                if (handleInput()) return; // une action quitte l'affichage : inutile de le redessiner
            }

            var latest = version();
            if (latest != shown)
            {
                shown = latest;
                redraw = true;
            }

            if (redraw)
            {
                draw(current); // la taille lue pour cette image : une seule lecture
                redraw = false;
            }
            else
            {
                idle();
            }
        }
    }
}
