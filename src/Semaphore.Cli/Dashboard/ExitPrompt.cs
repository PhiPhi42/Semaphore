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
    /// <summary>Question (markup Spectre) : nombre de sessions et, parmi elles, celles qui travaillent (en cours ou en attente d'une réponse).</summary>
    public static string Question(int sessions, int working)
    {
        var count = sessions == 1 ? "la session" : $"les {sessions} sessions";
        var busy = working > 0 ? $" [yellow]({working} au travail)[/]" : "";
        return $"Quitter sem : [bold]⏎[/]/[bold]g[/] garder {count}{busy} en arrière-plan · [bold]t[/] tout arrêter · [bold]Échap[/] annuler";
    }

    /// <summary>Pose la question et lit la réponse (Entrée ou g : garder ; t : tout arrêter ; Échap : annuler ; toute autre touche est ignorée).</summary>
    public static ExitChoice Ask(int sessions, int working, Func<ConsoleKeyInfo> readKey, Action<string> write)
    {
        write(Question(sessions, working));
        while (true)
        {
            ConsoleKeyInfo key;
            try
            {
                key = readKey();
            }
            catch (InvalidOperationException)
            {
                return ExitChoice.Keep; // plus de terminal pour répondre : on ne détruit rien
            }
            if (key.Key == ConsoleKey.Enter || char.ToLowerInvariant(key.KeyChar) == 'g') return ExitChoice.Keep;
            if (char.ToLowerInvariant(key.KeyChar) == 't') return ExitChoice.StopAll;
            if (key.Key == ConsoleKey.Escape) return ExitChoice.Cancel;
        }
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
