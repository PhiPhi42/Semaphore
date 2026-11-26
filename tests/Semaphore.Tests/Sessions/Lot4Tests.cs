using System.Text.Json;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Sessions;

public class WindowMatcherTests
{
    private static HostedSession Pane(string? startCommand = null, string? attach = null, string? session = null, bool dead = false, int index = 1) =>
        TmuxSessionBackend.ToHosted(new("sem", index, "w", "%" + index, 100 + index, "claude.exe", false, null, startCommand, dead, attach, session));

    [Fact]
    public void Reconnait_par_option_puis_par_commande_de_demarrage()
    {
        Assert.True(WindowMatcher.ShowsSession(Pane(attach: "7531AA1E"), "7531aa1e", "s"));
        Assert.True(WindowMatcher.ShowsSession(Pane(session: "sess-1"), null, "sess-1"));
        Assert.True(WindowMatcher.ShowsSession(Pane("/usr/local/bin/claude attach 7531aa1e"), "7531aa1e", "s"));
        Assert.True(WindowMatcher.ShowsSession(Pane("\"claude\" \"--resume\" \"sess-1\""), null, "sess-1"));
        Assert.False(WindowMatcher.ShowsSession(Pane("/usr/local/bin/claude attach 452bbb46"), "7531aa1e", "s"));
        Assert.False(WindowMatcher.ShowsSession(Pane("zsh"), "7531aa1e", "s"));
        Assert.False(WindowMatcher.ShowsSession(Pane("/bin/sh -c echo claude attach 7531aa1e x"), "7531aa1e", "s"));
    }

    [Fact]
    public void Prefere_un_panneau_vivant_sinon_un_panneau_mort()
    {
        var dead = Pane("claude attach j1", dead: true, index: 1);
        var live = Pane("claude attach j1", index: 2);

        Assert.Equal(live, WindowMatcher.Find([dead, live], "j1", "s"));
        Assert.Equal(dead, WindowMatcher.Find([dead], "j1", "s"));
        Assert.Null(WindowMatcher.Find([Pane("zsh")], "j1", "s"));
    }
}

public class GoReuseWindowTests
{
    private const string Claude = "/usr/local/bin/claude";
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";
    private readonly FakeTmux _tmux = new();

    private SessionActions Actions() => new(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, () => Claude);

    private SessionView Bg() =>
        Views.Session(S1, name: "Game", cwd: Path.GetTempPath(), kind: "background", alive: true) with { JobId = "7531aa1e", State = SessionState.WaitingInput };

    [Fact]
    public void Go_bascule_sur_la_fenetre_existante_au_lieu_d_en_creer_une()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 4, "projects", "%4", 99, "claude.exe", StartCommand: "/usr/local/bin/claude attach 7531aa1e"));

        Actions().Go(Bg());

        Assert.Empty(_tmux.Created);
        Assert.Equal(["sem:4"], _tmux.GoTargets);
    }

    [Fact]
    public void Go_relance_le_panneau_mort_au_lieu_de_creer_une_fenetre()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 4, "projects", "%4", 99, "claude.exe", Dead: true, SemAttach: "7531aa1e"));

        Actions().Go(Bg());

        Assert.Empty(_tmux.Created);
        Assert.Equal(["%4"], _tmux.Respawned);
        Assert.Equal(["sem:4"], _tmux.GoTargets);
    }

    [Fact]
    public void Go_cree_une_fenetre_et_memorise_l_identite_de_la_session()
    {
        _tmux.NextTarget = "sem:7";

        Actions().Go(Bg());

        Assert.Equal([Claude, "attach", "7531aa1e"], _tmux.Created.Single().Command);
        Assert.Contains(("sem:7", "@sem-attach", "7531aa1e"), _tmux.WindowOptions);
    }

    [Fact]
    public void Une_reprise_memorise_le_sessionId()
    {
        _tmux.NextTarget = "sem:8";
        var s = Views.Session(S1, name: "x", cwd: Path.GetTempPath(), alive: false) with { State = SessionState.Idle };

        Actions().Go(s);

        Assert.Equal([Claude, "--resume", S1], _tmux.Created.Single().Command);
        Assert.Contains(("sem:8", "@sem-session", S1), _tmux.WindowOptions);
    }

    [Fact]
    public void ParsePanes_lit_les_options_d_attache_la_commande_de_demarrage_et_pane_dead()
    {
        var line = "sem\t4\t99\t%4\t0\tclaude.exe\tGame\t7531aa1e\t\t1\t/usr/local/bin/claude attach 7531aa1e\tprojects";

        var pane = Assert.Single(Tmux.ParsePanes(line));

        Assert.True(pane.Dead);
        Assert.Equal("7531aa1e", pane.SemAttach);
        Assert.Null(pane.SemSession);
        Assert.Equal("/usr/local/bin/claude attach 7531aa1e", pane.StartCommand);
        Assert.Equal("projects", pane.WindowName);
    }

    [Fact]
    public void Tmux_respawn_et_kill_window_utilisent_les_bons_arguments()
    {
        var runner = new FakeRunner();
        var tmux = new Tmux(runner, () => null, () => "/usr/local/bin/tmux");

        tmux.RespawnPane("%4");
        tmux.KillWindow("sem:4");

        Assert.Equal(["respawn-pane", "-k", "-t", "%4"], runner.Calls[0].Args);
        Assert.Equal(["kill-window", "-t", "sem:4"], runner.Calls[1].Args);
    }
}

