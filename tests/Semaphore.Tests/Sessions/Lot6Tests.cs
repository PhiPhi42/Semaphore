using System.Text.Json;
using Semaphore.Cli.Dashboard;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Sessions;

public class ControlPostTests
{
    private static readonly string[] Command = ["env", "SEM_TMUX_SESSION=sem", "/usr/local/bin/sem", "dashboard", "--inner"];
    private static readonly string Role = TmuxPaneExtensions.DashboardRoleFor(typeof(ControlPost).Assembly.GetName().Version!.ToString(3));
    private readonly FakeTmux _tmux = new();

    private ControlPost Post(IReadOnlyList<string>? command = null) =>
        new(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, command ?? Command);

    private static TmuxPane P(int index, string window = "w", string? role = null, bool dead = false) =>
        new("sem", index, window, "%" + index, 100 + index, "x", Dead: dead, SemRole: role);

    [Fact]
    public void Sans_session_tmux_le_tableau_de_bord_est_cree_en_fenetre_0_avec_son_role()
    {
        _tmux.NextTarget = "sem:0";

        var target = Post().EnsureDashboardWindow();

        Assert.Equal("sem:0", target);
        var created = Assert.Single(_tmux.Created);
        Assert.Equal(("sem", "Tableau de bord"), (created.Session, created.Name));
        Assert.Equal(Command, created.Command);
        Assert.Contains(("sem:0", "@sem-role", Role), _tmux.WindowOptions);
        Assert.Empty(_tmux.Moves);
    }

    [Fact]
    public void Avec_base_index_1_la_premiere_fenetre_est_deplacee_en_0()
    {
        _tmux.NextTarget = "sem:1";

        var target = Post().EnsureDashboardWindow();

        Assert.Equal("sem:0", target);
        Assert.Equal([("sem:1", "sem:0")], _tmux.Moves);
        Assert.Contains(("sem:0", "@sem-role", Role), _tmux.WindowOptions);
    }

    [Fact]
    public void Une_fenetre_en_index_0_est_deplacee_jamais_fermee_puis_le_tableau_de_bord_prend_l_index_0()
    {
        _tmux.Panes.Add(P(0, "zsh"));
        _tmux.Panes.Add(P(1, "Game"));

        var target = Post().EnsureDashboardWindow();

        Assert.Equal("sem:0", target);
        Assert.Equal(["move:sem:0->sem:2", "create:0:Tableau de bord"], _tmux.Operations); // premier index libre : 2
        Assert.Empty(_tmux.Killed);
        Assert.Contains(("sem:0", "@sem-role", Role), _tmux.WindowOptions);
    }

    [Fact]
    public void Index_0_libre_creation_sans_deplacement()
    {
        _tmux.Panes.Add(P(3, "Game"));

        Post().EnsureDashboardWindow();

        Assert.Equal(["create:0:Tableau de bord"], _tmux.Operations);
    }

    [Fact]
    public void Un_tableau_de_bord_vivant_est_reutilise_il_n_y_en_a_jamais_deux()
    {
        _tmux.Panes.Add(P(0, "Tableau de bord", role: Role));
        _tmux.Panes.Add(P(1, "Game"));

        var first = Post().EnsureDashboardWindow();
        var second = Post().EnsureDashboardWindow();

        Assert.Equal(["sem:0", "sem:0"], [first, second]);
        Assert.Empty(_tmux.Created);
        Assert.Empty(_tmux.Moves);
        Assert.Empty(_tmux.Respawned);
    }

    [Theory]
    [InlineData("dashboard")]          // tableau de bord d'avant la 0.6.2 (rôle sans version)
    [InlineData("dashboard@0.0.1")]    // tableau de bord lancé par une autre version de sem
    public void Un_tableau_de_bord_d_une_autre_version_est_relance_dans_la_meme_fenetre(string oldRole)
    {
        _tmux.Panes.Add(P(0, "Tableau de bord", role: oldRole));

        var target = Post().EnsureDashboardWindow();

        Assert.Equal("sem:0", target);
        Assert.Equal(["%0"], _tmux.Respawned);
        Assert.Contains(("sem:0", "@sem-role", Role), _tmux.WindowOptions);
        Assert.Empty(_tmux.Created);
        Assert.Empty(_tmux.Killed);
    }

