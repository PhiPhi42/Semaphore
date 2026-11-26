using System.Text.Json;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Core.Usage;
using Semaphore.Tests.Support;
using static Semaphore.Tests.Support.Jsonl;

namespace Semaphore.Tests.Sessions;

/// <summary>Correctifs de la revue du lot 1 : fiabilité de la cible d'envoi, résolution légère, assainissement.</summary>
public class SendSafetyTests
{
    private const string Claude = "/usr/local/bin/claude";
    private readonly FakeTmux _tmux = new();

    private SessionActions Actions(IProcessTable? processes = null) =>
        new(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, () => Claude, processes);

    private static SessionView View(SessionState state = SessionState.Idle, int? pid = null) =>
        Views.Session(paneId: "%1", tmuxTarget: "sem:1", alive: true, pid: pid) with { State = state };

    [Fact]
    public void Envoi_refuse_si_la_session_attend_une_reponse_sauf_confirmation()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 1, "demo", "%1", 10));

        var ex = Assert.Throws<SemException>(() => Actions().Send(View(SessionState.WaitingInput), "oui"));
        Assert.Contains("attend une réponse", ex.Message);
        Assert.Empty(_tmux.Sent);

        Actions().Send(View(SessionState.WaitingInput), "oui", allowWaiting: true);
        Assert.Single(_tmux.Sent);
    }

    [Fact]
    public void Envoi_refuse_si_le_panneau_a_disparu()
    {
        var ex = Assert.Throws<SemException>(() => Actions().Send(View(), "x"));
        Assert.Contains("n'existe plus", ex.Message);
    }

    [Fact]
    public void Envoi_refuse_en_mode_copie()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 1, "demo", "%1", 10, "claude", InMode: true));

        var ex = Assert.Throws<SemException>(() => Actions().Send(View(), "x"));
        Assert.Contains("mode copie", ex.Message);
        Assert.Empty(_tmux.Sent);
    }

    [Theory]
    [InlineData("zsh")]
    [InlineData("bash")]
    public void Envoi_refuse_si_le_panneau_execute_un_shell(string shell)
    {
        _tmux.Panes.Add(new TmuxPane("sem", 1, "demo", "%1", 10, shell));

        var ex = Assert.Throws<SemException>(() => Actions().Send(View(), "rm -rf /"));
        Assert.Contains("shell", ex.Message);
        Assert.Empty(_tmux.Sent);
    }

    [Fact]
    public void Envoi_refuse_si_le_processus_claude_n_est_plus_dans_le_panneau()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 1, "demo", "%1", 10, "claude"));
        var autrePanneau = new FakeProcessTable(new() { [1] = 0, [10] = 1, [20] = 1, [123] = 20 }); // 123 n'est plus sous le pid 10

        Assert.Throws<SemException>(() => Actions(autrePanneau).Send(View(pid: 123), "x"));
        Assert.Empty(_tmux.Sent);

        var memePanneau = new FakeProcessTable(new() { [1] = 0, [10] = 1, [123] = 10 });
        Actions(memePanneau).Send(View(pid: 123), "x");
        Assert.Single(_tmux.Sent);
    }

    [Theory]
    [InlineData("--name")]
    [InlineData("--model")]
    [InlineData("--worktree")]
    public void Les_valeurs_commencant_par_un_tiret_sont_rejetees(string option)
    {
        var request = new NewSessionRequest
        {
            Project = "x",
            Name = option == "--name" ? "-x" : null,
            Model = option == "--model" ? "--help" : null,
            Worktree = option == "--worktree" ? "-w" : null
        };

        var ex = Assert.Throws<SemException>(() => SessionActions.BuildClaudeArguments(request));
        Assert.Contains(option, ex.Message);
    }

    [Fact]
    public void Attach_utilise_l_identifiant_de_job_quand_il_differe_du_prefixe_de_session()
    {
        var s = Views.Session("abcdef12-0000-0000-0000-000000000000", cwd: Path.GetTempPath(), alive: true, kind: "bg", pid: 5)
            with { JobId = "2544393f" };

        Actions().EnsureWindow(s);

        Assert.Equal([Claude, "attach", "2544393f"], _tmux.Created.Single().Command);
    }
}