public class CatalogWindowAndSpareTests : IDisposable
{
    private const string Claude = "/usr/local/bin/claude";
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";
    private const string S2 = "22222222-aaaa-bbbb-cccc-000000000002";

    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTmux _tmux = new();
    private readonly FakeRunner _runner = new();
    private string _agentsJson = "[]";
    private bool _agentsFail;

    public CatalogWindowAndSpareTests() =>
        _runner.Handler = _ => _agentsFail ? new ProcessResult(1, "", "boom") : new ProcessResult(0, _agentsJson, "");

    public void Dispose() => _dir.Dispose();

    private SessionCatalog NewCatalog(Dictionary<int, int>? processes = null)
    {
        var options = new SemOptions { AgentsCacheTtl = TimeSpan.Zero };
        var cache = new TranscriptCache();
        return new SessionCatalog(
            new SessionFileReader(_dir.Claude),
            new AgentsClient(_runner, _time, options, () => Claude),
            new TmuxSessionBackend(_tmux), new FakeProcessTable(processes ?? new() { [1] = 0 }), new TranscriptLocator(_dir.Claude), cache,
            new SubagentReader(cache, _time), options, new JobStateReader(_dir.Claude));
    }

    private void File(int pid, string sessionId, string? jobId, string name = "x", string kind = "bg") =>
        _dir.Write($".claude/sessions/{pid}.json", JsonSerializer.Serialize(new { pid, sessionId, jobId, name, kind, status = "idle" }));

    [Fact]
    public void Une_session_bg_affichee_dans_une_fenetre_d_attache_montre_son_lieu()
    {
        _agentsJson = $$"""[{"id":"7531aa1e","kind":"background","state":"blocked","sessionId":"{{S1}}","name":"Game"}]""";
        _tmux.Panes.Add(new TmuxPane("sem", 4, "projects", "%4", 999, "claude.exe", StartCommand: "/usr/local/bin/claude attach 7531aa1e"));

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal("sem:4", view.TmuxTarget);
        Assert.Equal("%4", view.TmuxPaneId);
        Assert.True(view.TmuxViaWindow);
        Assert.Equal(SessionState.WaitingInput, view.State); // pas « terminée » : une fenêtre l'affiche
    }

    [Fact]
    public void Une_session_dans_une_fenetre_dont_le_panneau_est_mort_n_a_pas_de_lieu()
    {
        _agentsJson = $$"""[{"id":"7531aa1e","kind":"background","state":"done","sessionId":"{{S1}}"}]""";
        _tmux.Panes.Add(new TmuxPane("sem", 4, "projects", "%4", 999, "claude.exe", Dead: true, SemAttach: "7531aa1e"));

        var view = Assert.Single(NewCatalog().Load());

        Assert.False(view.InTmux);
        Assert.Equal(SessionState.Finished, view.State);
    }

    [Fact]
    public void Envoi_autorise_dans_une_fenetre_d_attache_verifiee_et_refuse_si_elle_change()
    {
        var actions = new SessionActions(new TmuxSessionBackend(_tmux), new SemOptions(), () => Claude);
        var view = Views.Session(S1, tmuxTarget: "sem:4", paneId: "%4", alive: true, kind: "background")
            with { JobId = "7531aa1e", State = SessionState.Idle, TmuxViaWindow = true };

        _tmux.Panes.Add(new TmuxPane("sem", 4, "w", "%4", 999, "claude.exe", StartCommand: "/usr/local/bin/claude attach 7531aa1e"));
        actions.Send(view, "bonjour");
        Assert.Single(_tmux.Sent);

        _tmux.Panes.Clear();
        _tmux.Panes.Add(new TmuxPane("sem", 4, "w", "%4", 999, "claude.exe", StartCommand: "/usr/local/bin/claude attach 452bbb46"));
        Assert.Throws<SemException>(() => actions.Send(view, "x"));
        Assert.Single(_tmux.Sent);

        _tmux.Panes.Clear();
        _tmux.Panes.Add(new TmuxPane("sem", 4, "w", "%4", 999, "zsh", StartCommand: "/usr/local/bin/claude attach 7531aa1e"));
        Assert.Throws<SemException>(() => actions.Send(view, "x")); // un shell : refusé
    }

