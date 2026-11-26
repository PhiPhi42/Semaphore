using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Cli.Help;
using Spectre.Console.Rendering;

namespace Semaphore.Cli.Infrastructure;

/// <summary>Aide standard de Spectre, avec la version de sem en bas.</summary>
public sealed class SemHelpProvider : HelpProvider
{
    public SemHelpProvider(ICommandAppSettings settings) : base(settings)
    {
    }

    public override IEnumerable<IRenderable> GetFooter(ICommandModel model, ICommandInfo? command)
    {
        foreach (var line in base.GetFooter(model, command)) yield return line;
        yield return new Markup($"[grey]sem {AppInfo.Version}[/]");
        yield return Text.NewLine;
    }
}
