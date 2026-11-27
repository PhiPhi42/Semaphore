using Semaphore.Cli.Commands;
using Semaphore.Cli.Dashboard;
using Semaphore.Core;
using Semaphore.Core.Host;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Tests.Host;
using Semaphore.Tests.Support;
using Spectre.Console;

namespace Semaphore.Tests.Terminal;

/// <summary>Lot 0.10.1 : question « garder ou tout arrêter ? » en quittant (backend natif), <c>sem host stop</c>, version de l'hôte, attente de l'arrêt réel.</summary>
public class Lot0101Tests
{
    // ---- question de sortie ----

    private static ConsoleKeyInfo Key(char c, ConsoleKey key = default) => new(c, key, false, false, false);

    private static ExitChoice Ask(int sessions, int working, params ConsoleKeyInfo[] keys)
    {
        var queue = new Queue<ConsoleKeyInfo>(keys);
        return ExitPrompt.Ask(sessions, working, () => queue.Count > 0 ? queue.Dequeue() : throw new InvalidOperationException("plus de touches"), _ => { });
    }

    [Fact]
    public void Entree_ou_g_gardent_les_sessions_par_defaut()
    {
        Assert.Equal(ExitChoice.Keep, Ask(3, 0, Key('\r', ConsoleKey.Enter)));
        Assert.Equal(ExitChoice.Keep, Ask(3, 0, Key('g', ConsoleKey.G)));
        Assert.Equal(ExitChoice.Keep, Ask(3, 0, Key('G', ConsoleKey.G)));
    }

    [Fact]
    public void T_arrete_tout_Echap_annule_et_les_autres_touches_sont_ignorees()
    {
        Assert.Equal(ExitChoice.StopAll, Ask(3, 0, Key('t', ConsoleKey.T)));
        Assert.Equal(ExitChoice.Cancel, Ask(3, 0, Key('\u001b', ConsoleKey.Escape)));
        Assert.Equal(ExitChoice.StopAll, Ask(3, 0, Key('x', ConsoleKey.X), Key('q', ConsoleKey.Q), Key(' ', ConsoleKey.Spacebar), Key('t', ConsoleKey.T)));
    }

    [Fact]
    public void Sans_terminal_pour_repondre_rien_n_est_detruit()
    {
        Assert.Equal(ExitChoice.Keep, Ask(3, 0)); // la lecture échoue : on garde
    }

    [Fact]
    public void La_question_indique_le_nombre_de_sessions_et_celles_qui_travaillent()
    {
        var asked = new List<string>();
        ExitPrompt.Ask(3, 2, () => Key('\r', ConsoleKey.Enter), asked.Add);

        var plain = Markup.Remove(Assert.Single(asked));
        Assert.Equal("Quitter sem : ⏎/g garder les 3 sessions (2 au travail) en arrière-plan · t tout arrêter · Échap annuler", plain);
        Assert.Equal("Quitter sem : ⏎/g garder la session en arrière-plan · t tout arrêter · Échap annuler", Markup.Remove(ExitPrompt.Question(1, 0)));
    }

    [Fact]
    public void Les_messages_de_fin_disent_ce_qui_continue_ou_ce_qui_est_arrete()
    {
        Assert.Equal("sem quitté — 3 sessions continuent en arrière-plan (sem host stop pour tout arrêter).", ExitPrompt.Message(ExitChoice.Keep, 3));
        Assert.Equal("sem quitté — 1 session continue en arrière-plan (sem host stop pour tout arrêter).", ExitPrompt.Message(ExitChoice.Keep, 1));
        var stopped = ExitPrompt.Message(ExitChoice.StopAll, 2, HostStopResult.Stopped);
        Assert.Contains("hôte arrêté (2 sessions fermées)", stopped, StringComparison.Ordinal);
        Assert.Contains("reprenables", stopped, StringComparison.Ordinal);
        Assert.Contains("claude --resume", stopped, StringComparison.Ordinal);
        Assert.Contains("ne s'est pas arrêté", ExitPrompt.Message(ExitChoice.StopAll, 2, HostStopResult.Timeout), StringComparison.Ordinal);
    }

    [Fact]
    public void Une_version_differente_de_l_hote_est_signalee()
    {
        Assert.Equal("hôte 0.8.0 encore actif (sem 0.10.1) : sem host stop pour passer à la nouvelle version.",
            ExitPrompt.VersionNotice(new HostStatus("0.8.0", 10, 2), "0.10.1"));
        Assert.Null(ExitPrompt.VersionNotice(new HostStatus("0.10.1", 10, 2), "0.10.1"));
        Assert.Null(ExitPrompt.VersionNotice(null, "0.10.1"));
    }

    // ---- sem host stop ----

    private sealed class FakeHost(HostStatus? status, HostStopResult result = HostStopResult.Stopped) : IHostLifecycle
    {
        internal int Stops;
        public HostStatus? Status() => status;

        public HostStopResult Stop(TimeSpan? timeout = null)
        {
            Stops++;
            return result;
        }
    }

    private static (int Code, List<string> Output, int Confirmations) Stop(FakeHost host, bool yes = false, bool interactive = true, bool answer = true)
    {
        var output = new List<string>();
        var confirmations = 0;
        var code = HostStopper.Run(host, yes, interactive, _ =>
        {
            confirmations++;
            return answer;
        }, output.Add);
        return (code, output, confirmations);
    }

    [Fact]
    public void Sans_hote_rien_a_arreter()
    {
        var host = new FakeHost(null);

        var (code, output, confirmations) = Stop(host);

        Assert.Equal(0, code);
        Assert.Equal(["Aucun hôte en cours."], output);
        Assert.Equal((0, 0), (host.Stops, confirmations));
    }

