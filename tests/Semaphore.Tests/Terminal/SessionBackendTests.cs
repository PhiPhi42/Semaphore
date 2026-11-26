using System.Text.Json;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Terminal;

public class TmuxSessionBackendTests
{
    private const string Bin = "/usr/local/bin/tmux";

    private readonly FakeRunner _runner = new();

    private TmuxSessionBackend NewBackend(string? binary = Bin) => new(new Tmux(_runner, () => null, () => binary));

    [Fact]
    public void List_traduit_les_panneaux_tmux_en_sessions_hebergees()
    {
        // session, index, pid, pane_id, in_mode, commande, @sem-name, @sem-attach, @sem-session, dead, start_command, @sem-role, @sem-name-since, fenêtre
        _runner.Handler = _ => new ProcessResult(0,
            "sem\t3\t51\t%7\t1\tclaude\tMon nom\tjob1\tsess1\t1\tclaude attach job1\t\t1700\tGame\n" +
            "sem\t0\t50\t%0\t0\tsem\t\t\t\t0\tenv sem dashboard\tdashboard@0.7.0\t\tTableau de bord\n", "");

        var sessions = NewBackend().List();

        Assert.Equal(2, sessions.Count);
        var game = sessions[0];
        Assert.Equal("%7", game.Id);
        Assert.Equal("sem:3", game.Target);
        Assert.Equal("sem", game.Group);
        Assert.Equal(3, game.Position);
        Assert.Equal("Game", game.Title);
        Assert.Equal(51, game.Pid);
        Assert.Equal("claude", game.ForegroundCommand);
        Assert.Equal("Mon nom", game.DisplayName);
        Assert.Equal(1700, game.DisplayNameSince);
        Assert.Equal("job1", game.AttachId);
        Assert.Equal("sess1", game.SessionId);
        Assert.Equal("claude attach job1", game.StartCommand);
        Assert.True(game.Exited);
        Assert.True(game.InputBlocked);
        Assert.Null(game.Role);
        Assert.True(sessions[1].IsDashboard());
    }

    [Fact]
    public void SessionsOnly_exclut_le_tableau_de_bord()
    {
        _runner.Handler = _ => new ProcessResult(0,
            "sem\t0\t50\t%0\t0\tsem\t\t\t\t0\tenv sem dashboard\tdashboard\t\tTableau de bord\n" +
            "sem\t1\t51\t%1\t0\tclaude\t\t\t\t0\tclaude\t\t\tGame\n", "");

        Assert.Equal(["sem:1"], NewBackend().SessionsOnly().Select(s => s.Target));
    }

    [Fact]
    public void Sans_tmux_le_backend_est_indisponible_et_la_liste_vide()
    {
        var backend = NewBackend(binary: null);

        Assert.False(backend.IsAvailable);
        Assert.Empty(backend.List());
        Assert.False(backend.GroupExists("sem"));
        Assert.Empty(_runner.Calls);
        Assert.True(NewBackend().IsAvailable);
        Assert.Equal("tmux", backend.Name);
    }

    [Fact]
    public void Les_operations_sont_deleguees_a_tmux_avec_les_memes_arguments()
    {
        var backend = NewBackend();

        backend.WriteLine("%7", "bonjour");
        Assert.Contains(_runner.Calls, c => c.Args.SequenceEqual(["send-keys", "-t", "%7", "-l", "--", "bonjour"]));
        Assert.Contains(_runner.Calls, c => c.Args.SequenceEqual(["send-keys", "-t", "%7", "Enter"]));

        _runner.Calls.Clear();
        backend.Rename("sem:3", "Nouveau");
        backend.Close("sem:3");
        backend.Restart("%7");
        backend.Move("sem:3", "sem:0");
        backend.Detach();

        Assert.Equal(["rename-window", "-t", "sem:3", "Nouveau"], _runner.Calls[0].Args);
        Assert.Equal(["kill-window", "-t", "sem:3"], _runner.Calls[1].Args);
        Assert.Equal(["respawn-pane", "-k", "-t", "%7"], _runner.Calls[2].Args);
        Assert.Equal(["move-window", "-d", "-s", "=sem:3", "-t", "=sem:0"], _runner.Calls[3].Args);
        Assert.Equal(["detach-client"], _runner.Calls[4].Args);
    }

