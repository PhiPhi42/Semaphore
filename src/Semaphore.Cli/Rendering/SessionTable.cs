using Semaphore.Core.Sessions;
using Spectre.Console;

namespace Semaphore.Cli.Rendering;

public static class SessionTable
{
    /// <summary>Largeur minimale du terminal pour afficher la colonne « dernière question » (sinon Spectre réduit le tableau à « … »).</summary>
    public const int QuestionColumnMinWidth = 112;

    /// <summary>Largeur de la colonne question adaptée à la largeur du terminal ; 0 = colonne masquée.</summary>
    public static int QuestionWidthFor(int terminalWidth) =>
        terminalWidth < QuestionColumnMinWidth ? 0 : Math.Clamp(terminalWidth - 100, 16, 70);

    /// <summary>Tableau des sessions ; <paramref name="selectedId"/> met une ligne en évidence (tableau de bord). <paramref name="questionWidth"/> = 0 masque la dernière question.</summary>
    public static Table Build(IReadOnlyList<SessionView> sessions, string? selectedId = null, int questionWidth = 40)
    {
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
        table.AddColumn(new TableColumn("session").NoWrap());
        table.AddColumn(new TableColumn("état").NoWrap());
        table.AddColumn(new TableColumn("lieu").NoWrap());
        table.AddColumn(new TableColumn("contexte").NoWrap());
        table.AddColumn(new TableColumn("tokens").RightAligned().NoWrap());
        table.AddColumn(new TableColumn("agents").RightAligned().NoWrap());
        if (questionWidth > 0) table.AddColumn(new TableColumn("dernière question"));

        if (sessions.Count == 0)
        {
            table.AddRow(questionWidth > 0 ? ["[grey]Aucune session.[/]", "", "", "", "", "", ""] : ["[grey]Aucune session.[/]", "", "", "", "", ""]);
            return table;
        }

        foreach (var s in sessions)
        {
            var selected = s.Id == selectedId;
            var marker = selected ? "[bold blue]▶[/] " : "  ";
            var name = $"{Fmt.Safe(s.Name, 24)} [grey]{s.Id}[/]";
            var cells = new List<string>
            {
                marker + (selected ? $"[bold]{name}[/]" : name),
                Fmt.State(s.State),
                Fmt.Place(s),
                Fmt.Context(s),
                Fmt.Tokens(s.Tokens.Fresh),
                Fmt.Agents(s)
            };
            if (questionWidth > 0) cells.Add(s.LastQuestion is null ? "[grey]-[/]" : Fmt.Safe(s.LastQuestion, questionWidth));
            table.AddRow(cells.ToArray());
        }
        return table;
    }
}
