using Semaphore.Core.Terminal;
using Spectre.Console;

namespace Semaphore.Cli.Dashboard;

public enum ExitChoice
{
    /// <summary>Quitter en laissant l'hôte et ses sessions tourner (défaut).</summary>
    Keep,

    /// <summary>Quitter après avoir arrêté l'hôte et ses sessions.</summary>
    StopAll,

    /// <summary>Rester dans sem (tableau de bord, ou session pour <c>Ctrl+b d</c>).</summary>
    Cancel
}

/// <summary>
/// Question posée en quittant sem avec le backend natif quand l'hôte a des sessions : les garder en arrière-plan (défaut), tout arrêter, ou annuler.
/// Sans session, sem quitte sans rien demander. Sous tmux, rien n'est demandé (tmux garde ses sessions de toute façon).
/// </summary>
public static class ExitPrompt
{
    /// <summary>Question (markup Spectre) : nombre de sessions (négatif : inconnu) et, parmi elles, celles qui travaillent (en cours ou en attente d'une réponse).</summary>
    public static string Question(int sessions, int working)
    {
        var count = sessions < 0 ? "les sessions" : sessions == 1 ? "la session" : $"les {sessions} sessions";
        var busy = working > 0 ? $" [yellow]({working} au travail)[/]" : "";
        return $"Quitter sem : [bold]⏎[/]/[bold]g[/] garder {count}{busy} en arrière-plan · [bold]t[/] tout arrêter · [bold]Échap[/] annuler";
    }

    /// <summary>
    /// Pose la question et lit la réponse : Entrée ou g : garder ; Échap : annuler ; t : tout arrêter. Un collage ou des touches tapées d'avance ne doivent jamais
    /// tout arrêter : les touches en attente sont vidées avant la question, et « t » n'est accepté que seul (ni Alt ni Ctrl, aucune autre touche en attente juste
    /// après) ; sinon il est ignoré, les touches en attente sont vidées et la question est reposée. Fin de fichier ou terminal fermé : garder.
    /// </summary>
    /// <param name="keyAvailable">Une touche est en attente de lecture.</param>
    public static ExitChoice Ask(int sessions, int working, Func<ConsoleKeyInfo> readKey, Func<bool> keyAvailable, Action<string> write)
    {
        try
        {
            Drain(readKey, keyAvailable);
            write(Question(sessions, working));
            while (true)
            {
                var key = readKey();
                if (key.KeyChar == '\0' && key.Key == 0) return ExitChoice.Keep; // fin de fichier : ne jamais boucler ni détruire
                if (key.Key == ConsoleKey.Enter || char.ToLowerInvariant(key.KeyChar) == 'g') return ExitChoice.Keep;
                if (key.Key == ConsoleKey.Escape) return ExitChoice.Cancel;
                if (char.ToLowerInvariant(key.KeyChar) != 't' || (key.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) != 0) continue;
                if (!keyAvailable()) return ExitChoice.StopAll;
                Drain(readKey, keyAvailable); // « t » au milieu d'une rafale (collage) : ignoré
                write(Question(sessions, working));
            }
        }
        catch (InvalidOperationException)
        {
            return ExitChoice.Keep; // plus de terminal pour répondre : on ne détruit rien
        }
    }

    private static void Drain(Func<ConsoleKeyInfo> readKey, Func<bool> keyAvailable)
    {
        for (var i = 0; i < 10_000 && keyAvailable(); i++) readKey();
    }

    /// <summary>Message affiché dans le shell après la sortie, selon la réponse.</summary>
    public static string Message(ExitChoice choice, int sessions, HostStopResult? stop = null)
    {
        var plural = sessions == 1 ? "session" : "sessions";
        return choice switch
        {
            ExitChoice.Keep => sessions == 1
                ? "sem quitté — 1 session continue en arrière-plan (sem host stop pour tout arrêter)."
                : $"sem quitté — {sessions} sessions continuent en arrière-plan (sem host stop pour tout arrêter).",
            ExitChoice.StopAll when stop == HostStopResult.NoHost => "sem quitté — l'hôte s'était déjà arrêté.",
            ExitChoice.StopAll when stop == HostStopResult.Timeout =>
                "sem quitté — l'hôte ne s'est pas arrêté dans le délai (voir ~/.cache/semaphore/host.log) ; « sem host stop » pour réessayer.",
            ExitChoice.StopAll =>
                $"sem quitté — hôte arrêté ({sessions} {plural} fermée{(sessions == 1 ? "" : "s")}). Les conversations restent reprenables : « sem go <session> » les rouvre (claude --resume).",
            _ => ""
        };
    }

    /// <summary>
    /// Avertissement quand l'hôte en cours a été lancé par une autre version de sem que ce client (il garde les anciens fichiers de l'outil ouverts, ce qui
    /// bloque <c>dotnet tool update</c> sous Windows) ; null si les versions sont les mêmes ou s'il n'y a pas d'hôte.
    /// </summary>
    public static string? VersionNotice(HostStatus? host, string clientVersion) =>
        host is null || host.Version == clientVersion
            ? null
            : $"hôte {host.Version} encore actif (sem {clientVersion}) : sem host stop pour passer à la nouvelle version.";
}