    [Fact]
    public void Un_panneau_mort_est_relance_au_lieu_de_creer_une_fenetre()
    {
        _tmux.Panes.Add(P(0, "Tableau de bord", role: "dashboard", dead: true));

        var target = Post().EnsureDashboardWindow();

        Assert.Equal("sem:0", target);
        Assert.Equal(["%0"], _tmux.Respawned);
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public void Open_cree_au_besoin_puis_va_sur_la_fenetre_0()
    {
        _tmux.NextTarget = "sem:0";

        Post().Open();

        Assert.Equal(["sem:0"], _tmux.GoTargets);
    }

    [Fact]
    public void Sans_commande_ou_sans_tmux_le_poste_de_pilotage_est_indisponible()
    {
        Assert.False(new ControlPost(new TmuxSessionBackend(_tmux), new SemOptions(), null).Enabled);
        Assert.False(new ControlPost(new TmuxSessionBackend(new FakeTmux { IsAvailable = false }), new SemOptions(), Command).Enabled);
        Assert.Throws<SemException>(() => new ControlPost(new TmuxSessionBackend(_tmux), new SemOptions(), null).EnsureDashboardWindow());
    }

    [Fact]
    public void SessionPanes_exclut_la_fenetre_du_tableau_de_bord()
    {
        _tmux.Panes.Add(P(0, "Tableau de bord", role: "dashboard"));
        _tmux.Panes.Add(P(1, "Game"));

        Assert.Equal(["sem:1"], new TmuxSessionBackend(_tmux).SessionsOnly().Select(p => p.Target));
    }
}

public class DashboardExclusionAndOrderingTests : IDisposable
{
    private const string Claude = "/usr/local/bin/claude";
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";
    private static readonly string[] Command = ["env", "/usr/local/bin/sem", "dashboard", "--inner"];

    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTmux _tmux = new();

    public void Dispose() => _dir.Dispose();

    private SessionActions Actions(ControlPost? control = null)
    {
        Directory.CreateDirectory(_dir.Combine("Projects", "semaphore"));
        return new SessionActions(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem", ProjectsRoot = _dir.Combine("Projects") }, () => Claude, control: control);
    }

    private ControlPost Post() => new(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, Command);

    [Fact]
    public void La_fenetre_du_tableau_de_bord_n_est_pas_une_session()
    {
        // 50 (pane du tableau de bord) -> 60 (processus claude lancé depuis ce pane) : jamais associé à la fenêtre 0
        _tmux.Panes.Add(new TmuxPane("sem", 0, "Tableau de bord", "%0", 50, "sem", SemRole: "dashboard"));
        _dir.Write(".claude/sessions/60.json", JsonSerializer.Serialize(new { pid = 60, sessionId = S1, cwd = "/p", name = "x", status = "idle" }));
        var options = new SemOptions { AgentsCacheTtl = TimeSpan.Zero };
        var cache = new TranscriptCache();
        var catalog = new SessionCatalog(new SessionFileReader(_dir.Claude), new AgentsClient(new FakeRunner(), _time, options, () => Claude),
            new TmuxSessionBackend(_tmux), new FakeProcessTable(new() { [1] = 0, [50] = 1, [60] = 50 }), new TranscriptLocator(_dir.Claude), cache,
            new SubagentReader(cache, _time), options);

        var view = Assert.Single(catalog.Load());

        Assert.False(view.InTmux);
    }

    [Fact]
    public void Une_session_reouverte_ne_reutilise_jamais_la_fenetre_du_tableau_de_bord()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 0, "Tableau de bord", "%0", 50, "sem", SemAttach: "j1", SemRole: "dashboard"));
        var bg = Views.Session(S1, cwd: Path.GetTempPath(), kind: "background", alive: true) with { JobId = "j1", State = SessionState.Idle };
        _tmux.NextTarget = "sem:4";

        var target = Actions().EnsureWindow(bg);

        Assert.Equal("sem:4", target);
        Assert.Single(_tmux.Created);
    }

    [Fact]
    public void Une_nouvelle_session_assure_d_abord_le_tableau_de_bord_puis_prend_un_index_automatique()
    {
        _tmux.NextTarget = "sem:7";

        Actions(Post()).CreateSession(new NewSessionRequest { Project = "semaphore", Name = "Test" });

        Assert.Equal([null, null], _tmux.CreatedIndexes);
        Assert.Equal("Tableau de bord", _tmux.Created[0].Name);
        Assert.Equal(["Tableau de bord", "Test"], _tmux.Created.Select(c => c.Name));
    }

    [Fact]
    public void Avant_une_bascule_le_tableau_de_bord_est_assure_puis_la_fenetre_est_selectionnee()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 3, "Game", "%3", 99, "claude"));

        Actions(Post()).GoToWindow("sem:3");

        Assert.Equal(["create:0:Tableau de bord", "status:Ctrl+b 0 → tableau de bord", "go:sem:3"], _tmux.Operations);
    }

    [Fact]
    public void Le_tableau_de_bord_n_est_jamais_renomme()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 0, "Tableau de bord", "%0", 50, "sem", SemRole: "dashboard"));
        _tmux.Panes.Add(new TmuxPane("sem", 1, "projects-3", "%1", 51, "claude", SemName: "Game"));

        Actions().SyncWindowNames();

        Assert.Equal([("sem:1", "Game")], _tmux.Renamed);
    }
}

