using Semaphore.Core;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Sessions;

public class SessionActionsTests : IDisposable
{
    private const string Claude = "/usr/local/bin/claude";

    private readonly TempDir _dir = new();
    private readonly FakeTmux _tmux = new();
    private readonly string _projects;

    public SessionActionsTests()
    {
        _projects = _dir.Combine("Projects");
        Directory.CreateDirectory(Path.Combine(_projects, "Quorum"));
        Directory.CreateDirectory(Path.Combine(_projects, "semaphore"));
    }

    public void Dispose() => _dir.Dispose();

    private SessionActions Actions(string? claude = Claude) =>
        new(new TmuxSessionBackend(_tmux), new SemOptions { ProjectsRoot = _projects, TmuxSession = "sem" }, () => claude);

    // ---- arguments de claude -------------------------------------------------------------------------------------

    [Fact]
    public void Arguments_minimaux_sont_vides()
    {
        Assert.Empty(SessionActions.BuildClaudeArguments(new NewSessionRequest { Project = "x" }));
    }

    [Fact]
    public void Toutes_les_options_dans_l_ordre_attendu()
    {
        var args = SessionActions.BuildClaudeArguments(new NewSessionRequest
        {
            Project = "x",
            Name = "ma session",
            Model = "opus",
            Effort = "high",
            Agent = "tester",
            PermissionMode = "plan",
            Worktree = "feat-1",
            Message = "Bonjour le monde"
        });

        Assert.Equal(
            ["--name", "ma session", "--model", "opus", "--effort", "high", "--agent", "tester",
             "--permission-mode", "plan", "--worktree", "feat-1", "Bonjour le monde"],
            args);
    }

    [Fact]
    public void Duplication_de_session_utilise_resume_et_fork_session_en_premier()
    {
        var from = Views.Session("abcdef12-3456-7890-abcd-ef1234567890");

        var args = SessionActions.BuildClaudeArguments(new NewSessionRequest { Project = "x", From = from, Model = "sonnet" });

        Assert.Equal(["--resume", "abcdef12-3456-7890-abcd-ef1234567890", "--fork-session", "--model", "sonnet"], args);
    }

    [Fact]
    public void Message_commencant_par_un_tiret_est_precede_de_double_tiret()
    {
        var args = SessionActions.BuildClaudeArguments(new NewSessionRequest { Project = "x", Message = "--help moi" });

        Assert.Equal(["--", "--help moi"], args);
    }

    [Fact]
    public void Options_vides_ou_blanches_sont_omises()
    {
        var args = SessionActions.BuildClaudeArguments(new NewSessionRequest { Project = "x", Name = "  ", Model = "", Message = " " });

        Assert.Empty(args);
    }

    [Theory]
    [InlineData("extreme")]
    [InlineData("HIGH")]
    public void Effort_invalide_est_refuse_avec_les_valeurs_possibles(string effort)
    {
        var ex = Assert.Throws<SemException>(() => SessionActions.BuildClaudeArguments(new NewSessionRequest { Project = "x", Effort = effort }));

        Assert.Contains("low, medium, high, xhigh, max", ex.Message);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("max")]
    public void Efforts_valides_sont_acceptes(string effort)
    {
        Assert.Equal(["--effort", effort], SessionActions.BuildClaudeArguments(new NewSessionRequest { Project = "x", Effort = effort }));
    }

    [Fact]
    public void Mode_de_permission_invalide_est_refuse()
    {
        var ex = Assert.Throws<SemException>(() => SessionActions.BuildClaudeArguments(new NewSessionRequest { Project = "x", PermissionMode = "yolo" }));

        Assert.Contains("plan", ex.Message);
        Assert.Contains("yolo", ex.Message);
    }

    // ---- projet --------------------------------------------------------------------------------------------------

    [Fact]
    public void Projet_par_nom_est_resolu_sans_tenir_compte_de_la_casse()
    {
        Assert.Equal(Path.Combine(_projects, "Quorum"), Actions().ResolveProjectDirectory("quorum"));
        Assert.Equal(Path.Combine(_projects, "semaphore"), Actions().ResolveProjectDirectory("  SEMAPHORE "));
    }