public class TmuxRevueTests
{
    private const string Bin = "/usr/local/bin/tmux";
    private readonly FakeRunner _runner = new();

    private Tmux NewTmux() => new(_runner, () => null, () => Bin);

    [Fact]
    public void Une_commande_a_un_seul_element_passe_par_env_pour_eviter_le_shell()
    {
        _runner.Handler = c => c.Args[0] == "has-session" ? new ProcessResult(0, "", "") : new ProcessResult(0, "sem:1", "");

        NewTmux().CreateWindow("sem", "w", "/tmp", ["/usr/local/bin/claude"]);

        var create = _runner.Calls.Single(c => c.Args[0] == "new-window");
        Assert.Equal(["env", "/usr/local/bin/claude"], create.Args.Skip(create.Args.ToList().IndexOf("--") + 1));
    }

    [Fact]
    public void Remain_on_exit_retombe_sur_on_si_failed_n_est_pas_gere()
    {
        _runner.Handler = c => c.Args[0] switch
        {
            "has-session" => new ProcessResult(0, "", ""),
            "new-window" => new ProcessResult(0, "sem:2", ""),
            _ => c.Args.Last() == "failed" ? new ProcessResult(1, "", "bad value") : new ProcessResult(0, "", "")
        };

        NewTmux().CreateWindow("sem", "w", "/tmp", ["claude", "--resume", "x"]);

        Assert.Equal(["set-option", "-w", "-t", "sem:2", "remain-on-exit", "on"], _runner.Calls.Last(c => c.Args.Contains("remain-on-exit")).Args);
    }

    [Fact]
    public void SendLine_retire_les_caracteres_de_controle_et_peut_vider_la_saisie()
    {
        NewTmux().SendLine("%1", "a\u001b]0;titre\u0007b\u009bc", clearInputFirst: true);

        Assert.Equal(["send-keys", "-t", "%1", "C-e", "C-u"], _runner.Calls[0].Args);
        Assert.Equal("a ]0;titre b c", _runner.Calls[1].Args.Last());
    }

    [Fact]
    public void ParsePanes_lit_la_commande_courante_et_le_mode_copie()
    {
        var pane = Assert.Single(Tmux.ParsePanes("sem\t1\t100\t%1\t1\tclaude\tmon projet\n"));

        Assert.True(pane.InMode);
        Assert.Equal("claude", pane.CurrentCommand);
        Assert.Equal("mon projet", pane.WindowName);
    }
}

public class ProcessTreeStartTests
{
    [Fact]
    public void Parse_lit_lstart_et_comm()
    {
        var tree = ProcessTree.Parse("  920     1 Tue Nov 24 21:21:14 2026 /usr/local/bin/claude bg-spare\n   55     1\n");

        Assert.Equal("Tue Nov 24 21:21:14 2026", tree.InfoOf(920)!.Start);
        Assert.Equal("/usr/local/bin/claude bg-spare", tree.InfoOf(920)!.Comm);
        Assert.Null(tree.InfoOf(55));
        Assert.True(tree.Exists(55));
    }

