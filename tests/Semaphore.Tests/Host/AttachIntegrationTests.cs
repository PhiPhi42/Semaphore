using Semaphore.Core;
using Semaphore.Core.Host;
using Semaphore.Core.Terminal;

namespace Semaphore.Tests.Host;

/// <summary>Attache complète : vrai hôte, vrai pseudo-terminal et faux programme console, terminal de l'utilisateur simulé.</summary>
public class AttachIntegrationTests
{
    private static AttachClient ClientFor(HostHarness harness, FakeTerminal terminal) =>
        new(terminal, () => harness.Client.Open(autoStart: false), harness.Backend.List);

    [Fact]
    public void Attache_echo_detachement_puis_reattache_a_la_meme_session()
    {
        using var harness = new HostHarness();
        var target = harness.Backend.Create(harness.Spec("jeu"));
        var terminal = new FakeTerminal();

        var first = new RunningAttach(ClientFor(harness, terminal), target);
        terminal.Type("bonjour\r");
        terminal.WaitForText("GOT:bonjour");
        terminal.Type("\u0002d");
        var detached = first.Result;

        Assert.Equal(AttachExit.Detached, detached.Exit);
        Assert.True(terminal.RawRestored);
        Assert.Contains("\u001b]0;sem · jeu — Ctrl+b 0 tableau de bord\u0007", terminal.Output);
        Assert.False(harness.Backend.List().Single().Exited); // la session continue sans client

        var second = new RunningAttach(ClientFor(harness, terminal), target);
        terminal.Type("encore\r");
        terminal.WaitForText("GOT:encore");
        terminal.Type("\u0002d");
        Assert.Equal(AttachExit.Detached, second.Result.Exit);
    }

    [Fact]
    public void La_taille_du_terminal_de_l_utilisateur_est_celle_de_la_session_apres_le_redessin()
    {
        using var harness = new HostHarness();
        var target = harness.Backend.Create(harness.Spec("taille"));
        var terminal = new FakeTerminal { CurrentSize = (90, 25) };

        var run = new RunningAttach(ClientFor(harness, terminal), target);
        TextCollector.Eventually(() =>
        {
            terminal.Type("size\r");
            Thread.Sleep(100);
            return terminal.Text.Contains("SIZE 90x25", StringComparison.Ordinal);
        }, "SIZE 90x25");
        terminal.ChangeSize(70, 20);
        TextCollector.Eventually(() =>
        {
            terminal.Type("size\r");
            Thread.Sleep(100);
            return terminal.Text.Contains("SIZE 70x20", StringComparison.Ordinal);
        }, "SIZE 70x20");
        terminal.Type("\u0002d");

        Assert.Equal(AttachExit.Detached, run.Result.Exit);
    }

    [Fact]
    public void La_fin_de_la_session_attachee_ramene_au_tableau_de_bord_avec_son_code()
    {
        using var harness = new HostHarness();
        var target = harness.Backend.Create(harness.Spec("fin"));
        var terminal = new FakeTerminal();

        var run = new RunningAttach(ClientFor(harness, terminal), target);
        terminal.Type("exit 5\r");

        var result = run.Result;
        Assert.Equal(AttachExit.SessionEnded, result.Exit);
        Assert.Contains("(code 5)", result.Message);
        Assert.True(harness.Backend.List().Single().Exited); // restée listée, comme remain-on-exit
    }

    [Fact]
    public void Une_deuxieme_attache_remplace_la_premiere_qui_revient_au_tableau_de_bord()
    {
        using var harness = new HostHarness();
        var target = harness.Backend.Create(harness.Spec("partagee"));
        var terminalOne = new FakeTerminal();
        var terminalTwo = new FakeTerminal();

        var one = new RunningAttach(ClientFor(harness, terminalOne), target);
        terminalOne.Type("un\r");
        terminalOne.WaitForText("GOT:un");
        var two = new RunningAttach(ClientFor(harness, terminalTwo), target);

        Assert.Equal(AttachExit.Replaced, one.Result.Exit);
        terminalTwo.Type("deux\r");
        terminalTwo.WaitForText("GOT:deux");
        terminalTwo.Type("\u0002d");
        Assert.Equal(AttachExit.Detached, two.Result.Exit);
    }

    [Fact]
    public void Le_backend_natif_attache_dans_le_terminal_courant_et_garde_l_issue()
    {
        using var harness = new HostHarness();
        var terminal = new FakeTerminal();
        var backend = new NativeSessionBackend(harness.Client, terminal);
        var target = backend.Create(harness.Spec("go"));

        terminal.Type("\u0002d"); // Ctrl+b d dès l'attache : l'entrée attend dans le terminal
        backend.Go(target);
        var detached = backend.TakeLastAttach();
        terminal.Type("\u00020");
        backend.Go(target);
        var dashboard = backend.TakeLastAttach();

        Assert.True(detached!.QuitRequested);
        Assert.Equal(AttachExit.Dashboard, dashboard!.Exit);
        Assert.Null(backend.TakeLastAttach()); // lue une seule fois

        backend.Detach(); // depuis le tableau de bord : quitter
        Assert.True(backend.TakeLastAttach()!.QuitRequested);
    }

    [Fact]
    public void Sans_terminal_ou_sans_session_l_attache_echoue_clairement()
    {
        using var harness = new HostHarness();

        Assert.Contains("terminal interactif", Assert.Throws<SemException>(() => harness.Backend.Go("sem:1")).Message);
        var backend = new NativeSessionBackend(harness.Client, new FakeTerminal());
        Assert.Contains("introuvable", Assert.Throws<SemException>(() => backend.Go("sem:7")).Message);
    }
}
