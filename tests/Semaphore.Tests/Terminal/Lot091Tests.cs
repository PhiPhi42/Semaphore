using System.Text;
using Semaphore.Cli.Dashboard;
using Semaphore.Core;
using Semaphore.Core.Host;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Tests.Host;
using Semaphore.Tests.Support;
using Spectre.Console;
using Xunit.Abstractions;

namespace Semaphore.Tests.Terminal;

/// <summary>Lot 0.9.1 : rendu différentiel du tableau de bord, regroupement des entrées, un seul redimensionnement par attache, <c>claude agents</c> rare pour le panneau.</summary>
public class Lot091Tests(ITestOutputHelper output)
{
    private const string Esc = "\u001b";

    // ---- rendu différentiel ----

    [Fact]
    public void La_premiere_image_est_complete_une_image_identique_n_ecrit_rien()
    {
        var differ = new FrameDiffer();
        string[] frame = ["a", "b", "c"];

        var first = differ.Update(frame);
        var second = differ.Update(frame);

        Assert.Equal($"{Esc}[2J{Esc}[1;1H{Esc}[2Ka{Esc}[0m{Esc}[2;1H{Esc}[2Kb{Esc}[0m{Esc}[3;1H{Esc}[2Kc{Esc}[0m", first);
        Assert.Equal("", second);
    }

    [Fact]
    public void Seule_la_ligne_modifiee_est_ecrite()
    {
        var differ = new FrameDiffer();
        differ.Update(["a", "b", "c"]);

        var text = differ.Update(["a", "B", "c"]);

        Assert.Equal($"{Esc}[2;1H{Esc}[2KB{Esc}[0m", text); // effacée avant d'être écrite : jamais d'effacement après une ligne pleine largeur
    }

    [Fact]
    public void Les_lignes_qui_disparaissent_sont_effacees_et_les_nouvelles_ecrites()
    {
        var differ = new FrameDiffer();
        differ.Update(["a", "b", "c"]);

        Assert.Equal($"{Esc}[3;1H{Esc}[2K", differ.Update(["a", "b"]));
        Assert.Equal($"{Esc}[3;1H{Esc}[2Kz{Esc}[0m", differ.Update(["a", "b", "z"]));
    }

