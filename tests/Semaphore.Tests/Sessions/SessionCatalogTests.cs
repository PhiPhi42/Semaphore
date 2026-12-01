using System.Text.Json;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;
using static Semaphore.Tests.Support.Jsonl;

namespace Semaphore.Tests.Sessions;

public class SessionCatalogTests : IDisposable
{
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";
    private const string S2 = "22222222-aaaa-bbbb-cccc-000000000002";
    private const string S3 = "33333333-aaaa-bbbb-cccc-000000000003";

    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(Now);
    private readonly FakeTmux _tmux = new();
    private readonly FakeRunner _runner = new();
    private Dictionary<int, int> _processes = new() { [1] = 0 };
    private string _agentsJson = "[]";

    public SessionCatalogTests()
    {
        _runner.Handler = _ => new ProcessResult(0, _agentsJson, "");
    }

    public void Dispose() => _dir.Dispose();

    private SessionCatalog NewCatalog(SemOptions? options = null)
    {
        options ??= new SemOptions { AgentsCacheTtl = TimeSpan.Zero };
        var paths = _dir.Claude;
        var cache = new TranscriptCache();
        return new SessionCatalog(
            new SessionFileReader(paths),
            new AgentsClient(_runner, _time, options, () => "/usr/local/bin/claude"),
            new TmuxSessionBackend(_tmux),
            new FakeProcessTable(_processes),
            new TranscriptLocator(paths),
            cache,
            new SubagentReader(cache, _time),
            options);
    }

    private void SessionFile(int pid, string sessionId, string? cwd = "/p/proj", string? name = null, string? status = null, string? kind = null)
    {
        var json = JsonSerializer.Serialize(new { pid, sessionId, cwd, name, status, kind, startedAt = 1_781_000_000_000L, updatedAt = 1_781_000_100_000L });
        _dir.Write($".claude/sessions/{pid}.json", json);
    }

    // ---- association pane_pid -> pid claude ---------------------------------------------------------------------

    [Fact]
    public void Claude_enfant_d_un_shell_du_panneau_tmux_est_associe_a_la_fenetre()
    {
        // 1 (launchd) -> 50 (zsh, pane_pid) -> 60 (node) -> 123 (claude)
        _processes = new() { [1] = 0, [50] = 1, [60] = 50, [123] = 60 };
        _tmux.Panes.Add(new TmuxPane("sem", 2, "quorum", "%7", 50));
        SessionFile(123, S1, name: "ma-session");

        var view = Assert.Single(NewCatalog().Load());

        Assert.True(view.Alive);
        Assert.True(view.InTmux);
        Assert.Equal("sem:2", view.TmuxTarget);
        Assert.Equal("%7", view.TmuxPaneId);
        Assert.Equal("quorum", view.WindowName);
        Assert.Equal(123, view.Pid);
        Assert.Equal("ma-session", view.Name);
    }

    [Fact]
    public void Claude_lance_directement_comme_commande_du_panneau()
    {
        // new-window avec argv direct : pane_pid est le pid de claude lui-même
        _processes = new() { [1] = 0, [123] = 1 };
        _tmux.Panes.Add(new TmuxPane("sem", 1, "w", "%1", 123));
        SessionFile(123, S1);

        Assert.Equal("sem:1", Assert.Single(NewCatalog().Load()).TmuxTarget);
    }

    [Fact]
    public void Claude_dans_un_terminal_sans_tmux_n_a_pas_de_fenetre()
    {
        _processes = new() { [1] = 0, [50] = 1, [123] = 50 };
        _tmux.Panes.Add(new TmuxPane("sem", 1, "autre", "%1", 999)); // panneau sans lien de parenté
        SessionFile(123, S1);

        var view = Assert.Single(NewCatalog().Load());

        Assert.True(view.Alive);
        Assert.False(view.InTmux);
        Assert.Null(view.TmuxPaneId);
        Assert.Null(view.WindowName);
    }

    [Fact]
    public void Deux_sessions_dans_deux_panneaux_sont_associees_chacune_au_bon_panneau()
    {
        _processes = new() { [1] = 0, [50] = 1, [51] = 1, [100] = 50, [101] = 51 };
        _tmux.Panes.Add(new TmuxPane("sem", 1, "a", "%1", 50));
        _tmux.Panes.Add(new TmuxPane("sem", 2, "b", "%2", 51));
        SessionFile(100, S1, name: "un");
        SessionFile(101, S2, name: "deux");

        var views = NewCatalog().Load().ToDictionary(v => v.Name);

        Assert.Equal("sem:1", views["un"].TmuxTarget);
        Assert.Equal("sem:2", views["deux"].TmuxTarget);
    }

