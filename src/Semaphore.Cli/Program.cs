using Microsoft.Extensions.DependencyInjection;
using Semaphore.Cli;
using Semaphore.Cli.Commands;
using Semaphore.Cli.Dashboard;
using Semaphore.Cli.Infrastructure;
using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Host;
using Semaphore.Core.Hooks;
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

// « sem hook <événement> » (hooks PermissionRequest / Notification de Claude Code) : même chemin rapide. Il ne dépend que de stdin et de fichiers, n'écrit rien
// sur stdout (aucune décision pour Claude Code), ne bloque jamais et renvoie toujours 0.
if (args.Length >= 2 && args[0] == "hook" && !args.Skip(1).Any(a => a is "-h" or "--help"))
    return HookRunner.Run(args[1], Console.OpenStandardInput());

Console.OutputEncoding = System.Text.Encoding.UTF8;

var services = new ServiceCollection();
services.AddSingleton(SemOptions.FromEnvironment());
services.AddSingleton(ClaudePaths.Default());
services.AddSingleton(TimeProvider.System);
services.AddSingleton<IProcessRunner, ProcessRunner>();
// Hébergement des sessions : tmux ou hôte natif (SEM_BACKEND, sinon préférence « sem backend », sinon Windows → natif, ailleurs → tmux).
var preferences = new PreferencesStore(ClaudePaths.DefaultCacheDir());
var backend = BackendSelection.Resolve(Environment.GetEnvironmentVariable(BackendSelection.EnvironmentVariable), preferences.Load().Backend, OperatingSystem.IsWindows());
services.AddSingleton(backend);
services.AddSingleton(preferences);
if (OperatingSystem.IsWindows()) services.AddSingleton<IProcessTable, WindowsProcessTable>();
else services.AddSingleton<IProcessTable, PsProcessTable>();
if (backend.Kind == BackendKind.Native)
{
    // L'hôte natif est lancé à la demande (« sem host »), le tableau de bord tourne dans le terminal de l'utilisateur (pas de poste de pilotage).
    // Panneau d'attache : le catalogue dépend du backend, on ne le résout qu'à la première collecte (fil de fond de l'attache).
    services.AddSingleton<ISessionBackend>(sp =>
        NativeSessionBackend.ForUser(HostCommandLine.Build(HostPaths.For()), terminal: new ConsoleAttachTerminal(),
            panel: new AttachPanel(targets => sp.GetRequiredService<SessionCatalog>().LoadForTargets(targets), sp.GetRequiredService<RateLimitStore>(), preferences, TimeProvider.System,
                usage: () => sp.GetRequiredService<UsageIndex>().Compute(), offscreen: new OffscreenRenderer(AnsiConsole.Console))));
}
else if (OperatingSystem.IsWindows())
{
    services.AddSingleton<ISessionBackend>(_ => new UnavailableSessionBackend(UnavailableSessionBackend.TmuxOnWindowsReason));
}
else
{
    services.AddSingleton<ITmux, Tmux>();
    services.AddSingleton<ISessionBackend>(sp => new TmuxSessionBackend(sp.GetRequiredService<ITmux>()));
}
services.AddSingleton<SessionFileReader>();
services.AddSingleton<AgentsClient>();
services.AddSingleton<TranscriptLocator>();
services.AddSingleton<TranscriptCache>();
services.AddSingleton<SubagentReader>();
services.AddSingleton<JobStateReader>();
services.AddSingleton(new PendingStore(PendingStore.DirectoryIn(ClaudePaths.DefaultCacheDir())));
services.AddSingleton<SessionCatalog>(sp => new SessionCatalog(
    sp.GetRequiredService<SessionFileReader>(), sp.GetRequiredService<AgentsClient>(), sp.GetRequiredService<ISessionBackend>(), sp.GetRequiredService<IProcessTable>(),
    sp.GetRequiredService<TranscriptLocator>(), sp.GetRequiredService<TranscriptCache>(), sp.GetRequiredService<SubagentReader>(), sp.GetRequiredService<SemOptions>(),
    sp.GetRequiredService<JobStateReader>(), sp.GetRequiredService<PendingStore>()));