    [Fact]
    public void StartMatches_detecte_un_pid_reutilise_et_tolere_l_inconnu()
    {
        var local = new DateTime(2026, 11, 24, 21, 21, 14, DateTimeKind.Local);
        var psStart = local.ToString("ddd MMM d HH:mm:ss yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var tree = ProcessTree.Parse($"  920     1 {psStart} claude\n");

        Assert.True(tree.StartMatches(920, psStart));
        Assert.True(tree.StartMatches(920, local.AddSeconds(1).ToString("ddd MMM d HH:mm:ss yyyy", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.False(tree.StartMatches(920, local.AddDays(3).ToString("ddd MMM d HH:mm:ss yyyy", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.True(tree.StartMatches(920, null));
        Assert.True(tree.StartMatches(920, "n'importe quoi"));
        Assert.True(tree.StartMatches(999, psStart)); // processus sans info ps
    }
}

public class CatalogRevueTests : IDisposable
{
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";
    private const string S2 = "22222222-aaaa-bbbb-cccc-000000000002";

    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTmux _tmux = new();
    private readonly FakeRunner _runner = new();
    private Dictionary<int, int> _processes = new() { [1] = 0 };
    private string _agentsJson = "[]";

    public CatalogRevueTests() => _runner.Handler = _ => new ProcessResult(0, _agentsJson, "");

    public void Dispose() => _dir.Dispose();

    private SessionCatalog NewCatalog()
    {
        var options = new SemOptions { AgentsCacheTtl = TimeSpan.Zero };
        var cache = new TranscriptCache();
        return new SessionCatalog(
            new SessionFileReader(_dir.Claude),
            new AgentsClient(_runner, _time, options, () => "/usr/local/bin/claude"),
            new TmuxSessionBackend(_tmux), new FakeProcessTable(_processes), new TranscriptLocator(_dir.Claude), cache, new SubagentReader(cache, _time), options);
    }

    private void SessionFile(int pid, string sessionId, string? name = null, string? status = "idle", string? jobId = null) =>
        _dir.Write($".claude/sessions/{pid}.json",
            JsonSerializer.Serialize(new { pid, sessionId, cwd = "/p/proj", name, status, jobId, kind = "interactive" }));

    [Fact]
    public void SessionId_en_double_dans_claude_agents_ne_fait_pas_planter()
    {
        _agentsJson = $$"""[{"id":"a","sessionId":"{{S1}}","state":"working"},{"id":"b","sessionId":"{{S1}}","state":"blocked"}]""";

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal(SessionState.WaitingInput, view.State); // le dernier gagne
    }

    [Fact]
    public void Find_ne_lance_pas_claude_agents_quand_la_session_vivante_est_trouvee()
    {
        _processes = new() { [1] = 0, [10] = 1 };
        SessionFile(10, S1, name: "quorum");

        var found = NewCatalog().Find("quorum");

        Assert.Equal(S1, found.SessionId);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public void Find_interroge_claude_agents_seulement_si_la_cle_est_introuvable()
    {
        _agentsJson = $$"""[{"id":"abc12345","sessionId":"{{S2}}","name":"ancienne","state":"done"}]""";

        var found = NewCatalog().Find("ancienne");

        Assert.Equal(S2, found.SessionId);
        Assert.Single(_runner.Calls);
    }

    [Fact]
    public void Sans_date_de_demarrage_connue_la_session_reste_visible()
    {
        _processes = new() { [1] = 0, [10] = 1 };
        var json = JsonSerializer.Serialize(new { pid = 10, sessionId = S1, procStart = "Mon Jan  1 00:00:00 2001" });
        _dir.Write(".claude/sessions/10.json", json);
        // le faux ProcessTable n'a pas de date de démarrage : on ne peut pas conclure, la session reste visible
        Assert.Single(NewCatalog().Load());
    }

    [Fact]
    public void La_remontee_vers_le_panneau_s_arrete_au_pid_d_une_autre_session_vivante()
    {
        // 50 (pane_pid) -> 60 (claude A) -> 70 (claude B, lancé par A) : B ne doit pas hériter du panneau de A
        _processes = new() { [1] = 0, [50] = 1, [60] = 50, [70] = 60 };
        _tmux.Panes.Add(new TmuxPane("sem", 1, "a", "%1", 50));
        SessionFile(60, S1, name: "A");
        SessionFile(70, S2, name: "B");

        var views = NewCatalog().Load();

        Assert.Equal("%1", views.Single(v => v.Name == "A").TmuxPaneId);
        Assert.Null(views.Single(v => v.Name == "B").TmuxPaneId);
    }

    [Fact]
    public void Le_jobId_du_fichier_de_session_est_expose()
    {
        _processes = new() { [1] = 0, [10] = 1 };
        SessionFile(10, S1, jobId: "2544393f");

        Assert.Equal("2544393f", Assert.Single(NewCatalog().Load()).JobId);
        Assert.Equal(S1, NewCatalog().Find("2544393f").SessionId);
    }

    [Theory]
    [InlineData("inactive", SessionState.Idle)]
    [InlineData("idle", SessionState.Idle)]
    [InlineData("active", SessionState.Running)]
    [InlineData("working", SessionState.Running)]
    [InlineData("blocked", SessionState.WaitingInput)]
    public void L_etat_inactive_n_est_pas_classe_en_cours(string state, SessionState expected) =>
        Assert.Equal(expected, SessionStateMapper.Map(state, null));

    [Fact]
    public void Un_prefixe_de_sessionId_trop_court_est_refuse()
    {
        var views = new[] { Views.Session(S1, name: "alpha"), Views.Session(S2, name: "beta") };

        Assert.Null(SessionResolver.TryResolve(views, "11"));
        Assert.Equal(S1, SessionResolver.Resolve(views, "1111").SessionId);
    }

    [Fact]
    public void Claude_agents_en_echec_conserve_le_dernier_bon_resultat()
    {
        var client = new AgentsClient(_runner, _time, new SemOptions { AgentsCacheTtl = TimeSpan.Zero }, () => "/usr/local/bin/claude");
        _agentsJson = $$"""[{"id":"a","sessionId":"{{S1}}"}]""";
        Assert.Single(client.List());

        _runner.Handler = _ => new ProcessResult(1, "", "boom");

        Assert.Single(client.List());
        Assert.Contains("boom", client.LastError);
    }
}

public class SanitizeAndUsageRevueTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void StripControl_remplace_les_controles_par_des_espaces()
    {
        Assert.Equal("a b c", TextSanitizer.StripControl("a\u001bb\u0007c"));
        Assert.Equal("normal é", TextSanitizer.StripControl("normal é"));
        Assert.Equal("", TextSanitizer.StripControl(null));
    }

    private string Line(string id, long output) =>
        Assistant(id, output: output, timestamp: "2026-06-15T11:30:00.000Z");

    [Fact]
    public void Sauvegarde_de_l_index_au_plus_toutes_les_3_minutes_et_au_Flush()
    {
        _dir.WriteLines(".claude/projects/p/s1.jsonl", [Line("m1", 10)], DateTime.UtcNow);
        var cacheDir = _dir.Combine("cache");
        var index = new UsageIndex(_dir.Claude, _time, cacheDir);
        var file = Path.Combine(cacheDir, "usage-index.json");

        index.Compute();
        Assert.True(File.Exists(file)); // premier calcul : sauvegarde immédiate
        File.Delete(file);

        File.AppendAllText(_dir.Combine(".claude/projects/p/s1.jsonl"), Line("m2", 5) + "\n");
        File.SetLastWriteTimeUtc(_dir.Combine(".claude/projects/p/s1.jsonl"), DateTime.UtcNow.AddSeconds(5));
        _time.Now = _time.Now.AddSeconds(30);
        index.Compute();
        Assert.False(File.Exists(file)); // moins de 3 minutes : pas de nouvelle écriture

        index.Flush();
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void Un_fichier_d_index_sans_liste_de_fichiers_ne_plante_pas()
    {
        var cacheDir = _dir.Combine("cache");
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, "usage-index.json"), """{"Version":1}""");

        var report = new UsageIndex(_dir.Claude, _time, cacheDir).Compute();

        Assert.True(report.Last7Days.Total.IsZero);
    }
}