    [Fact]
    public void Fichier_de_session_orphelin_dont_le_processus_a_disparu_est_ignore()
    {
        _processes = new() { [1] = 0 };
        SessionFile(555, S1);

        Assert.Empty(NewCatalog().Load());
    }

    [Fact]
    public void Fichier_de_session_illisible_est_ignore()
    {
        _dir.Write(".claude/sessions/9.json", "{ pas du json");
        _dir.Write(".claude/sessions/8.json", """{"pid":8}"""); // sans sessionId

        Assert.Empty(NewCatalog().Load());
    }

    [Fact]
    public void Sessions_bg_descendant_d_un_meme_panneau_attach_ne_sont_associees_qu_a_leur_propre_fenetre()
    {
        // 50 = « claude attach AAAAAAAA » ; le démon (60) en descend, ainsi que les sessions bg des jobs A et B
        _processes = new() { [1] = 0, [50] = 1, [60] = 50, [123] = 60, [124] = 60 };
        _tmux.Panes.Add(new TmuxPane("sem", 1, "Quorum", "%1", 50, "claude", StartCommand: "/usr/local/bin/claude attach AAAAAAAA", SemAttach: "AAAAAAAA"));
        _dir.Write(".claude/sessions/123.json", JsonSerializer.Serialize(new { pid = 123, sessionId = S1, cwd = "/p/a", kind = "bg", jobId = "AAAAAAAA", startedAt = 1_781_000_000_000L }));
        _dir.Write(".claude/sessions/124.json", JsonSerializer.Serialize(new { pid = 124, sessionId = S2, cwd = "/p/b", kind = "bg", jobId = "BBBBBBBB", startedAt = 1_781_000_000_000L }));

        // claude agents connaît les deux jobs (sinon ce seraient des réserves du démon, jamais affichées)
        _agentsJson = $$"""[{"id":"AAAAAAAA","sessionId":"{{S1}}","cwd":"/p/a","kind":"bg","pid":123},{"id":"BBBBBBBB","sessionId":"{{S2}}","cwd":"/p/b","kind":"bg","pid":124}]""";

        var views = NewCatalog().Load();

        var a = Assert.Single(views, v => v.SessionId == S1);
        var b = Assert.Single(views, v => v.SessionId == S2);
        Assert.Equal("sem:1", a.TmuxTarget);
        Assert.True(a.TmuxViaWindow);
        Assert.False(b.InTmux);
    }

    [Fact]
    public void Session_bg_sans_jobid_est_associee_a_la_fenetre_attach_de_son_id_court()
    {
        _processes = new() { [1] = 0, [50] = 1, [123] = 1 };
        _tmux.Panes.Add(new TmuxPane("sem", 5, "Quorum", "%5", 50, "claude", StartCommand: "/usr/local/bin/claude attach 11111111"));
        _dir.Write(".claude/sessions/123.json", JsonSerializer.Serialize(new { pid = 123, sessionId = S1, cwd = "/p/a", kind = "bg", startedAt = 1_781_000_000_000L }));
        _agentsJson = $$"""[{"sessionId":"{{S1}}","cwd":"/p/a","kind":"bg","pid":123}]""";

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal("sem:5", view.TmuxTarget);
        Assert.True(view.TmuxViaWindow);
    }

    [Fact]
    public void Kind_bg_donne_par_claude_agents_seulement_ne_remonte_pas_les_ancetres()
    {
        _processes = new() { [1] = 0, [50] = 1, [123] = 50 };
        _tmux.Panes.Add(new TmuxPane("sem", 1, "Autre", "%1", 50, "claude", StartCommand: "/usr/local/bin/claude attach AAAAAAAA", SemAttach: "AAAAAAAA"));
        SessionFile(123, S1); // fichier de session sans kind
        _agentsJson = $$"""[{"id":"BBBBBBBB","sessionId":"{{S1}}","cwd":"/p/proj","kind":"bg","pid":123}]""";

        var view = Assert.Single(NewCatalog().Load());

        Assert.False(view.InTmux);
    }

    [Fact]
    public void Session_interactive_enfant_d_un_shell_de_panneau_reste_associee()
    {
        _processes = new() { [1] = 0, [50] = 1, [123] = 50 };
        _tmux.Panes.Add(new TmuxPane("sem", 2, "quorum", "%7", 50));
        SessionFile(123, S1, kind: "interactive");

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal("sem:2", view.TmuxTarget);
        Assert.False(view.TmuxViaWindow);
    }