    // ---- réserves du démon ---------------------------------------------------------------------------------------

    [Fact]
    public void Une_session_bg_inconnue_de_claude_agents_est_une_reserve_masquee()
    {
        _agentsJson = $$"""[{"id":"aaaaaaaa","kind":"background","state":"done","sessionId":"{{S1}}","pid":10,"name":"vraie"}]""";
        File(10, S1, "aaaaaaaa", "vraie");
        File(11, S2, "3ac55484", "3ac55484"); // réserve : absente de claude agents

        var views = NewCatalog(new() { [1] = 0, [10] = 1, [11] = 1 }).Load();

        Assert.Equal(["vraie"], views.Select(v => v.Name));
    }

    [Fact]
    public void Sans_resultat_de_claude_agents_les_sessions_bg_restent_affichees()
    {
        _agentsFail = true;
        File(11, S2, "3ac55484", "3ac55484");

        Assert.Single(NewCatalog(new() { [1] = 0, [11] = 1 }).Load());
    }

    // ---- state.json du démon -------------------------------------------------------------------------------------

    private void Job(string jobId, string json) => _dir.Write($".claude/jobs/{jobId}/state.json", json);

    [Fact]
    public void Lit_detail_needs_et_result()
    {
        Job("j1", """{"state":"blocked","detail":"push fait","needs":"Valider l'URL Pages","output":{"result":"ok"}}""");

        var state = new JobStateReader(_dir.Claude).Read("j1");

        Assert.Equal(new JobState("blocked", "push fait", "Valider l'URL Pages", "ok"), state);
    }

    [Fact]
    public void Fichier_absent_corrompu_ou_champs_absents_sont_ignores_silencieusement()
    {
        var reader = new JobStateReader(_dir.Claude);
        Assert.Null(reader.Read("absent"));
        Assert.Null(reader.Read("../etc"));
        Job("casse", "{pas du json");
        Assert.Null(reader.Read("casse"));
        Job("vide", "{}");
        Assert.Equal(new JobState(null, null, null, null), reader.Read("vide"));
    }

    [Fact]
    public void Le_cache_suit_la_date_de_modification()
    {
        var reader = new JobStateReader(_dir.Claude);
        Job("j1", """{"detail":"a"}""");
        Assert.Equal("a", reader.Read("j1")!.Detail);

        _dir.Write(".claude/jobs/j1/state.json", """{"detail":"bb"}""", DateTime.UtcNow.AddMinutes(5));

        Assert.Equal("bb", reader.Read("j1")!.Detail);
    }

    [Fact]
    public void Le_catalogue_expose_needs_detail_et_result()
    {
        _agentsJson = $$"""[{"id":"j1","kind":"background","state":"blocked","sessionId":"{{S1}}","name":"Game"}]""";
        Job("j1", """{"detail":"en attente","needs":"Créer le projet Pages","output":{"result":"r"}}""");

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal("Créer le projet Pages", view.Needs);
        Assert.Equal("en attente", view.Detail);
        Assert.Equal("r", view.Result);
    }
}

public class CloseTests
{
    private const string Claude = "/usr/local/bin/claude";
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";

    private readonly FakeTmux _tmux = new();
    private readonly FakeRunner _runner = new();

    private SessionActions Actions(IProcessTable? processes = null) =>
        new(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, () => Claude, processes, null, _runner, _ => { });

