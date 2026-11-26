namespace Semaphore.Core.Terminal;

/// <summary>Rôle du tableau de bord vu depuis les panneaux tmux bruts (le reste passe par <see cref="HostedSessionExtensions"/>).</summary>
public static class TmuxPaneExtensions
{
    public static string DashboardRoleFor(string version) => HostedSessionExtensions.DashboardRoleFor(version);

    public static bool IsDashboard(this TmuxPane pane) => TmuxSessionBackend.ToHosted(pane).IsDashboard();
}

/// <summary>
/// Poste de pilotage : le tableau de bord vit dans la fenêtre 0 de la session tmux de Sémaphore (jamais plus d'un).
/// Créé au besoin ; une fenêtre déjà en index 0 est déplacée, jamais fermée ; un panneau mort est relancé.
/// Ce poste suit le modèle tmux (cibles <c>session:index</c>) : l'hôte natif aura le sien (lot W3).
/// </summary>
public sealed class ControlPost
{
    public const string WindowName = "Tableau de bord";

    private readonly ISessionBackend _backend;
    private readonly SemOptions _options;
    private readonly IReadOnlyList<string>? _dashboardCommand;

    /// <param name="dashboardCommand">Commande interne qui lance le tableau de bord (null : poste de pilotage indisponible).</param>
    public ControlPost(ISessionBackend backend, SemOptions options, IReadOnlyList<string>? dashboardCommand)
    {
        _backend = backend;
        _options = options;
        _dashboardCommand = dashboardCommand;
    }

    public bool Enabled => _dashboardCommand is { Count: > 0 } && _backend.IsAvailable;

    /// <summary>Garantit l'existence d'un tableau de bord vivant en fenêtre 0 ; renvoie sa cible <c>session:0</c>.</summary>
    public string EnsureDashboardWindow()
    {
        if (!Enabled) throw new SemException("Le poste de pilotage nécessite tmux.");
        var session = _options.TmuxSession;
        var panes = _backend.List().Where(p => p.Group == session).ToList();

        var dashboards = panes.Where(p => p.IsDashboard()).ToList();
        var existing = dashboards.FirstOrDefault(p => !p.Exited) ?? dashboards.FirstOrDefault();
        if (existing is not null)
        {
            // Panneau mort (remain-on-exit), ou tableau de bord lancé par une autre version de sem (mise à jour de l'outil) :
            // on relance sa commande dans la même fenêtre, sans en créer une nouvelle.
            if (existing.Exited || existing.Role != CurrentRole)
            {
                _backend.Restart(existing.Id);
                _backend.SetMetadata(existing.Target, HostedMetadata.Role, CurrentRole);
            }
            return existing.Target;
        }

        var target = $"{session}:0";
        if (!_backend.GroupExists(session))
        {
            target = _backend.Create(new HostedSessionSpec(session, WindowName, Home(), _dashboardCommand!));
            if (!target.EndsWith(":0", StringComparison.Ordinal)) // base-index 1 dans la configuration de tmux
            {
                _backend.Move(target, $"{session}:0");
                target = $"{session}:0";
            }
        }
        else
        {
            // L'index 0 est pris par une autre fenêtre : on la déplace d'abord vers un index libre.
            var used = panes.Select(p => p.Position).ToHashSet();
            if (used.Contains(0))
            {
                var free = 1;
                while (used.Contains(free)) free++;
                _backend.Move($"{session}:0", $"{session}:{free}");
            }
            target = _backend.Create(new HostedSessionSpec(session, WindowName, Home(), _dashboardCommand!, Position: 0));
        }
        _backend.SetMetadata(target, HostedMetadata.Role, CurrentRole);
        return target;
    }

    /// <summary>Version de l'outil installé (celle de l'assembly), inscrite dans le rôle de la fenêtre du tableau de bord.</summary>
    private static string CurrentRole { get; } = HostedSessionExtensions.DashboardRoleFor(
        typeof(ControlPost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");

    /// <summary>Ouvre le poste de pilotage : le crée au besoin puis y va (switch-client dans tmux, sinon attach).</summary>
    public void Open()
    {
        var target = EnsureDashboardWindow();
        _backend.Go(target);
    }

    private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