    [Fact]
    public void Avec_des_sessions_la_confirmation_est_demandee_et_un_refus_laisse_tout_tourner()
    {
        var host = new FakeHost(new HostStatus("0.10.1", 10, 2));

        var (code, output, confirmations) = Stop(host, answer: false);

        Assert.Equal(1, code);
        Assert.Equal(1, confirmations);
        Assert.Equal(0, host.Stops);
        Assert.Contains("Annulé", output.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Avec_des_sessions_et_une_confirmation_l_hote_est_arrete_et_le_message_dit_que_les_conversations_sont_reprenables()
    {
        var host = new FakeHost(new HostStatus("0.10.1", 10, 2));

        var (code, output, confirmations) = Stop(host);

        Assert.Equal(0, code);
        Assert.Equal((1, 1), (host.Stops, confirmations));
        Assert.Contains("Hôte arrêté (2 session(s) fermée(s))", output.Single(), StringComparison.Ordinal);
        Assert.Contains("reprenables", output.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Yes_passe_la_confirmation_et_sans_session_elle_n_est_pas_demandee()
    {
        var withYes = new FakeHost(new HostStatus("0.10.1", 10, 2));
        var empty = new FakeHost(new HostStatus("0.10.1", 10, 0));

        Assert.Equal(0, Stop(withYes, yes: true).Code);
        Assert.Equal(1, withYes.Stops);
        Assert.Equal(0, Stop(withYes, yes: true).Confirmations);
        var (code, output, confirmations) = Stop(empty);

        Assert.Equal((0, 0, 1), (code, confirmations, empty.Stops));
        Assert.Equal("[green]✓[/] Hôte arrêté.", output.Single());
    }

    [Fact]
    public void Sans_terminal_des_sessions_en_cours_exigent_yes()
    {
        var host = new FakeHost(new HostStatus("0.10.1", 10, 2));

        var (code, output, _) = Stop(host, interactive: false);

        Assert.Equal(1, code);
        Assert.Equal(0, host.Stops);
        Assert.Contains("--yes", output.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Un_hote_qui_ne_s_arrete_pas_dans_le_delai_est_signale()
    {
        var host = new FakeHost(new HostStatus("0.10.1", 10, 1), HostStopResult.Timeout);

        var (code, output, _) = Stop(host, yes: true);

        Assert.Equal(1, code);
        Assert.Contains("ne s'est pas arrêté", output.Single(), StringComparison.Ordinal);
    }

    // ---- l'hôte réel : état et arrêt ----

    [Fact]
    public void Le_statut_donne_la_version_et_le_nombre_de_sessions_en_vie_et_l_arret_attend_la_fin_de_l_hote()
    {
        using var harness = new HostHarness();
        var empty = harness.Backend.Status();
        Assert.Equal(new HostStatus("test", Environment.ProcessId, 0), empty);

        harness.Backend.Create(harness.Spec("a"));
        harness.Backend.Create(harness.Spec("b"));
        Assert.Equal(2, harness.Backend.Status()!.Sessions);

        var result = harness.Backend.Stop(TimeSpan.FromSeconds(20));

        Assert.Equal(HostStopResult.Stopped, result);
        Assert.True(harness.Host.Stopped.IsCompleted); // l'hôte est réellement arrêté au retour
        Assert.False(HostClient.CanConnect(harness.SocketPath));
        Assert.Null(harness.Backend.Status());
        Assert.Equal(HostStopResult.NoHost, harness.Backend.Stop());
    }

    [Fact]
    public void Sans_hote_le_statut_est_vide_et_rien_n_est_demarre()
    {
        var dir = TestChild.NewTempDir();
        var backend = new NativeSessionBackend(new HostClient(Path.Combine(dir, "h.sock")));

        Assert.Null(backend.Status());
        Assert.Equal(HostStopResult.NoHost, backend.Stop());
    }

    [Fact]
    public void Seul_le_backend_natif_a_un_cycle_de_vie_donc_tmux_ne_pose_aucune_question()
    {
        var options = new SemOptions();

        Assert.Null(new SessionActions(new TmuxSessionBackend(new FakeTmux()), options).HostLifecycle);
        Assert.NotNull(new SessionActions(new NativeSessionBackend(new HostClient(Path.Combine(TestChild.NewTempDir(), "h.sock"))), options).HostLifecycle);
    }

    // ---- Ctrl+b d : l'écran alternatif reste à l'appelant quand il le demande ----

    private static AttachResult Detach(bool leaveAlternateScreen, out FakeTerminal terminal)
    {
        terminal = new FakeTerminal();
        var channel = new FakeChannel();
        HostedSession[] sessions = [new() { Id = "s1", Target = "sem:1", Group = "sem", Position = 1, Title = "Alpha", Pid = 101 }];
        var client = new AttachClient(terminal, () => channel, () => sessions, leaveAlternateScreenOnQuit: leaveAlternateScreen);
        var run = new RunningAttach(client, "sem:1");
        TextCollector.Eventually(() => channel.Requests.Count >= 3, "attache");
        terminal.Type("\u0002d");
        return run.Result;
    }

    [Fact]
    public void Ctrl_b_d_garde_l_ecran_alternatif_quand_l_appelant_pose_la_question_et_le_quitte_sinon()
    {
        var kept = Detach(leaveAlternateScreen: false, out var keptTerminal);
        var left = Detach(leaveAlternateScreen: true, out var leftTerminal);

        Assert.True(kept.QuitRequested);
        Assert.True(left.QuitRequested);
        Assert.Equal([true], keptTerminal.AlternateScreenChanges); // la question s'affiche avant de quitter l'écran alternatif
        Assert.Equal([true, false], leftTerminal.AlternateScreenChanges); // comportement d'avant
    }
}