    [Fact]
    public void Session_bg_stop_puis_fermeture_des_fenetres_d_attache()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 4, "projects", "%4", 99, "claude.exe", StartCommand: "/usr/local/bin/claude attach 7531aa1e"));
        _tmux.Panes.Add(new TmuxPane("sem", 6, "projects-4", "%6", 98, "claude.exe", SemAttach: "7531aa1e"));
        _tmux.Panes.Add(new TmuxPane("sem", 5, "autre", "%5", 97, "claude.exe", StartCommand: "/usr/local/bin/claude attach 452bbb46"));
        var bg = Views.Session(S1, name: "Game", kind: "background", alive: true) with { JobId = "7531aa1e", State = SessionState.Idle };

        var message = Actions().Close(bg);

        Assert.Equal([Claude], _runner.Calls.Select(c => c.FileName));
        Assert.Equal(["stop", "7531aa1e"], _runner.Calls.Single().Args);
        Assert.Equal(["sem:4", "sem:6"], _tmux.Killed); // la fenêtre d'une autre session reste intacte
        Assert.Contains("2 fenêtre(s)", message);
    }

    [Fact]
    public void Echec_de_claude_stop_ne_ferme_aucune_fenetre()
    {
        _runner.Handler = _ => new ProcessResult(1, "", "inconnue");
        _tmux.Panes.Add(new TmuxPane("sem", 4, "p", "%4", 99, "claude.exe", SemAttach: "7531aa1e"));
        var bg = Views.Session(S1, kind: "background", alive: true) with { JobId = "7531aa1e", State = SessionState.Idle };

        var ex = Assert.Throws<SemException>(() => Actions().Close(bg));

        Assert.Contains("inconnue", ex.Message);
        Assert.Empty(_tmux.Killed);
    }

    private SessionView Interactive(SessionState state = SessionState.Idle) =>
        Views.Session(S1, name: "dev", tmuxTarget: "sem:2", paneId: "%2", alive: true, pid: 123) with { State = state };

    private static FakeProcessTable Tree() => new(new() { [1] = 0, [10] = 1, [123] = 10 });

    [Fact]
    public void Session_tmux_vide_la_saisie_envoie_exit_puis_ferme_la_fenetre_morte()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 2, "dev", "%2", 10, "claude"));
        _tmux.AfterSend = () => _tmux.Panes[0] = _tmux.Panes[0] with { Dead = true }; // claude a quitté, remain-on-exit garde le panneau

        var message = Actions(Tree()).Close(Interactive());

        Assert.Equal(["clear+send:/exit", "kill:sem:2"], _tmux.Operations);
        Assert.Contains("fermée", message);
    }

    [Fact]
    public void Session_tmux_dont_la_fenetre_disparait_seule_n_est_pas_tuee()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 2, "dev", "%2", 10, "claude"));
        _tmux.AfterSend = () => _tmux.Panes.Clear();

        Actions(Tree()).Close(Interactive());

        Assert.Equal(["clear+send:/exit"], _tmux.Operations);
        Assert.Empty(_tmux.Killed);
    }

    [Fact]
    public void Session_tmux_qui_ne_quitte_pas_en_5_secondes_laisse_la_fenetre_ouverte()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 2, "dev", "%2", 10, "claude"));

        var ex = Assert.Throws<SemException>(() => Actions(Tree()).Close(Interactive()));

        Assert.Contains("5 s", ex.Message);
        Assert.Empty(_tmux.Killed);
    }

    [Fact]
    public void Session_tmux_en_attente_de_reponse_exige_une_confirmation_et_les_memes_garde_fous_que_send()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 2, "dev", "%2", 10, "zsh"));

        Assert.Throws<SemException>(() => Actions(Tree()).Close(Interactive(SessionState.WaitingInput)));
        var ex = Assert.Throws<SemException>(() => Actions(Tree()).Close(Interactive(), allowWaiting: true));

        Assert.Contains("shell", ex.Message); // panneau devenu un shell : refusé
        Assert.Empty(_tmux.Operations);
    }

    [Fact]
    public void Session_interactive_hors_tmux_est_refusee_sans_signal()
    {
        var s = Views.Session(S1, name: "terminal", alive: true, pid: 55) with { State = SessionState.Idle };

        var ex = Assert.Throws<SemException>(() => Actions().Close(s));

        Assert.Contains("hors tmux", ex.Message);
        Assert.Empty(_runner.Calls);
        Assert.Empty(_tmux.Operations);
    }

    [Fact]
    public void Session_terminee_ou_sans_processus_ni_fenetre_n_a_rien_a_fermer()
    {
        var finished = Views.Session(S1, kind: "background") with { State = SessionState.Finished };
        var vide = Views.Session(S1, alive: false) with { State = SessionState.Idle };

        Assert.Contains("rien à fermer", Assert.Throws<SemException>(() => Actions().Close(finished)).Message);
        Assert.Contains("rien à fermer", Assert.Throws<SemException>(() => Actions().Close(vide)).Message);
        Assert.Empty(_runner.Calls);
    }
}
