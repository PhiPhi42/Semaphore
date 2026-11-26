using Semaphore.Core.Sessions;
using Spectre.Console;

namespace Semaphore.Cli.Rendering;

public static class SessionTable
{
    /// <summary>Tableau des sessions ; <paramref name="selectedId"/> met une ligne en évidence (tableau de bord).</summary>
    public static Table Build(IReadOnlyList<SessionView> sessions, string? selectedId = null, int questionWidth = 40)
    {
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
        table.AddColumn(new TableColumn("session").NoWrap());
        table.AddColumn(new TableColumn("état").NoWrap());
        table.AddColumn(new TableColumn("lieu").NoWrap());
        table.AddColumn(new TableColumn("contexte").NoWrap());
        table.AddColumn(new TableColumn("tokens").RightAligned().NoWrap());
        table.AddColumn(new TableColumn("agents").RightAligned().NoWrap());
        table.AddColumn(new TableColumn("dernière question"));

        if (sessions.Count == 0)
        {
            table.AddRow("[grey]Aucune session.[/]", "", "", "", "", "", "");
            return table;
        }

        foreach (var s in sessions)
        {
            var selected = s.Id == selectedId;
            var marker = selected ? "[bold blue]▶[/] " : "  ";
            var name = $"{Fmt.Safe(s.Name, 24)} [grey]{s.Id}[/]";
            table.AddRow(
                marker + (selected ? $"[bold]{name}[/]" : name),
                Fmt.State(s.State),
                Fmt.Place(s),
                Fmt.Context(s),
                Fmt.Tokens(s.Tokens.Fresh),
                Fmt.Agents(s),
                s.LastQuestion is null ? "[grey]-[/]" : Fmt.Safe(s.LastQuestion, questionWidth));
        }
        return table;
    }
}
