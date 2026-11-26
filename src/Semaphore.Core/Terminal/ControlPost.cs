namespace Semaphore.Core.Terminal;

public static class TmuxPaneExtensions
{
    public const string DashboardRole = "dashboard";

    /// <summary>Rôle posé sur la fenêtre du tableau de bord, avec la version qui l'a lancé (« dashboard@0.6.2 »).</summary>
    public static string DashboardRoleFor(string version) => $"{DashboardRole}@{version}";

    public static bool IsDashboard(this TmuxPane pane) =>
        pane.SemRole is { } role && (role == DashboardRole || role.StartsWith(DashboardRole + "@", StringComparison.Ordinal));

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
        var existing = dashboards.FirstOrDefault(p => !p.Dead) ?? dashboards.FirstOrDefault();
        if (existing is not null)
        {
            // Panneau mort (remain-on-exit), ou tableau de bord lancé par une autre version de sem (mise à jour de l'outil) :
            // on relance sa commande dans la même fenêtre, sans en créer une nouvelle.
            if (existing.Dead || existing.SemRole != CurrentRole)
            {
                _tmux.RespawnPane(existing.PaneId);
                _tmux.SetWindowOption(existing.WindowTarget, "@sem-role", CurrentRole);
            }
            return existing.WindowTarget;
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
        _tmux.SetWindowOption(target, "@sem-role", CurrentRole);
        return target;
    }

    /// <summary>Version de l'outil installé (celle de l'assembly), inscrite dans le rôle de la fenêtre du tableau de bord.</summary>
    private static string CurrentRole { get; } = TmuxPaneExtensions.DashboardRoleFor(
        typeof(ControlPost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");

    /// <summary>Ouvre le poste de pilotage : le crée au besoin puis y va (switch-client dans tmux, sinon attach).</summary>
    public void Open()
    {
        var target = EnsureDashboardWindow();
        _tmux.Go(target);
    }

    private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
