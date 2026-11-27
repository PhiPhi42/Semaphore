using Semaphore.Core;
using Semaphore.Core.Setup;
using Spectre.Console;

namespace Semaphore.Cli.Dashboard;

public enum SetupChoice
{
    /// <summary>Configurer Claude Code maintenant.</summary>
    Yes,

    /// <summary>Ne rien faire cette fois (défaut : Entrée, Échap ou fin de fichier ne modifient jamais rien).</summary>
    Later,

    /// <summary>Ne plus poser la question (préférence <c>askSetup</c>).</summary>
    Never
}

/// <summary>
/// Question posée au lancement du tableau de bord quand la ligne d'état <c>sem statusline</c> ou les hooks <c>sem hook</c> manquent dans la configuration de Claude Code.
/// Rien n'est modifié sans un « o » explicite, tapé seul (les touches tapées d'avance ou collées sont vidées avant la question).
/// </summary>
public static class SetupPrompt
{
    /// <summary>La question n'est posée que si l'utilisateur ne l'a pas coupée et si le fichier peut être modifié et a quelque chose à gagner.</summary>
    public static bool ShouldAsk(UserPreferences preferences, SettingsInspection inspection) => preferences.AskSetup && inspection.NeedsSetup;

    /// <summary>Lignes de la question (markup Spectre) : ce qui manque, puis le choix.</summary>
    public static IReadOnlyList<string> Question(SettingsInspection inspection, string settingsPath)
    {
        var missing = new List<string>();
        if (inspection.StatusLine == StatusLineState.Missing) missing.Add("ligne d'état (usage du forfait)");
        if (!inspection.PermissionHook) missing.Add("hook de permission");
        if (!inspection.NotificationHook) missing.Add("hook de notification");
        if (!inspection.StopHook) missing.Add("hook de fin de tour");
        return
        [
            $"[bold]Configurer Claude Code pour sem[/] (ligne d'état, hooks permission/notification) ? [grey]{Markup.Escape(string.Join(", ", missing))} manque dans {Markup.Escape(settingsPath)}[/]",
            "[grey]sem sauvegarde le fichier avant d'y toucher et ne modifie rien d'autre (« sem setup --dry-run » montre les différences).[/]",
            "[bold]o[/] oui · [bold]p[/] plus tard · [bold]j[/] ne plus demander"
        ];
    }

    /// <summary>
    /// Lit la réponse : o = oui, j = ne plus demander, p, Entrée, Échap ou fin de fichier = plus tard ; toute autre touche est ignorée.
    /// « o » et « j » ne comptent que seuls (ni Alt ni Ctrl, aucune autre touche en attente derrière : pas de collage).
    /// </summary>
    public static SetupChoice Ask(IReadOnlyList<string> question, Func<ConsoleKeyInfo> readKey, Func<bool> keyAvailable, Action<string> write)
    {
        try
        {
            Drain(readKey, keyAvailable);
            foreach (var line in question) write(line);
            while (true)
            {
                var key = readKey();
                if (key.KeyChar == '\0' && key.Key == 0) return SetupChoice.Later; // fin de fichier : jamais de modification
                if (key.Key is ConsoleKey.Enter or ConsoleKey.Escape) return SetupChoice.Later;
                var c = char.ToLowerInvariant(key.KeyChar);
                if (c == 'p') return SetupChoice.Later;
                if (c is not ('o' or 'j') || (key.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) != 0) continue;
                if (!keyAvailable()) return c == 'o' ? SetupChoice.Yes : SetupChoice.Never;
                Drain(readKey, keyAvailable); // lettre au milieu d'une rafale : ignorée, la question est reposée
                foreach (var line in question) write(line);
            }
        }
        catch (InvalidOperationException)
        {
            return SetupChoice.Later; // plus de terminal pour répondre
        }
    }

    private static void Drain(Func<ConsoleKeyInfo> readKey, Func<bool> keyAvailable)
    {
        for (var i = 0; i < 10_000 && keyAvailable(); i++) readKey();
    }
}