services.AddSingleton<IPendingProbe>(sp => sp.GetRequiredService<SessionCatalog>());
services.AddSingleton<IUrlOpener, UrlOpener>();
services.AddSingleton<ReplyFlow>();
services.AddSingleton<TrustChecker>();
services.AddSingleton<SessionLauncher>();
services.AddSingleton(new WindowLock(ClaudePaths.DefaultCacheDir()));
services.AddSingleton(new RateLimitStore(ClaudePaths.DefaultCacheDir()));
services.AddSingleton(sp => new ControlPost(sp.GetRequiredService<ISessionBackend>(), sp.GetRequiredService<SemOptions>(),
    backend.Kind == BackendKind.Tmux ? DashboardCommandLine.Build() : null));
services.AddSingleton<SessionActions>();
services.AddSingleton(sp => new UsageIndex(sp.GetRequiredService<ClaudePaths>(), sp.GetRequiredService<TimeProvider>(), ClaudePaths.DefaultCacheDir()));
services.AddSingleton<DetailRenderer>();

var app = new CommandApp<DashboardCommand>(new TypeRegistrar(services));
app.Configure(config =>
{
    config.SetApplicationName("sem");
    config.SetApplicationVersion(AppInfo.Version);
    config.SetHelpProvider(new SemHelpProvider(config.Settings));
    config.AddCommand<DashboardCommand>("dashboard").IsHidden().WithDescription("Tableau de bord (usage interne : fenêtre 0 de tmux, ou terminal courant en backend natif).");
    config.AddCommand<HostCommand>("host").IsHidden().WithDescription("Hôte de sessions natif (usage interne : démarré à la demande).");
    config.AddCommand<StopCommand>("stop").WithDescription("Arrête l'hôte de sessions natif et ses sessions (= sem host stop ; à faire avant dotnet tool update).");
    config.AddCommand<BackendCommand>("backend").WithDescription("Affiche ou choisit l'hébergement des sessions (tmux ou native).");
    config.AddCommand<SetupCommand>("setup").WithDescription("Configure Claude Code pour sem dans settings.json (ligne d'état, hooks permission/notification), après accord ; --remove pour retirer.");
    config.AddCommand<HookCommand>("hook").IsHidden().WithDescription("Hook de Claude Code (PermissionRequest, Notification) : usage interne, installé par sem setup.");
    config.AddCommand<NotificationsCommand>("notifications").WithDescription("Active ou coupe les notifications système des demandes de permission et attentes (on / off).");
    config.AddCommand<StatusLineCommand>("statusline").WithDescription("Ligne d'état de Claude Code : enregistre les limites du forfait (--install : bloc à ajouter à settings.json).");
    config.AddCommand<LsCommand>("ls").WithDescription("Liste les sessions Claude Code.");
    config.AddCommand<ShowCommand>("show").WithDescription("Détail d'une session : questions, contexte, tokens par tour, agents.");
    config.AddCommand<AgentsCommand>("agents").WithDescription("Sous-agents d'une session.");
    config.AddCommand<UsageCommand>("usage").WithDescription("Usage global (5 h, jour, 7 jours) par modèle.");
    config.AddCommand<NewCommand>("new").WithDescription("Lance une nouvelle session (fenêtre tmux ou hôte natif).");
    config.AddCommand<GoCommand>("go").WithDescription("Bascule sur une session (la rouvre au besoin).");
    config.AddCommand<SendCommand>("send").WithDescription("Envoie un message à une session lancée par sem.");
    config.AddCommand<CompactCommand>("compact").WithDescription("Envoie /compact à une session.");
    config.AddCommand<CloseCommand>("close").WithDescription("Ferme une session (bg : claude stop ; sinon : /exit), avec confirmation.");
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