    [Fact]
    public void Projet_par_chemin_absolu()
    {
        Assert.Equal(_projects, Actions().ResolveProjectDirectory(_projects));
    }

    [Theory]
    [InlineData("inconnu")]
    [InlineData("")]
    [InlineData("  ")]
    public void Projet_introuvable_ou_vide_leve_une_erreur(string project)
    {
        Assert.Throws<SemException>(() => Actions().ResolveProjectDirectory(project));
    }

    [Fact]
    public void Chemin_inexistant_leve_une_erreur()
    {
        var ex = Assert.Throws<SemException>(() => Actions().ResolveProjectDirectory(Path.Combine(_projects, "nope", "x")));

        Assert.Contains("introuvable", ex.Message);
    }

    [Fact]
    public void Racine_des_projets_absente_donne_une_erreur_claire()
    {
        var actions = new SessionActions(new TmuxSessionBackend(_tmux), new SemOptions { ProjectsRoot = _dir.Combine("absent") }, () => Claude);

        Assert.Throws<SemException>(() => actions.ResolveProjectDirectory("quorum"));
    }

    // ---- création de fenêtre -------------------------------------------------------------------------------------

    [Fact]
    public void Creation_ouvre_une_fenetre_nommee_d_apres_le_projet_avec_claude_et_ses_arguments()
    {
        _tmux.NextTarget = "sem:4";

        var target = Actions().CreateSession(new NewSessionRequest { Project = "quorum", Model = "opus", Message = "salut" });

        Assert.Equal("sem:4", target);
        var created = Assert.Single(_tmux.Created);
        Assert.Equal("sem", created.Session);
        Assert.Equal("quorum", created.Name);
        Assert.Equal(Path.Combine(_projects, "Quorum"), created.Dir);
        Assert.Equal([Claude, "--model", "opus", "salut"], created.Command);
    }

    [Fact]
    public void Creation_avec_worktree_ajoute_le_worktree_au_nom_de_fenetre()
    {
        Actions().CreateSession(new NewSessionRequest { Project = "quorum", Worktree = "feat-x" });

        var created = Assert.Single(_tmux.Created);
        Assert.Equal("quorum-feat-x", created.Name);
        Assert.Equal([Claude, "--worktree", "feat-x"], created.Command);
    }

    [Fact]
    public void Creation_depuis_une_session_ajoute_resume_et_fork_session()
    {
        var from = Views.Session("abcdef12-0000-0000-0000-000000000000");

        Actions().CreateSession(new NewSessionRequest { Project = "quorum", From = from });

        Assert.Equal([Claude, "--resume", "abcdef12-0000-0000-0000-000000000000", "--fork-session"], _tmux.Created.Single().Command);
    }

