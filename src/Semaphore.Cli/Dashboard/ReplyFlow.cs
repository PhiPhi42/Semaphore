using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Hooks;
using Semaphore.Core.Sessions;
using Semaphore.Core.Transcripts;
using Spectre.Console;

namespace Semaphore.Cli.Dashboard;

/// <summary>Issue d'une réponse depuis le tableau de bord.</summary>
public enum ReplyOutcome
{
    /// <summary>Rien de plus à faire (réponse envoyée, ou annulée).</summary>
    Done,

    /// <summary>L'utilisateur veut répondre dans la session elle-même (question complexe, « Autre »).</summary>
    OpenSession
}

/// <summary>
/// Réponses depuis le tableau de bord (touche <c>r</c>) : choix d'une option d'une question <c>AskUserQuestion</c>, oui/non à une demande de permission,
/// et ouverture d'un artefact (touche <c>o</c>). L'envoi des touches (et la relecture juste avant) est fait par <see cref="SessionActions"/>.
/// </summary>
public sealed class ReplyFlow
{
    private const string CancelLabel = "(annuler)";
    private const string OpenLabel = "(ouvrir la session pour répondre autrement)";

    private readonly SessionActions _actions;
    private readonly IUrlOpener _opener;

    public ReplyFlow(SessionActions actions, IUrlOpener opener)
    {
        _actions = actions;
        _opener = opener;
    }

    /// <summary>La session a une question à choix ou une demande de permission à laquelle répondre d'ici.</summary>
    public static bool CanReply(SessionView session) => session.Choice != null || session.Request is { Kind: PendingKind.Permission };

    public ReplyOutcome Reply(SessionView session)
    {
        if (session.Choice is { } choice) return ReplyChoice(session, choice);
        if (session.Request is { Kind: PendingKind.Permission } request) return ReplyPermission(session, request);
        AnsiConsole.MarkupLine("[yellow]Rien à répondre pour cette session[/] (r : question à choix ou demande de permission).");
        Thread.Sleep(900);
        return ReplyOutcome.Done;
    }

    // ---- question à choix --------------------------------------------------------------------------------------------

    private ReplyOutcome ReplyChoice(SessionView session, PendingChoice choice)
    {
        AnsiConsole.Clear();
        AnsiConsole.MarkupLine($"[bold]{Fmt.Safe(session.Name)}[/] pose une question" + (choice.Header is { Length: > 0 } h ? $" [grey]({Fmt.Safe(h, 40)})[/]" : "") + " :");
        AnsiConsole.MarkupLine($"[yellow]{Fmt.Safe(choice.Question, 600)}[/]");
        AnsiConsole.WriteLine();

        if (!choice.IsSupported)
        {
            AnsiConsole.MarkupLine(choice.QuestionCount > 1
                ? $"[yellow]{choice.QuestionCount} questions d'un coup[/] : elles ne se répondent pas d'ici."
                : choice.MultiSelect ? "[yellow]Choix multiple[/] : il ne se répond pas d'ici." : "[yellow]Question hors du cas simple[/] : elle ne se répond pas d'ici.");
            return AnsiConsole.Confirm("Ouvrir la session pour y répondre ?", defaultValue: true) ? ReplyOutcome.OpenSession : ReplyOutcome.Done;
        }

        var labels = choice.Options.Select((o, i) => OptionLabel(i + 1, o)).ToList();
        var picked = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("Ta réponse (la première option est sélectionnée par défaut dans Claude Code)")
            .PageSize(12)
            .AddChoices([.. labels, OpenLabel, CancelLabel]));
        if (picked == CancelLabel) return ReplyOutcome.Done;
        if (picked == OpenLabel) return ReplyOutcome.OpenSession;

