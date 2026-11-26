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

// « sem statusline » est appelé très souvent par Claude Code : chemin rapide, sans construire l'application (hors --install / aide).
if (args.Length > 0 && args[0] == "statusline" && !args.Skip(1).Any(a => a is "--install" or "-h" or "--help"))
    return StatusLine.Run(Console.OpenStandardInput(), Console.Out, new RateLimitStore(ClaudePaths.DefaultCacheDir()), DateTimeOffset.UtcNow);

Console.OutputEncoding = System.Text.Encoding.UTF8;

var services = new ServiceCollection();
services.AddSingleton(SemOptions.FromEnvironment());
services.AddSingleton(ClaudePaths.Default());
services.AddSingleton(TimeProvider.System);
services.AddSingleton<IProcessRunner, ProcessRunner>();
// Hébergement des sessions et lecture des processus selon la plateforme. Sous Windows, aucun hôte de sessions pour l'instant
// (lot W2) : les commandes de lecture fonctionnent, les actions échouent avec un message clair.
if (OperatingSystem.IsWindows())
{
    services.AddSingleton<IProcessTable, WindowsProcessTable>();
    services.AddSingleton<ISessionBackend>(_ => new UnavailableSessionBackend());
}
else
{
    services.AddSingleton<ITmux, Tmux>();
    services.AddSingleton<IProcessTable, PsProcessTable>();
    services.AddSingleton<ISessionBackend>(sp => new TmuxSessionBackend(sp.GetRequiredService<ITmux>()));
}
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
services.AddSingleton(new RateLimitStore(ClaudePaths.DefaultCacheDir()));
services.AddSingleton(sp => new ControlPost(sp.GetRequiredService<ISessionBackend>(), sp.GetRequiredService<SemOptions>(), DashboardCommandLine.Build()));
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
    config.AddCommand<HostCommand>("host").IsHidden().WithDescription("Hôte de sessions natif (usage interne : démarré à la demande).");
    config.AddCommand<StatusLineCommand>("statusline").WithDescription("Ligne d'état de Claude Code : enregistre les limites du forfait (--install : bloc à ajouter à settings.json).");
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