    [Theory]
    [InlineData(HostedMetadata.DisplayName, "@sem-name")]
    [InlineData(HostedMetadata.DisplayNameSince, "@sem-name-since")]
    [InlineData(HostedMetadata.AttachId, "@sem-attach")]
    [InlineData(HostedMetadata.SessionId, "@sem-session")]
    [InlineData(HostedMetadata.Role, "@sem-role")]
    public void Les_metadonnees_sont_des_options_de_fenetre(HostedMetadata key, string option)
    {
        NewBackend().SetMetadata("sem:1", key, "v");

        Assert.Equal(["set-option", "-w", "-t", "sem:1", option, "v"], _runner.Calls.Single().Args);
    }

    [Fact]
    public void Create_cree_la_fenetre_a_l_index_demande_et_renvoie_sa_cible()
    {
        _runner.Handler = c => c.Args[0] switch
        {
            "has-session" => new ProcessResult(0, "", ""),
            "new-window" => new ProcessResult(0, "sem:0\n", ""),
            _ => new ProcessResult(0, "", "")
        };

        var target = NewBackend().Create(new HostedSessionSpec("sem", "Tableau de bord", "/tmp", ["env", "sem"], Position: 0));

        Assert.Equal("sem:0", target);
        var create = _runner.Calls.Single(c => c.Args[0] == "new-window");
        Assert.Equal("sem:0", create.Args[3]);
        Assert.Contains("Tableau de bord", create.Args);
    }

    [Fact]
    public void Un_echec_de_tmux_reste_une_SemException()
    {
        _runner.Handler = _ => new ProcessResult(1, "", "no such window");

        Assert.Throws<SemException>(() => NewBackend().Close("sem:9"));
    }
}

public class UnavailableSessionBackendTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Aucune_session_et_indisponible()
    {
        var backend = new UnavailableSessionBackend();

        Assert.False(backend.IsAvailable);
        Assert.Empty(backend.List());
        Assert.Empty(backend.SessionsOnly());
        Assert.False(backend.GroupExists("sem"));
    }

    [Fact]
    public void Chaque_action_leve_une_SemException_claire()
    {
        var backend = new UnavailableSessionBackend();
        Action[] actions =
        [
            () => backend.Create(new HostedSessionSpec("sem", "w", "d", ["claude"])),
            () => backend.Move("a", "b"),
            () => backend.WriteLine("a", "texte"),
            () => backend.Rename("a", "b"),
            () => backend.SetMetadata("a", HostedMetadata.Role, "v"),
            () => backend.Restart("a"),
            () => backend.Close("a"),
            () => backend.Go("a"),
            () => backend.Detach(),
            () => backend.ConfigureChrome("sem", "aide")
        ];

        foreach (var action in actions)
            Assert.Equal("Les sessions hébergées ne sont pas encore disponibles sous Windows (lot W2).", Assert.Throws<SemException>(action).Message);
    }

    [Fact]
    public void Le_message_peut_etre_remplace()
    {
        var ex = Assert.Throws<SemException>(() => new UnavailableSessionBackend("autre message").Detach());

        Assert.Equal("autre message", ex.Message);
    }

    [Fact]
    public void Le_poste_de_pilotage_est_desactive()
    {
        var control = new ControlPost(new UnavailableSessionBackend(), new SemOptions(), ["env", "sem"]);

        Assert.False(control.Enabled);
    }

    [Fact]
    public void Le_catalogue_liste_les_sessions_sans_hote_et_les_actions_echouent_proprement()
    {
        _dir.Write(".claude/sessions/123.json",
            JsonSerializer.Serialize(new { pid = 123, sessionId = "11111111-aaaa-bbbb-cccc-000000000001", cwd = "/p/proj", name = "demo", status = "idle" }));
        var options = new SemOptions { AgentsCacheTtl = TimeSpan.Zero };
        var cache = new TranscriptCache();
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var runner = new FakeRunner { Handler = _ => new ProcessResult(0, "[]", "") };
        var backend = new UnavailableSessionBackend();
        var catalog = new SessionCatalog(new SessionFileReader(_dir.Claude), new AgentsClient(runner, time, options, () => "claude"),
            backend, new FakeProcessTable(new() { [1] = 0, [123] = 1 }), new TranscriptLocator(_dir.Claude), cache, new SubagentReader(cache, time), options);

        var session = Assert.Single(catalog.Load());

        Assert.Equal("demo", session.Name);
        Assert.True(session.Alive);
        Assert.False(session.InTmux);

        var actions = new SessionActions(backend, options, () => "claude");
        Assert.Throws<SemException>(() => actions.Send(session, "salut")); // « pas dans tmux » : jamais d'envoi
        Assert.Throws<SemException>(() => actions.Go(session));
        Assert.Throws<SemException>(() => actions.Detach());
        Assert.Equal(0, actions.SyncWindowNames()); // liste vide : rien à renommer
    }
}
