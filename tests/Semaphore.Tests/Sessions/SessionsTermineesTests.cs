using System.Text.Json;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Sessions;

public class SessionsTermineesTests : IDisposable
{
    private const string Claude = "/usr/local/bin/claude";
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";
    private const string S2 = "22222222-aaaa-bbbb-cccc-000000000002";

    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTmux _tmux = new();
    private readonly FakeRunner _runner = new();
    private string _plainJson = "[]";
    private string _allJson = "[]";

    public SessionsTermineesTests() =>
        _runner.Handler = c => new ProcessResult(0, c.Args.Contains("--all") ? _allJson : _plainJson, "");

    public void Dispose() => _dir.Dispose();

    private SessionCatalog NewCatalog(Dictionary<int, int>? processes = null)
    {
        var options = new SemOptions { AgentsCacheTtl = TimeSpan.Zero };
        var cache = new TranscriptCache();
        return new SessionCatalog(
            new SessionFileReader(_dir.Claude),
            new AgentsClient(_runner, _time, options, () => Claude),
            new TmuxSessionBackend(_tmux), new FakeProcessTable(processes ?? new() { [1] = 0 }), new TranscriptLocator(_dir.Claude), cache,
            new SubagentReader(cache, _time), options);
    }

    [Fact]
    public void Une_session_bg_arretee_est_terminee_et_triee_apres_les_vivantes()
    {
        _allJson = $$"""
            [{"id":"22222222","kind":"background","state":"done","sessionId":"{{S2}}","name":"workout timer web clone"},
             {"id":"11111111","kind":"background","state":"working","status":"busy","pid":10,"sessionId":"{{S1}}","name":"vivante"}]
            """;
        _dir.Write(".claude/sessions/10.json", JsonSerializer.Serialize(new { pid = 10, sessionId = S1, name = "vivante", kind = "bg", status = "busy" }));

        var views = NewCatalog(new() { [1] = 0, [10] = 1 }).Load();

        Assert.Equal(["vivante", "workout timer web clone"], views.Select(v => v.Name));
        Assert.Equal(SessionState.Finished, views[1].State);
        Assert.False(views[1].Alive);
        Assert.Equal("22222222", views[1].JobId);
        Assert.Equal(SessionState.Running, views[0].State);
    }

    [Fact]
    public void Une_session_bg_vivante_et_done_reste_inactive_et_non_terminee()
    {
        _allJson = $$"""[{"id":"11111111","kind":"background","state":"done","status":"idle","pid":10,"sessionId":"{{S1}}"}]""";
        _dir.Write(".claude/sessions/10.json", JsonSerializer.Serialize(new { pid = 10, sessionId = S1, kind = "bg", status = "idle" }));

        var view = Assert.Single(NewCatalog(new() { [1] = 0, [10] = 1 }).Load());

        Assert.Equal(SessionState.Idle, view.State);
    }

    [Fact]
    public void Le_contexte_et_les_tokens_d_une_terminee_viennent_de_sa_transcription()
    {
        _allJson = $$"""[{"id":"22222222","kind":"background","state":"done","sessionId":"{{S2}}","name":"fini"}]""";
        _dir.WriteLines($".claude/projects/p/{S2}.jsonl",
        [
            Jsonl.User("Quelle est la réponse ?"),
            Jsonl.Assistant("m1", model: "claude-opus-4-7", input: 100, output: 50, cacheRead: 1000)
        ]);

        var view = Assert.Single(NewCatalog().Load());

        Assert.Equal(SessionState.Finished, view.State);
        Assert.Equal("Quelle est la réponse ?", view.LastQuestion);
        Assert.Equal(1100, view.ContextTokens);
        Assert.False(SessionFilter.IsEmpty(view));
    }

    [Fact]
    public void Claude_agents_all_n_est_appele_que_par_Load_pas_par_Find_ni_FindDetailed_sur_session_vivante()
    {
        _dir.Write(".claude/sessions/10.json", JsonSerializer.Serialize(new { pid = 10, sessionId = S1, name = "vivante" }));
        var catalog = NewCatalog(new() { [1] = 0, [10] = 1 });

        catalog.Find("vivante");
        Assert.Empty(_runner.Calls);

        catalog.FindDetailed("vivante");
        Assert.All(_runner.Calls, c => Assert.DoesNotContain("--all", c.Args));

        catalog.Load();
        Assert.Contains(_runner.Calls, c => c.Args.Contains("--all"));
    }

    [Fact]
    public void L_echec_de_all_conserve_le_dernier_bon_resultat()
    {
        var client = new AgentsClient(_runner, _time, new SemOptions { AgentsCacheTtl = TimeSpan.Zero }, () => Claude);
        _allJson = $$"""[{"id":"a","sessionId":"{{S1}}"}]""";
        Assert.Single(client.List(includeAll: true));

        _runner.Handler = _ => new ProcessResult(1, "", "boom");

        Assert.Single(client.List(includeAll: true));
        Assert.Empty(client.List()); // l'autre variante a son propre cache
    }

    // ---- actions sur une terminée -------------------------------------------------------------------------------

    private SessionActions Actions() => new(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, () => Claude);

    [Fact]
    public void Go_sur_une_terminee_ouvre_une_fenetre_claude_attach()
    {
        var finished = Views.Session(S2, cwd: Path.GetTempPath(), kind: "background") with { State = SessionState.Finished, JobId = "22222222" };
        _tmux.NextTarget = "sem:3";

        Actions().Go(finished);

        Assert.Equal([Claude, "attach", "22222222"], _tmux.Created.Single().Command);
        Assert.Equal(["sem:3"], _tmux.GoTargets);
    }

    [Fact]
    public void Send_compact_et_clear_sont_refuses_sur_une_terminee()
    {
        var finished = Views.Session(S2, kind: "background") with { State = SessionState.Finished };

        var ex = Assert.Throws<SemException>(() => Actions().Send(finished, "x"));
        Assert.Contains("terminée", ex.Message);
        Assert.Throws<SemException>(() => Actions().Compact(finished, null));
        Assert.Throws<SemException>(() => Actions().Clear(finished));
        Assert.Empty(_tmux.Sent);
    }

    // ---- filtre « vides » ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, null, true)]        // « projects-xx » : nom automatique absent
    [InlineData(null, "derived", true)]
    [InlineData(null, "user", false)]     // nommée par l'utilisateur
    [InlineData(null, "peer", false)]
    [InlineData("bg", "derived", false)]  // en arrière-plan : toujours affichée
    [InlineData("background", null, false)]
    public void Seules_les_vides_au_nom_automatique_et_non_bg_sont_masquees(string? kind, string? nameSource, bool hidden)
    {
        var s = Views.Session(kind: kind) with { State = SessionState.Idle, NameSource = nameSource };

        Assert.Equal(hidden, SessionFilter.IsEmpty(s));
    }

    [Fact]
    public void Le_nameSource_du_fichier_de_session_est_lu()
    {
        _dir.Write(".claude/sessions/10.json", JsonSerializer.Serialize(new { pid = 10, sessionId = S1, nameSource = "user" }));

        Assert.Equal("user", Assert.Single(NewCatalog(new() { [1] = 0, [10] = 1 }).Load()).NameSource);
    }
}
