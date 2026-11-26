namespace Semaphore.Core.Terminal;

public static class TmuxPaneExtensions
{
    public const string DashboardRole = "dashboard";

    public static bool IsDashboard(this TmuxPane pane) => pane.SemRole == DashboardRole;

    /// <summary>Panneaux des sessions Claude : la fenêtre du tableau de bord (<c>@sem-role</c>) est exclue.</summary>
    public static IReadOnlyList<TmuxPane> SessionPanes(this ITmux tmux) => tmux.ListPanes().Where(p => p.SemRole is null).ToList();
}

/// <summary>
/// Poste de pilotage : le tableau de bord vit dans la fenêtre 0 de la session tmux de Sémaphore (jamais plus d'un).
/// Créé au besoin ; une fenêtre déjà en index 0 est déplacée, jamais fermée ; un panneau mort est relancé.
/// </summary>
public sealed class ControlPost
{
    public const string WindowName = "Tableau de bord";

    private readonly ITmux _tmux;
    private readonly SemOptions _options;
    private readonly IReadOnlyList<string>? _dashboardCommand;

    /// <param name="dashboardCommand">Commande interne qui lance le tableau de bord (null : poste de pilotage indisponible).</param>
    public ControlPost(ITmux tmux, SemOptions options, IReadOnlyList<string>? dashboardCommand)
    {
        _tmux = tmux;
        _options = options;
        _dashboardCommand = dashboardCommand;
    }

    public bool Enabled => _dashboardCommand is { Count: > 0 } && _tmux.IsAvailable;

    /// <summary>Garantit l'existence d'un tableau de bord vivant en fenêtre 0 ; renvoie sa cible <c>session:0</c>.</summary>
    public string EnsureDashboardWindow()
    {
        if (!Enabled) throw new SemException("Le poste de pilotage nécessite tmux.");
        var session = _options.TmuxSession;
        var panes = _tmux.ListPanes().Where(p => p.Session == session).ToList();

        var dashboards = panes.Where(p => p.IsDashboard()).ToList();
        if (dashboards.FirstOrDefault(p => !p.Dead) is { } live) return live.WindowTarget;
        if (dashboards.FirstOrDefault() is { } dead)
        {
            _tmux.RespawnPane(dead.PaneId); // panneau mort (remain-on-exit) : on relance sa commande, sans nouvelle fenêtre
            return dead.WindowTarget;
        }

        var target = $"{session}:0";
        if (!_tmux.HasSession(session))
        {
            target = _tmux.CreateWindow(session, WindowName, Home(), _dashboardCommand!);
            if (!target.EndsWith(":0", StringComparison.Ordinal)) // base-index 1 dans la configuration de tmux
            {
                _tmux.MoveWindow(target, $"{session}:0");
                target = $"{session}:0";
            }
        }
        else
        {
            // L'index 0 est pris par une autre fenêtre : on la déplace d'abord vers un index libre.
            var used = panes.Select(p => p.WindowIndex).ToHashSet();
            if (used.Contains(0))
            {
                var free = 1;
                while (used.Contains(free)) free++;
                _tmux.MoveWindow($"{session}:0", $"{session}:{free}");
            }
            target = _tmux.CreateWindow(session, WindowName, Home(), _dashboardCommand!, index: 0);
        }
        _tmux.SetWindowOption(target, "@sem-role", TmuxPaneExtensions.DashboardRole);
        return target;
    }

    /// <summary>Ouvre le poste de pilotage : le crée au besoin puis y va (switch-client dans tmux, sinon attach).</summary>
    public void Open()
    {
        var target = EnsureDashboardWindow();
        _tmux.Go(target);
    }

    private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