    [Fact]
    public void Session_bg_connue_de_claude_agents_ne_remonte_pas_les_ancetres_vers_un_panneau()
    {
        _processes = new() { [1] = 0, [50] = 1, [60] = 50, [777] = 60 };
        _tmux.Panes.Add(new TmuxPane("sem", 1, "Autre", "%1", 50, "claude", StartCommand: "/usr/local/bin/claude attach AAAAAAAA", SemAttach: "AAAAAAAA"));
        _agentsJson = $$"""[{"id":"BBBBBBBB","sessionId":"{{S3}}","cwd":"/p/zeta","kind":"bg","state":"working","pid":777}]""";

        var view = Assert.Single(NewCatalog().Load());

        Assert.True(view.Alive);
        Assert.False(view.InTmux);
    }

    // ---- claude agents -------------------------------------------------------------------------------------------

    [Fact]
    public void Session_connue_seulement_de_claude_agents_et_morte_reste_visible()
    {
        _agentsJson = $$"""[{"id":"33333333","sessionId":"{{S3}}","cwd":"/p/zeta","kind":"bg","state":"idle","pid":777}]""";

        var view = Assert.Single(NewCatalog().Load());

        Assert.False(view.Alive);
        Assert.False(view.InTmux);
        Assert.Equal("zeta", view.Name); // nom déduit du dossier
        Assert.Equal("33333333", view.Id);
        Assert.True(view.IsBackground);
    }

    [Fact]
    public void Session_d_agents_vivante_dans_tmux_est_associee_au_panneau()
    {
        _processes = new() { [1] = 0, [50] = 1, [777] = 50 };
        _tmux.Panes.Add(new TmuxPane("sem", 3, "bg", "%3", 50));
        _agentsJson = $$"""[{"sessionId":"{{S3}}","cwd":"/p/zeta","pid":777,"state":"working"}]""";

        var view = Assert.Single(NewCatalog().Load());

        Assert.True(view.Alive);
        Assert.Equal("sem:3", view.TmuxTarget);
        Assert.Equal(SessionState.Running, view.State);
    }

    [Fact]
    public void Fichier_de_session_et_entree_agents_pour_le_meme_id_donnent_une_seule_vue_fusionnee()
    {
        _processes = new() { [1] = 0, [123] = 1 };
        SessionFile(123, S1, cwd: "/p/proj", name: null, status: "idle");
        _agentsJson = $$"""[{"sessionId":"{{S1}}","name":"nom-agent","state":"waiting for input","pid":123}]""";

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal("nom-agent", view.Name);
        Assert.Equal(SessionState.WaitingInput, view.State); // l'état de claude agents prime sur le fichier
        Assert.Equal("/p/proj", view.Cwd);
    }

    [Fact]
    public void Claude_agents_en_echec_expose_un_avertissement_sans_empecher_la_liste()
    {
        _processes = new() { [1] = 0, [123] = 1 };
        SessionFile(123, S1);
        _runner.Handler = _ => new ProcessResult(1, "", "boom");
        var catalog = NewCatalog();

        Assert.Single(catalog.Load());
        Assert.Contains("claude agents a échoué", catalog.Warning);
    }

    // ---- tri -----------------------------------------------------------------------------------------------------

    [Fact]
    public void Les_sessions_dans_tmux_passent_en_premier_triees_par_cible()
    {
        _processes = new() { [1] = 0, [50] = 1, [51] = 1, [100] = 50, [101] = 51, [102] = 1 };
        _tmux.Panes.Add(new TmuxPane("sem", 2, "b", "%2", 51));
        _tmux.Panes.Add(new TmuxPane("sem", 1, "a", "%1", 50));
        SessionFile(102, S3, name: "hors-tmux");
        SessionFile(101, S2, name: "deux");
        SessionFile(100, S1, name: "un");

        var names = NewCatalog().Load().Select(v => v.Name);

        Assert.Equal(["un", "deux", "hors-tmux"], names);
    }

    // ---- transcription -------------------------------------------------------------------------------------------

