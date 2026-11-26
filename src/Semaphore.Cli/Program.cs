using Microsoft.Extensions.DependencyInjection;
using Semaphore.Cli;
using Semaphore.Cli.Commands;
using Semaphore.Cli.Dashboard;
using Semaphore.Cli.Infrastructure;
using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Core.Usage;
using Spectre.Console;
using Spectre.Console.Cli;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var services = new ServiceCollection();
services.AddSingleton(SemOptions.FromEnvironment());
services.AddSingleton(ClaudePaths.Default());
services.AddSingleton(TimeProvider.System);
services.AddSingleton<IProcessRunner, ProcessRunner>();
services.AddSingleton<ITmux, Tmux>();
services.AddSingleton<IProcessTable, PsProcessTable>();
services.AddSingleton<SessionFileReader>();
services.AddSingleton<AgentsClient>();
services.AddSingleton<TranscriptLocator>();
services.AddSingleton<TranscriptCache>();
services.AddSingleton<SubagentReader>();
services.AddSingleton<JobStateReader>();
services.AddSingleton<SessionCatalog>();
services.AddSingleton<TrustChecker>();
services.AddSingleton<SessionLauncher>();
services.AddSingleton(new WindowLock(ClaudePaths.DefaultCacheDir()));
services.AddSingleton(sp => new ControlPost(sp.GetRequiredService<ITmux>(), sp.GetRequiredService<SemOptions>(), DashboardCommandLine.Build()));
services.AddSingleton<SessionActions>();
services.AddSingleton(sp => new UsageIndex(sp.GetRequiredService<ClaudePaths>(), sp.GetRequiredService<TimeProvider>(), ClaudePaths.DefaultCacheDir()));
services.AddSingleton<DetailRenderer>();
services.AddSingleton(new PreferencesStore(ClaudePaths.DefaultCacheDir()));

var app = new CommandApp<DashboardCommand>(new TypeRegistrar(services));
app.Configure(config =>
{
    config.SetApplicationName("sem");
    config.SetApplicationVersion(AppInfo.Version);
    config.SetHelpProvider(new SemHelpProvider(config.Settings));
    config.AddCommand<DashboardCommand>("dashboard").IsHidden().WithDescription("Tableau de bord (usage interne : fenêtre 0 de tmux).");
    config.AddCommand<LsCommand>("ls").WithDescription("Liste les sessions Claude Code.");
    config.AddCommand<ShowCommand>("show").WithDescription("Détail d'une session : questions, contexte, tokens par tour, agents.");
    config.AddCommand<AgentsCommand>("agents").WithDescription("Sous-agents d'une session.");
    config.AddCommand<UsageCommand>("usage").WithDescription("Usage global (5 h, jour, 7 jours) par modèle.");
    config.AddCommand<NewCommand>("new").WithDescription("Lance une nouvelle session dans une fenêtre tmux.");
    config.AddCommand<GoCommand>("go").WithDescription("Bascule sur une session (la rouvre au besoin).");
    config.AddCommand<SendCommand>("send").WithDescription("Envoie un message à une session tmux.");
    config.AddCommand<CompactCommand>("compact").WithDescription("Envoie /compact à une session.");
    config.AddCommand<CloseCommand>("close").WithDescription("Ferme une session (bg : claude stop ; tmux : /exit), avec confirmation.");
    config.AddCommand<ClearCommand>("clear").WithDescription("Envoie /clear à une session (avec confirmation).");

    config.SetExceptionHandler((ex, _) =>
    {
        if (ex is SemException)
        {
            AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
        AnsiConsole.WriteException(ex, ExceptionFormats.ShortenEverything);
        return 2;
    });
});

return app.Run(args);