public class TmuxControlPostTests
{
    private const string Bin = "/usr/local/bin/tmux";
    private readonly FakeRunner _runner = new();

    private Tmux NewTmux(bool inside = false) => new(_runner, () => inside ? "/tmp/tmux-501/default,1,0" : null, () => Bin);

    [Theory]
    [InlineData("0\n1\n3\n", 2)]
    [InlineData("", 1)]          // jamais l'index 0 : réservé au tableau de bord
    [InlineData("1\n2\n", 3)]
    public void Une_nouvelle_fenetre_prend_le_premier_index_libre_a_partir_de_1(string existing, int expected)
    {
        _runner.Handler = c => c.Args[0] switch
        {
            "has-session" => new ProcessResult(0, "", ""),
            "list-windows" => new ProcessResult(0, existing, ""),
            _ => new ProcessResult(0, $"sem:{expected}", "")
        };

        NewTmux().CreateWindow("sem", "w", "/tmp", ["claude", "--resume", "x"]);

        var create = _runner.Calls.First(c => c.Args[0] == "new-window");
        Assert.Equal(["new-window", "-d", "-t", $"sem:{expected}"], create.Args.Take(4));
    }

    [Fact]
    public void Un_index_explicite_est_utilise_tel_quel()
    {
        _runner.Handler = c => c.Args[0] == "has-session" ? new ProcessResult(0, "", "") : new ProcessResult(0, "sem:0", "");

        NewTmux().CreateWindow("sem", "Tableau de bord", "/tmp", ["env", "sem", "dashboard"], index: 0);

        Assert.DoesNotContain(_runner.Calls, c => c.Args[0] == "list-windows");
        Assert.Equal(["new-window", "-d", "-t", "sem:0"], _runner.Calls.First(c => c.Args[0] == "new-window").Args.Take(4));
    }

    [Fact]
    public void MoveWindow_et_DetachClient_utilisent_les_bons_arguments()
    {
        var tmux = NewTmux();

        tmux.MoveWindow("sem:0", "sem:4");
        tmux.DetachClient();

        Assert.Equal(["move-window", "-d", "-s", "=sem:0", "-t", "=sem:4"], _runner.Calls[0].Args);
        Assert.Equal(["detach-client"], _runner.Calls[1].Args);
    }

    [Fact]
    public void Go_dans_la_meme_session_selectionne_la_fenetre_sinon_change_de_session()
    {
        _runner.Handler = c => c.Args[0] == "display-message" ? new ProcessResult(0, "sem\n", "") : new ProcessResult(0, "", "");
        NewTmux(inside: true).Go("sem:3");
        Assert.Equal(["select-window", "-t", "=sem:3"], _runner.Calls.Last().Args);

        _runner.Calls.Clear();
        _runner.Handler = c => c.Args[0] == "display-message" ? new ProcessResult(0, "autre\n", "") : new ProcessResult(0, "", "");
        NewTmux(inside: true).Go("sem:0");
        Assert.Equal(["switch-client", "-t", "=sem:0"], _runner.Calls.Last().Args);
    }

    [Fact]
    public void ParsePanes_lit_le_role_du_tableau_de_bord()
    {
        var pane = Assert.Single(Tmux.ParsePanes("sem\t0\t50\t%0\t0\tsem\t\t\t\t0\tenv sem dashboard\tdashboard\tTableau de bord\n"));

        Assert.Equal("dashboard", pane.SemRole);
        Assert.True(pane.IsDashboard());
        Assert.Equal("Tableau de bord", pane.WindowName);
        Assert.Null(Assert.Single(Tmux.ParsePanes("sem\t1\t51\t%1\t0\tclaude\t\t\t\t0\tclaude\t\tGame\n")).SemRole);
    }
}