    [Fact]
    public void Statistiques_issues_de_la_transcription()
    {
        _processes = new() { [1] = 0, [123] = 1 };
        SessionFile(123, S1);
        _dir.WriteLines($".claude/projects/-p-proj/{S1}.jsonl",
        [
            User("Première question", "2026-06-15T10:00:00Z"),
            Assistant("m1", model: "claude-opus-4-7", input: 100, output: 10, cacheRead: 1000, cacheCreation: 50),
            Assistant("m1", model: "claude-opus-4-7", input: 100, output: 10, cacheRead: 1000, cacheCreation: 50),
            User("Seconde question", "2026-06-15T10:05:00Z"),
            ToolResultLine(),
            Assistant("m2", model: "claude-opus-4-7", input: 200, output: 20, cacheRead: 5000, cacheCreation: 100),
        ]);

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal(5300, view.ContextTokens); // 200 + 5000 + 100 du dernier message
        Assert.Equal(200_000, view.ContextMax);
        Assert.Equal("claude-opus-4-7", view.Model);
        Assert.Equal("Seconde question", view.LastQuestion);
        Assert.Equal(new TokenCounts(300, 30, 6000, 150), view.Tokens);
        Assert.Equal(5300 * 100.0 / 200_000, view.ContextPercent, 6);
        Assert.NotNull(view.TranscriptPath);
    }

    [Fact]
    public void Modele_1m_donne_une_fenetre_d_un_million()
    {
        _processes = new() { [1] = 0, [123] = 1 };
        SessionFile(123, S1);
        _dir.WriteLines($".claude/projects/-p-proj/{S1}.jsonl", [User("Q"), Assistant("m1", model: "claude-opus-4-7[1m]", input: 300_000)]);

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal(1_000_000, view.ContextMax);
        Assert.Equal(30.0, view.ContextPercent, 6);
    }

    [Fact]
    public void Contexte_observe_au_dela_de_200k_sans_suffixe_bascule_sur_un_million()
    {
        _processes = new() { [1] = 0, [123] = 1 };
        SessionFile(123, S1);
        _dir.WriteLines($".claude/projects/-p-proj/{S1}.jsonl", [Assistant("m1", input: 250_000)]);

        Assert.Equal(1_000_000, Assert.Single(NewCatalog().Load()).ContextMax);
    }

    [Fact]
    public void Sans_transcription_les_compteurs_sont_a_zero()
    {
        _processes = new() { [1] = 0, [123] = 1 };
        SessionFile(123, S1);

        var view = Assert.Single(NewCatalog().Load());

        Assert.Null(view.TranscriptPath);
        Assert.Equal(0, view.ContextTokens);
        Assert.Equal(0, view.ContextPercent);
        Assert.Equal(200_000, view.ContextMax);
        Assert.Equal(0, view.AgentsTotal);
    }

    [Fact]
    public void Compte_des_sous_agents_actifs_et_total()
    {
        _processes = new() { [1] = 0, [123] = 1 };
        SessionFile(123, S1);
        _dir.Write($".claude/projects/-p-proj/{S1}.jsonl", "", Now.UtcDateTime);
        _dir.Write($".claude/projects/-p-proj/{S1}/subagents/agent-a.jsonl", "", Now.UtcDateTime);
        _dir.Write($".claude/projects/-p-proj/{S1}/subagents/agent-a.meta.json", """{"finished":false}""");
        _dir.Write($".claude/projects/-p-proj/{S1}/subagents/agent-b.jsonl", "", Now.UtcDateTime);
        _dir.Write($".claude/projects/-p-proj/{S1}/subagents/agent-b.meta.json", """{"finished":true}""");

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal(1, view.AgentsActive);
        Assert.Equal(2, view.AgentsTotal);
    }

    [Fact]
    public void Find_resout_une_session_par_son_nom_de_fenetre()
    {
        _processes = new() { [1] = 0, [50] = 1, [123] = 50 };
        _tmux.Panes.Add(new TmuxPane("sem", 2, "quorum", "%7", 50));
        SessionFile(123, S1, name: "ma-session");

        Assert.Equal(S1, NewCatalog().Find("quorum").SessionId);
        Assert.Equal(S1, NewCatalog().Find("1111").SessionId);
        Assert.Throws<SemException>(() => NewCatalog().Find("zzz"));
    }
}

public class SessionStateMapperTests
{
    [Theory]
    [InlineData("working", null, SessionState.Running)]
    [InlineData("busy", null, SessionState.Running)]
    [InlineData("RUNNING", null, SessionState.Running)]
    [InlineData("blocked", null, SessionState.WaitingInput)]
    [InlineData("waiting for input", null, SessionState.WaitingInput)]
    [InlineData("needs permission", null, SessionState.WaitingInput)]
    [InlineData("idle", null, SessionState.Idle)]
    [InlineData("whatever", null, SessionState.Idle)]
    [InlineData(null, null, SessionState.Idle)]
    [InlineData("", "", SessionState.Idle)]
    [InlineData(null, "busy", SessionState.Running)]
    [InlineData("idle", "busy", SessionState.Idle)] // l'état de claude agents est prioritaire
    [InlineData("  ", "waiting", SessionState.WaitingInput)]
    public void Map(string? agentState, string? status, SessionState expected)
    {
        Assert.Equal(expected, SessionStateMapper.Map(agentState, status));
    }
}