    [Fact]
    public void Apres_une_invalidation_l_image_est_complete_meme_identique()
    {
        var differ = new FrameDiffer();
        differ.Update(["a", "b"]);

        differ.Invalidate();
        var text = differ.Update(["a", "b"]);

        Assert.StartsWith($"{Esc}[2J", text, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[1;1H{Esc}[2Ka", text, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[2;1H{Esc}[2Kb", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_la_sortie_l_autowrap_est_retabli_et_le_curseur_se_place_sous_l_image()
    {
        var differ = new FrameDiffer();
        Assert.Equal($"{Esc}[?7h{Esc}[1;1H\r\n", differ.Exit()); // avant la première image

        differ.Update(["a", "b", "c", "d", "e"]);

        Assert.Equal($"{Esc}[?7h{Esc}[5;1H\r\n", differ.Exit()); // les invites suivantes s'impriment sous le tableau
        Assert.Equal($"{Esc}[?7l", FrameDiffer.DisableWrap);
    }

    [Fact]
    public void Une_image_de_rattrapage_reecrit_toutes_les_lignes_sans_effacer_l_ecran_au_plus_toutes_les_dix_secondes()
    {
        var time = new FakeTime(DateTimeOffset.UnixEpoch);
        var differ = new FrameDiffer(time);
        string[] frame = ["a", "b"];
        differ.Update(frame);

        time.Now += TimeSpan.FromSeconds(9);
        Assert.Equal("", differ.Update(frame)); // identique, pas encore l'heure

        time.Now += TimeSpan.FromSeconds(2);
        var catchUp = differ.Update(frame);
        Assert.Equal($"{Esc}[1;1H{Esc}[2Ka{Esc}[0m{Esc}[2;1H{Esc}[2Kb{Esc}[0m", catchUp);
        Assert.DoesNotContain($"{Esc}[2J", catchUp, StringComparison.Ordinal);

        time.Now += TimeSpan.FromSeconds(1);
        Assert.Equal("", differ.Update(frame)); // le délai repart de ce rattrapage
    }

    private static IAnsiConsole FakeRealConsole() => AnsiConsole.Create(new AnsiConsoleSettings
    {
        Ansi = AnsiSupport.Yes,
        ColorSystem = ColorSystemSupport.TrueColor,
        Out = new AnsiConsoleOutput(TextWriter.Null)
    });

    private static SessionView View(int i, SessionState state = SessionState.Idle) => new()
    {
        Id = $"id{i:00}", SessionId = $"sid{i:00}", Name = $"projet-{i}", Cwd = $"/p/projet-{i}", State = state, Alive = true, Pid = 1000 + i,
        Model = "claude-opus-4-5", ContextTokens = 10_000 * i, ContextMax = 200_000, TmuxTarget = $"sem:{i}", StartedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch
    };

    private static DashboardView Dashboard(IReadOnlyList<SessionView> sessions, string selected) =>
        new(sessions, null, selected, null, null, false, DensityMode.Auto, "Ctrl+b 0", DateTimeOffset.UnixEpoch, Inner: false);

    [Fact]
    public void Changer_de_ligne_selectionnee_n_ecrit_que_les_deux_lignes_touchees_et_bien_moins_qu_une_image_complete()
    {
        var sessions = Enumerable.Range(1, 12).Select(i => View(i, i % 3 == 0 ? SessionState.Running : SessionState.Idle)).ToList();
        var renderer = new DashboardRenderer();
        var offscreen = new OffscreenRenderer(FakeRealConsole());
        var differ = new FrameDiffer();

        var full = differ.Update(offscreen.Render(renderer.Render(Dashboard(sessions, "id01"), 120, 40), 120, 40));
        var same = differ.Update(offscreen.Render(renderer.Render(Dashboard(sessions, "id01"), 120, 40), 120, 40));
        var moved = differ.Update(offscreen.Render(renderer.Render(Dashboard(sessions, "id02"), 120, 40), 120, 40));

        var fullBytes = Encoding.UTF8.GetByteCount(full);
        var movedBytes = Encoding.UTF8.GetByteCount(moved);
        output.WriteLine($"image complète : {fullBytes} octets ; changement de ligne sélectionnée : {movedBytes} octets");
        Assert.Contains("projet-1", full, StringComparison.Ordinal);
        Assert.Equal("", same);
        Assert.True(movedBytes > 0, "la sélection a changé");
        Assert.True(movedBytes * 4 < fullBytes, $"{movedBytes} octets contre {fullBytes}");
        Assert.True(moved.Split($"{Esc}[2K").Length - 1 <= 4, "au plus les lignes de la sélection (anciennes et nouvelle) sont réécrites");
    }

    [Fact]
    public void Le_rendu_hors_ecran_est_rogne_en_bas_a_la_hauteur_du_terminal()
    {
        var offscreen = new OffscreenRenderer(FakeRealConsole());
        var rows = new Rows(Enumerable.Range(1, 30).Select(i => new Text($"ligne {i}")));

        var lines = offscreen.Render(rows, 80, 10);

        Assert.Equal(10, lines.Count);
        Assert.Contains("ligne 1", lines[0], StringComparison.Ordinal);
        Assert.Contains("ligne 10", lines[9], StringComparison.Ordinal);
    }

    // ---- boucle d'affichage ----

    private sealed class Script
    {
        internal int Pending, Version, Draws, Invalidations, Idles, Handled;
        internal (int, int) Size = (100, 30);
        internal int StopAtHandled = int.MaxValue;
        internal Action? OnIdle;
        internal bool Cancelled;
        internal readonly List<(int, int)> DrawnSizes = [];

        internal void Run() => new LiveLoop(
            inputAvailable: () => Pending > 0,
            handleInput: () =>
            {
                Pending--;
                Handled++;
                return Handled >= StopAtHandled;
            },
            version: () => Version,
            size: () => Size,
            invalidate: () => Invalidations++,
            draw: size =>
            {
                Draws++;
                DrawnSizes.Add(size);
            },
            cancelled: () => Cancelled,
            idle: () =>
            {
                Idles++;
                OnIdle?.Invoke();
            }).Run();
    }

    [Fact]
    public void Une_rafale_de_touches_ne_produit_qu_une_image()
    {
        var script = new Script { Pending = 20 };
        script.OnIdle = () => script.Cancelled = true;

        script.Run();

        Assert.Equal(20, script.Handled);
        Assert.Equal(1, script.Draws); // et non une image par touche
    }

    [Fact]
    public void Sans_rien_de_nouveau_aucune_image_et_un_changement_de_donnees_en_produit_une()
    {
        var script = new Script();
        var idles = 0;
        script.OnIdle = () =>
        {
            idles++;
            if (idles == 3) script.Version++;
            if (idles == 6) script.Cancelled = true;
        };

        script.Run();

        Assert.Equal(2, script.Draws); // première image + celle des nouvelles données ; rien entre les deux
        Assert.Equal(0, script.Invalidations);
    }

    [Fact]
    public void Un_changement_de_taille_invalide_l_image_et_redessine()
    {
        var script = new Script();
        var idles = 0;
        script.OnIdle = () =>
        {
            if (++idles == 2) script.Size = (80, 24);
            if (idles == 4) script.Cancelled = true;
        };

        script.Run();

        Assert.Equal(1, script.Invalidations);
        Assert.Equal(2, script.Draws);
        Assert.Equal([(100, 30), (80, 24)], script.DrawnSizes); // chaque image reçoit la taille lue pour elle
    }

    [Fact]
    public void Une_action_qui_quitte_l_affichage_arrete_la_boucle_sans_redessiner()
    {
        var script = new Script { Pending = 5, StopAtHandled = 3 };

        script.Run();

        Assert.Equal(3, script.Handled);
        Assert.Equal(0, script.Draws);
    }

    [Fact]
    public void Une_saisie_continue_ne_fige_pas_l_affichage_au_dela_d_un_lot()
    {
        var script = new Script { Pending = LiveLoop.MaxBatch * 2 + 10 };
        var passes = 0;
        script.OnIdle = () => script.Cancelled = true;
        // chaque image laisse le temps d'une nouvelle passe : le lot est borné
        var loop = new LiveLoop(() => script.Pending > 0, () =>
        {
            script.Pending--;
            script.Handled++;
            return false;
        }, () => 0, () => (1, 1), () => { }, _ =>
        {
            script.Draws++;
            if (++passes == 3) script.Cancelled = true;
        }, () => script.Cancelled, () => { });

        loop.Run();

        Assert.Equal(3, script.Draws);
        Assert.Equal(LiveLoop.MaxBatch * 2 + 10 - script.Pending, script.Handled);
        Assert.True(script.Handled <= LiveLoop.MaxBatch * 3);
    }

    // ---- attache : un seul redimensionnement ----

    private static HostedSession Hosted(int cols, int rows) =>
        new() { Id = "s1", Target = "sem:1", Group = "sem", Position = 1, Title = "Alpha", Pid = 101, Cols = cols, Rows = rows };

    private static (IReadOnlyList<HostRequest> Requests, int ListCalls) Attach(int cols, int rows, HostedSession session, IAttachPanel? panel = null)
    {
        var terminal = new FakeTerminal { CurrentSize = (cols, rows) };
        var channel = new FakeChannel();
        var listCalls = 0;
        var client = new AttachClient(terminal, () => channel, () =>
        {
            Interlocked.Increment(ref listCalls);
            return [session];
        }, panel, Timeout.InfiniteTimeSpan, silenceBeforeRedraw: Timeout.InfiniteTimeSpan);
        var run = new RunningAttach(client, "sem:1");
        TextCollector.Eventually(() => channel.Requests.Count >= 1, "requête d'attache");
        Thread.Sleep(150); // laisse partir un éventuel redimensionnement supplémentaire (pause de 40 ms avant le second)
        var requestsBeforeEnd = channel.Requests.ToList();
        channel.Event(HostEvent.Closed);
        _ = run.Result;
        return (requestsBeforeEnd, Volatile.Read(ref listCalls));
    }

    [Fact]
    public void Un_pseudo_terminal_d_une_autre_taille_n_a_qu_un_redimensionnement_celui_de_l_attache()
    {
        var (requests, _) = Attach(100, 30, Hosted(120, 30)); // créé en 120x30, client en 100x30

        var only = Assert.Single(requests);
        Assert.Equal((HostOps.Attach, 100, 30), (only.Op, only.Cols!.Value, only.Rows!.Value));
    }

    [Fact]
    public void Un_pseudo_terminal_deja_a_la_bonne_taille_recoit_le_coup_de_colonnes_moins_un_puis_la_taille()
    {
        var (requests, _) = Attach(100, 30, Hosted(100, 30));

        Assert.Equal([HostOps.Attach, HostOps.Resize, HostOps.Resize], requests.Select(r => r.Op));
        Assert.Equal([100, 99, 100], requests.Select(r => r.Cols!.Value));
    }

    [Fact]
    public void Une_liste_perimee_qui_laisse_l_ecran_vide_est_rattrapee_par_le_silence_de_la_session()
    {
        var terminal = new FakeTerminal { CurrentSize = (100, 30) };
        var channel = new FakeChannel();
        // la liste dit 120x30 (donc « un redimensionnement suffira »), mais le pseudo-terminal est en réalité déjà en 100x30 : aucun redessin
        var client = new AttachClient(terminal, () => channel, () => [Hosted(120, 30)], null, Timeout.InfiniteTimeSpan,
            silenceBeforeRedraw: TimeSpan.FromMilliseconds(80));
        var run = new RunningAttach(client, "sem:1");

        TextCollector.Eventually(() => channel.Requests.Count >= 3, "le coup de rattrapage après le silence");
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.Equal([HostOps.Attach, HostOps.Resize, HostOps.Resize], channel.Requests.Select(r => r.Op));
        Assert.Equal([100, 99, 100], channel.Requests.Select(r => r.Cols!.Value));
    }

    [Fact]
    public void Une_session_qui_repond_apres_l_attache_n_a_pas_de_coup_de_rattrapage()
    {
        var terminal = new FakeTerminal { CurrentSize = (100, 30) };
        var channel = new FakeChannel();
        var client = new AttachClient(terminal, () => channel, () => [Hosted(120, 30)], null, Timeout.InfiniteTimeSpan,
            silenceBeforeRedraw: TimeSpan.FromMilliseconds(300));
        var run = new RunningAttach(client, "sem:1");
        TextCollector.Eventually(() => channel.Requests.Count >= 1, "attache");

        channel.Output("redessin de Claude");
        terminal.WaitForText("redessin de Claude");
        Thread.Sleep(400);
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.Single(channel.Requests);
    }

    [Fact]
    public void Une_liste_incoherente_avec_les_tailles_que_ce_client_a_demandees_n_est_pas_crue()
    {
        var terminal = new FakeTerminal { CurrentSize = (100, 30) };
        FakeChannel first = new(), second = new(), third = new();
        var channels = new Queue<FakeChannel>([first, second, third]);
        HostedSession[] stale =
        [
            Hosted(120, 30), // la liste ne bouge pas : elle dit toujours 120x30 pour sem:1
            new() { Id = "s3", Target = "sem:3", Group = "sem", Position = 3, Title = "Gamma", Pid = 103, Cols = 120, Rows = 30 }
        ];
        var client = new AttachClient(terminal, () => channels.Dequeue(), () => stale, null, Timeout.InfiniteTimeSpan,
            silenceBeforeRedraw: Timeout.InfiniteTimeSpan);
        var run = new RunningAttach(client, "sem:1");

        TextCollector.Eventually(() => first.Requests.Count >= 1, "attache à sem:1 : la liste est cohérente, un seul redimensionnement");
        terminal.Type("n");
        TextCollector.Eventually(() => second.Requests.Count >= 1, "attache à sem:3");
        terminal.Type("p");
        TextCollector.Eventually(() => third.Requests.Count >= 3, "retour à sem:1 : la liste (120x30) contredit ce que ce client a demandé (100x30)");
        terminal.Type("d");
        _ = run.Result;

        Assert.Single(first.Requests);
        Assert.Equal([HostOps.Attach, HostOps.Resize, HostOps.Resize], third.Requests.Select(r => r.Op));
    }

    [Fact]
    public void Une_taille_inconnue_garde_le_coup_de_colonnes_moins_un()
    {
        var (requests, _) = Attach(100, 30, Hosted(0, 0));

        Assert.Equal(3, requests.Count);
    }

    [Fact]
    public void Avec_le_panneau_la_session_creee_en_pleine_hauteur_s_ajuste_aux_lignes_moins_deux_en_un_seul_redimensionnement()
    {
        var (requests, _) = Attach(100, 30, Hosted(100, 30), new AttachPanelTests.FakePanel());

        var only = Assert.Single(requests);
        Assert.Equal((HostOps.Attach, 100, 28), (only.Op, only.Cols!.Value, only.Rows!.Value)); // 30 → 28 : c'est déjà un redimensionnement
    }

    [Fact]
    public void L_hote_n_est_interroge_qu_une_fois_a_l_attache()
    {
        Assert.Equal(1, Attach(100, 30, Hosted(120, 30)).ListCalls);
        Assert.Equal(1, Attach(100, 30, Hosted(120, 30), new AttachPanelTests.FakePanel()).ListCalls);
    }

    // ---- claude agents rare pour le panneau ----

    [Fact]
    public void Le_panneau_tolere_un_resultat_de_claude_agents_plus_ancien_que_le_delai_habituel()
    {
        var runner = new FakeRunner { Handler = _ => new ProcessResult(0, "[]", "") };
        var time = new FakeTime(DateTimeOffset.UnixEpoch);
        var agents = new AgentsClient(runner, time, new SemOptions { AgentsCacheTtl = TimeSpan.FromSeconds(5) }, () => "claude");

        agents.List(includeAll: true);
        time.Now += TimeSpan.FromSeconds(6);
        agents.List(includeAll: true, maxAge: SessionCatalog.PanelAgentsMaxAge); // 6 s < 15 s : pas d'appel
        Assert.Single(runner.Calls);

        time.Now += TimeSpan.FromSeconds(10);
        agents.List(includeAll: true, maxAge: SessionCatalog.PanelAgentsMaxAge); // 16 s : appel
        Assert.Equal(2, runner.Calls.Count);

        time.Now += TimeSpan.FromSeconds(6);
        agents.List(includeAll: true); // le tableau de bord garde son délai de 5 s
        Assert.Equal(3, runner.Calls.Count);
    }
}