    [Fact]
    public void Nom_de_fenetre_deja_pris_dans_la_session_sem_est_suffixe()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 1, "quorum", "%1", 10));
        _tmux.Panes.Add(new TmuxPane("sem", 2, "quorum-2", "%2", 11));

        Actions().CreateSession(new NewSessionRequest { Project = "quorum" });

        Assert.Equal("quorum-3", _tmux.Created.Single().Name);
    }

    [Fact]
    public void Fenetres_d_autres_sessions_tmux_ne_comptent_pas_pour_le_suffixe()
    {
        _tmux.Panes.Add(new TmuxPane("perso", 1, "quorum", "%1", 10));

        Actions().CreateSession(new NewSessionRequest { Project = "quorum" });

        Assert.Equal("quorum", _tmux.Created.Single().Name);
    }

    [Fact]
    public void Creation_sans_claude_dans_le_path_leve_une_erreur_sans_ouvrir_de_fenetre()
    {
        var ex = Assert.Throws<SemException>(() => Actions(claude: null).CreateSession(new NewSessionRequest { Project = "quorum" }));

        Assert.Contains("claude", ex.Message);
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public void Creation_avec_argument_invalide_n_ouvre_pas_de_fenetre()
    {
        Assert.Throws<SemException>(() => Actions().CreateSession(new NewSessionRequest { Project = "quorum", Effort = "zzz" }));
        Assert.Throws<SemException>(() => Actions().CreateSession(new NewSessionRequest { Project = "inconnu" }));

        Assert.Empty(_tmux.Created);
    }

    // ---- EnsureWindow / Go ---------------------------------------------------------------------------------------

    [Fact]
    public void Session_deja_dans_tmux_est_renvoyee_telle_quelle()
    {
        var s = Views.Session(tmuxTarget: "sem:2", paneId: "%5", alive: true);

        Assert.Equal("sem:2", Actions().EnsureWindow(s));
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public void Session_terminee_est_reprise_avec_resume()
    {
        var cwd = Path.Combine(_projects, "Quorum");
        var s = Views.Session("abcdef12-0000-0000-0000-000000000000", cwd: cwd, alive: false);

        Actions().EnsureWindow(s);

        var created = Assert.Single(_tmux.Created);
        Assert.Equal([Claude, "--resume", "abcdef12-0000-0000-0000-000000000000"], created.Command);
        Assert.Equal(cwd, created.Dir);
        Assert.Equal("demo", created.Name); // la fenêtre porte le nom de la session, plus le slug du dossier
    }

    [Fact]
    public void Session_bg_sans_jobid_retrouve_et_relance_sa_fenetre_morte_au_lieu_d_en_creer_une()
    {
        var s = Views.Session("1881c1c1-0000-0000-0000-000000000000", cwd: _projects, alive: false, kind: "bg") with { State = SessionState.Finished };
        _tmux.Panes.Add(new TmuxPane("sem", 3, "demo", "%3", 99, "claude", Dead: true, StartCommand: "/usr/local/bin/claude attach 1881c1c1"));

        var target = Actions().EnsureWindow(s);

        Assert.Equal("sem:3", target);
        Assert.Equal(["%3"], _tmux.Respawned);
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public void Session_bg_avec_jobid_connu_retrouve_la_fenetre_ouverte_avec_son_id_court()
    {
        var s = Views.Session("1881c1c1-0000-0000-0000-000000000000", cwd: _projects, alive: true, kind: "bg") with { JobId = "job-xyz" };
        _tmux.Panes.Add(new TmuxPane("sem", 3, "demo", "%3", 99, "claude", StartCommand: "/usr/local/bin/claude attach 1881c1c1"));

        Assert.Equal("sem:3", Actions().EnsureWindow(s));
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public void Session_bg_terminee_dont_le_dossier_n_existe_plus_ne_cree_aucune_fenetre()
    {
        var cwd = Path.Combine(_projects, "supprime");
        var s = Views.Session("1881c1c1-0000-0000-0000-000000000000", cwd: cwd, alive: false, kind: "bg") with { State = SessionState.Finished, JobId = "1881c1c1" };

        var ex = Assert.Throws<SemException>(() => Actions().EnsureWindow(s));

        Assert.Contains("n'existe plus", ex.Message);
        Assert.Contains(cwd, ex.Message);
        Assert.Empty(_tmux.Created);
        Assert.Empty(_tmux.Respawned);
    }

    [Fact]
    public void Session_bg_terminee_dont_le_dossier_n_existe_plus_ne_relance_pas_sa_fenetre_morte()
    {
        var s = Views.Session("1881c1c1-0000-0000-0000-000000000000", cwd: Path.Combine(_projects, "supprime"), alive: false, kind: "bg")
            with { State = SessionState.Finished, JobId = "1881c1c1" };
        _tmux.Panes.Add(new TmuxPane("sem", 3, "demo", "%3", 99, "claude", Dead: true, StartCommand: "/usr/local/bin/claude attach 1881c1c1"));

        Assert.Throws<SemException>(() => Actions().EnsureWindow(s));

        Assert.Empty(_tmux.Respawned);
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public void Session_bg_dont_le_dossier_n_existe_plus_reutilise_quand_meme_une_fenetre_vivante()
    {
        var s = Views.Session("1881c1c1-0000-0000-0000-000000000000", cwd: Path.Combine(_projects, "supprime"), alive: false, kind: "bg")
            with { State = SessionState.Finished, JobId = "1881c1c1" };
        _tmux.Panes.Add(new TmuxPane("sem", 3, "demo", "%3", 99, "claude", StartCommand: "/usr/local/bin/claude attach 1881c1c1"));

        Assert.Equal("sem:3", Actions().EnsureWindow(s));
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public void Session_en_arriere_plan_vivante_est_rejointe_avec_attach()
    {
        var s = Views.Session("abcdef12-0000-0000-0000-000000000000", cwd: _projects, alive: true, kind: "bg");

        Actions().EnsureWindow(s);

        Assert.Equal([Claude, "attach", "abcdef12"], _tmux.Created.Single().Command);
    }

    [Fact]
    public void Session_vivante_hors_tmux_est_refusee_pour_eviter_une_double_session()
    {
        var s = Views.Session(name: "ma-session", cwd: _projects, alive: true, pid: 4242);

        var ex = Assert.Throws<SemException>(() => Actions().EnsureWindow(s));

        Assert.Contains("hors tmux", ex.Message);
        Assert.Contains("4242", ex.Message);
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public void Dossier_de_travail_disparu_bascule_sur_le_dossier_personnel()
    {
        var s = Views.Session(cwd: Path.Combine(_dir.Path, "supprime"), alive: false);

        Actions().EnsureWindow(s);

        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), _tmux.Created.Single().Dir);
    }

    [Fact]
    public void Reprise_sans_claude_leve_une_erreur()
    {
        Assert.Throws<SemException>(() => Actions(claude: null).EnsureWindow(Views.Session(alive: false)));
    }

    [Fact]
    public void Go_bascule_sur_la_cible_de_la_session_dans_tmux()
    {
        Actions().Go(Views.Session(tmuxTarget: "sem:3", paneId: "%1", alive: true));

        Assert.Equal(["sem:3"], _tmux.GoTargets);
    }

    [Fact]
    public void Go_rouvre_une_session_terminee_puis_bascule_sur_la_nouvelle_fenetre()
    {
        _tmux.NextTarget = "sem:7";

        Actions().Go(Views.Session(cwd: _projects, alive: false));

        Assert.Equal(["sem:7"], _tmux.GoTargets);
    }

    // ---- envoi de texte ------------------------------------------------------------------------------------------

    [Fact]
    public void Send_ecrit_dans_le_panneau_de_la_session()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 1, "demo", "%9", 10));
        Actions().Send(Views.Session(tmuxTarget: "sem:1", paneId: "%9", alive: true), "fais ceci");

        Assert.Equal([("%9", "fais ceci")], _tmux.Sent);
    }

    [Fact]
    public void Send_refuse_une_session_hors_tmux()
    {
        var s = Views.Session("abcdef12-0000-0000-0000-000000000000", name: "ma-session", alive: true);

        var ex = Assert.Throws<SemException>(() => Actions().Send(s, "salut"));

        Assert.Contains("n'est pas dans tmux", ex.Message);
        Assert.Contains("sem go abcdef12", ex.Message);
        Assert.Empty(_tmux.Sent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Send_refuse_un_message_vide(string text)
    {
        var ex = Assert.Throws<SemException>(() => Actions().Send(Views.Session(paneId: "%1", tmuxTarget: "sem:1"), text));

        Assert.Contains("vide", ex.Message);
        Assert.Empty(_tmux.Sent);
    }

    [Fact]
    public void Compact_avec_et_sans_instructions()
    {
        var s = Views.Session(paneId: "%1", tmuxTarget: "sem:1");
        _tmux.Panes.Add(new TmuxPane("sem", 1, "demo", "%1", 10));

        Actions().Compact(s, null);
        Actions().Compact(s, "  ");
        Actions().Compact(s, "  garde les tests  ");

        Assert.Equal(["/compact", "/compact", "/compact garde les tests"], _tmux.Sent.Select(x => x.Text));
    }

    [Fact]
    public void Clear_envoie_slash_clear()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 1, "demo", "%1", 10));
        Actions().Clear(Views.Session(paneId: "%1", tmuxTarget: "sem:1"));

        Assert.Equal([("%1", "/clear")], _tmux.Sent);
        Assert.Equal([("%1", "/clear")], _tmux.SentWithClear); // la ligne de saisie est vidée avant /clear
    }

    [Fact]
    public void Compact_et_Clear_refusent_une_session_hors_tmux()
    {
        var s = Views.Session();

        Assert.Throws<SemException>(() => Actions().Compact(s, null));
        Assert.Throws<SemException>(() => Actions().Clear(s));
        Assert.Empty(_tmux.Sent);
    }
}