public class SessionFileAndAgentsTests
{
    [Fact]
    public void Parse_lit_tous_les_champs_et_les_dates_en_millisecondes()
    {
        using var doc = JsonDocument.Parse("""{"pid":42,"sessionId":"s","cwd":"/c","name":"n","kind":"bg","status":"busy","startedAt":1781000000000,"updatedAt":0}""");

        var file = SessionFileReader.Parse(doc.RootElement, "42")!;

        Assert.Equal(42, file.Pid);
        Assert.Equal("s", file.SessionId);
        Assert.Equal("/c", file.Cwd);
        Assert.Equal("bg", file.Kind);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1781000000000), file.StartedAt);
        Assert.Null(file.UpdatedAt);
    }

    [Fact]
    public void Parse_prend_le_pid_dans_le_nom_du_fichier_a_defaut()
    {
        using var doc = JsonDocument.Parse("""{"sessionId":"s"}""");

        Assert.Equal(77, SessionFileReader.Parse(doc.RootElement, "77")!.Pid);
        Assert.Null(SessionFileReader.Parse(doc.RootElement, "pas-un-pid"));
    }

    [Theory]
    [InlineData("""[1,2]""")]
    [InlineData("""{"pid":1}""")]
    [InlineData("""{"pid":1,"sessionId":""}""")]
    public void Parse_refuse_les_contenus_inexploitables(string json)
    {
        using var doc = JsonDocument.Parse(json);

        Assert.Null(SessionFileReader.Parse(doc.RootElement, "1"));
    }

    [Fact]
    public void ReadAll_sans_dossier_de_sessions_donne_une_liste_vide()
    {
        using var dir = new TempDir();

        Assert.Empty(new SessionFileReader(dir.Claude).ReadAll());
    }

    [Fact]
    public void ParseAgents_ignore_les_entrees_sans_sessionId_et_deduit_l_id_court()
    {
        var list = AgentsClient.ParseAgents("""[{"sessionId":"abcdef123456","pid":5},{"id":"x"},{"sessionId":"zz","id":"zid","pid":0}]""");

        Assert.Equal(2, list.Count);
        Assert.Equal("abcdef12", list[0].Id);
        Assert.Equal(5, list[0].Pid);
        Assert.Equal("zid", list[1].Id);
        Assert.Null(list[1].Pid);
    }

    [Fact]
    public void ParseAgents_json_non_tableau_donne_une_liste_vide()
    {
        Assert.Empty(AgentsClient.ParseAgents("""{"a":1}"""));
    }

    [Fact]
    public void AgentsClient_met_le_resultat_en_cache_pendant_le_ttl()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
        var runner = new FakeRunner { Handler = _ => new ProcessResult(0, """[{"sessionId":"s1"}]""", "") };
        var client = new AgentsClient(runner, time, new SemOptions { AgentsCacheTtl = TimeSpan.FromSeconds(5) }, () => "claude");

        Assert.Single(client.List());
        time.Now += TimeSpan.FromSeconds(4);
        Assert.Single(client.List());
        Assert.Single(runner.Calls);
        Assert.Equal(["agents", "--json"], runner.Calls[0].Args);

        time.Now += TimeSpan.FromSeconds(2);
        client.List();
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public void AgentsClient_claude_introuvable_ou_sortie_illisible_donne_une_liste_vide_et_un_message()
    {
        var time = new FakeTime(DateTimeOffset.UnixEpoch + TimeSpan.FromDays(20000));
        var options = new SemOptions { AgentsCacheTtl = TimeSpan.Zero };
        var runner = new FakeRunner();

        var absent = new AgentsClient(runner, time, options, () => null);
        Assert.Empty(absent.List());
        Assert.Contains("introuvable", absent.LastError);
        Assert.Empty(runner.Calls);

        runner.Handler = _ => new ProcessResult(0, "pas du json", "");
        var broken = new AgentsClient(runner, time, options, () => "claude");
        Assert.Empty(broken.List());
        Assert.Contains("illisible", broken.LastError);
    }
}