        var number = labels.IndexOf(picked) + 1;
        Report(() => _actions.AnswerChoice(session, number));
        return ReplyOutcome.Done;
    }

    private static string OptionLabel(int number, AskOption option) =>
        $"{number}. {Fmt.Safe(option.Label, 70)}" + (string.IsNullOrWhiteSpace(option.Description) ? "" : $" [grey]— {Fmt.Safe(option.Description, 80)}[/]");

    // ---- demande de permission ---------------------------------------------------------------------------------------

    private ReplyOutcome ReplyPermission(SessionView session, PendingRequest request)
    {
        const string yes = "Oui : envoie Entrée (option sélectionnée par défaut dans Claude Code : « Oui »)";
        const string no = "Non : envoie Échap (annule la demande)";

        AnsiConsole.Clear();
        AnsiConsole.MarkupLine($"[bold]{Fmt.Safe(session.Name)}[/] demande une autorisation :");
        // Le détail est affiché en entier (il se replie sur plusieurs lignes) : « Oui » n'est proposé que si l'outil est connu, le détail complet et visible en entier.
        var detail = request.Detail ?? "";
        AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(request.Tool ?? "?")}[/] {Markup.Escape(detail)}");
        AnsiConsole.WriteLine();
        var answerable = request.CanAnswerHere && FitsOnScreen(detail);
        if (!answerable)
            AnsiConsole.MarkupLine("[yellow]Outil ou détail qui ne s'affiche pas en entier[/] : cette demande ne se répond pas d'ici (ni oui ni non à l'aveugle).");

        // « Annuler » en premier : valider d'emblée avec Entrée ne doit jamais autoriser quoi que ce soit.
        var picked = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("Ta réponse")
            .AddChoices(answerable ? [CancelLabel, yes, no, OpenLabel] : [CancelLabel, OpenLabel]));
        if (picked == CancelLabel) return ReplyOutcome.Done;
        if (picked == OpenLabel) return ReplyOutcome.OpenSession;

        Report(() => _actions.AnswerPermission(session, allow: picked == yes));
        return ReplyOutcome.Done;
    }

    /// <summary>Le texte tient dans l'espace restant de l'écran (hauteur moins l'en-tête et le menu) : sinon une partie de la commande serait cachée.</summary>
    private static bool FitsOnScreen(string text)
    {
        try
        {
            return text.Length <= Math.Max(1, Console.WindowHeight - 12) * Math.Max(20, Console.WindowWidth - 2);
        }
        catch (IOException)
        {
            return text.Length <= 400;
        }
    }

    // ---- artefacts ---------------------------------------------------------------------------------------------------

    /// <summary>Liste les artefacts de la session et ouvre celui qui est choisi dans le navigateur.</summary>
    public void OpenArtifact(SessionView session)
    {
        if (session.Artifacts.Count == 0)
        {
            AnsiConsole.MarkupLine($"[yellow]Aucun artefact claude.ai dans la session {Fmt.Safe(session.Name)}.[/]");
            Thread.Sleep(900);
            return;
        }

        AnsiConsole.Clear();
        AnsiConsole.MarkupLine($"Artefacts de [bold]{Fmt.Safe(session.Name)}[/] ({session.Artifacts.Count})");
        var labels = session.Artifacts.Select(ArtifactLabel).ToList();
        var picked = AnsiConsole.Prompt(new SelectionPrompt<string>().Title("Ouvrir dans le navigateur").PageSize(12).AddChoices([.. labels, CancelLabel]));
        if (picked == CancelLabel) return;

        var link = session.Artifacts[labels.IndexOf(picked)];
        Report(() =>
        {
            _opener.Open(link.Url);
            return $"Ouverture de {link.Label} dans le navigateur.";
        });
    }

    private static string ArtifactLabel(ArtifactLink link) =>
        link.Title is { Length: > 0 } ? $"{Fmt.Safe(link.Title, 60)} [grey]{Fmt.Safe(link.Id, 24)}[/]" : Fmt.Safe(link.Id, 60);

    // ---- commun ------------------------------------------------------------------------------------------------------

    /// <summary>Exécute l'action et affiche son résultat ; une erreur de sem (question disparue, panneau absent…) s'affiche sans rien envoyer.</summary>
    private static void Report(Func<string> action)
    {
        try
        {
            AnsiConsole.MarkupLine($"[green]✓[/] {Fmt.Safe(action())}");
        }
        catch (SemException ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ {Fmt.Safe(ex.Message)}[/]");
            Thread.Sleep(1500);
            return;
        }
        Thread.Sleep(900);
    }
}
