using System.Text;
using Semaphore.Core;
using Semaphore.Core.Host;
using Semaphore.Core.Terminal;

namespace Semaphore.Tests.Host;

/// <summary>Boucle d'attache avec un terminal et des canaux simulés : relais, préfixe, navigation, fin de session, restauration du terminal.</summary>
public class AttachClientTests
{
    private static HostedSession Session(string id, int position, string title, string group = "sem", bool exited = false, string? role = null) =>
        new() { Id = id, Target = $"{group}:{position}", Group = group, Position = position, Title = title, Pid = 100 + position, Exited = exited, Role = role };

    private static readonly HostedSession[] Sessions =
    [
        Session("s0", 0, "Tableau", role: "dashboard"),
        Session("s1", 1, "Alpha"),
        Session("s2", 2, "Beta", exited: true),
        Session("s3", 3, "Gamma"),
        Session("s9", 1, "Ailleurs", group: "autre")
    ];

    private sealed class Rig
    {
        internal readonly FakeTerminal Terminal = new();
        internal readonly List<FakeChannel> Channels = [];
        private readonly Queue<FakeChannel> _toOpen = new();

        internal FakeChannel Prepare()
        {
            var channel = new FakeChannel();
            _toOpen.Enqueue(channel);
            return channel;
        }

        internal AttachClient Client(Func<IReadOnlyList<HostedSession>>? list = null) =>
            new(Terminal, () =>
            {
                if (_toOpen.Count == 0) throw new SemException("Hôte injoignable.");
                var channel = _toOpen.Dequeue();
                Channels.Add(channel);
                return channel;
            }, list ?? (() => Sessions));
    }

    private static void WaitForRequests(FakeChannel channel, int count) =>
        TextCollector.Eventually(() => channel.Requests.Count >= count, $"{count} requête(s) vers l'hôte");

    private static void WaitForInput(FakeChannel channel, string expected) =>
        TextCollector.Eventually(() => Encoding.UTF8.GetString(channel.Inputs) == expected, $"entrée « {expected} » reçue par l'hôte (reçu : {Encoding.UTF8.GetString(channel.Inputs)})");

    [Fact]
    public void L_entree_est_relayee_vers_l_hote_et_la_sortie_vers_l_ecran()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");

        WaitForRequests(channel, 3);
        rig.Terminal.Type("bonjour é\r");
        WaitForInput(channel, "bonjour é\r");
        channel.Output("\u001b[31mrouge\u001b[0m reçu\r\n");
        rig.Terminal.WaitForText("rouge reçu");
        channel.Event(HostEvent.Exited, 3);

        var result = run.Result;
        Assert.Equal(AttachExit.SessionEnded, result.Exit);
        Assert.Equal("sem:1", result.Target);
        Assert.Contains("« Alpha » s'est terminée (code 3)", result.Message);
        Assert.True(rig.Terminal.RawEntered);
        Assert.True(rig.Terminal.RawRestored);
        Assert.True(channel.Disposed);
    }

    [Fact]
    public void L_attache_demande_la_taille_du_client_puis_force_un_redessin_et_pose_le_titre()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");

        WaitForRequests(channel, 3);
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.Collection(channel.Requests,
            r => Assert.Equal((HostOps.Attach, "sem:1", 100, 30), (r.Op, r.Target, r.Cols!.Value, r.Rows!.Value)),
            r => Assert.Equal((HostOps.Resize, 99, 30), (r.Op, r.Cols!.Value, r.Rows!.Value)), // colonnes − 1
            r => Assert.Equal((HostOps.Resize, 100, 30), (r.Op, r.Cols!.Value, r.Rows!.Value))); // puis la vraie taille
        Assert.Contains("\u001b]0;sem · Alpha — Ctrl+b 0 tableau de bord\u0007", rig.Terminal.Output);
    }

    [Fact]
    public void Un_redimensionnement_du_terminal_est_transmis_a_la_session()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.ChangeSize(80, 24);
        WaitForRequests(channel, 4);
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        var last = channel.Requests[3];
        Assert.Equal((HostOps.Resize, "sem:1", 80, 24), (last.Op, last.Target, last.Cols!.Value, last.Rows!.Value));
    }

    [Fact]
    public void Ctrl_b_d_detache_et_demande_de_quitter_sans_rien_transmettre_de_plus()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("x\u0002dy");

        var result = run.Result;
        Assert.Equal(AttachExit.Detached, result.Exit);
        Assert.True(result.QuitRequested);
        Assert.Equal("x", Encoding.UTF8.GetString(channel.Inputs)); // ni le préfixe, ni la commande, ni ce qui suit
        Assert.True(rig.Terminal.RawRestored);
        Assert.True(channel.Disposed);
    }

    [Fact]
    public void Ctrl_b_0_revient_au_tableau_de_bord()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("\u00020");

        var result = run.Result;
        Assert.Equal(AttachExit.Dashboard, result.Exit);
        Assert.False(result.QuitRequested);
        Assert.Empty(channel.Inputs);
    }

    [Fact]
    public void Ctrl_b_Ctrl_b_envoie_un_vrai_Ctrl_b_et_une_autre_touche_est_ignoree()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("\u0002\u0002");
        rig.Terminal.Type("\u0002x");
        rig.Terminal.Type("fin");
        TextCollector.Eventually(() => Encoding.UTF8.GetString(channel.Inputs) == "\u0002fin", "Ctrl+b puis fin");
        rig.Terminal.Type("\u0002d");

        Assert.Equal(AttachExit.Detached, run.Result.Exit);
        Assert.Equal("\u0002fin", Encoding.UTF8.GetString(channel.Inputs));
    }

    [Fact]
    public void N_et_P_passent_a_la_session_suivante_ou_precedente_sans_compter_le_tableau_de_bord_ni_les_sessions_terminees()
    {
        var rig = new Rig();
        var channels = Enumerable.Range(0, 5).Select(_ => rig.Prepare()).ToList();
        var run = new RunningAttach(rig.Client(), "sem:1");

        // sem:1 → n → sem:3 (sem:2 est terminée) → n → sem:1 (le tableau de bord sem:0 est sauté) → p → sem:3 → p → sem:1 → d
        string[] keys = ["\u0002n", "\u0002n", "\u0002p", "\u0002p", "\u0002d"];
        for (var i = 0; i < keys.Length; i++)
        {
            WaitForRequests(channels[i], 3);
            rig.Terminal.Type(keys[i]);
        }

        var result = run.Result;
        Assert.Equal(AttachExit.Detached, result.Exit);
        Assert.Equal("sem:1", result.Target);
        Assert.Equal(["sem:1", "sem:3", "sem:1", "sem:3", "sem:1"], rig.Channels.Select(c => c.Requests[0].Target));
        Assert.All(rig.Channels, c => Assert.True(c.Disposed));
        Assert.Equal([true, false], rig.Terminal.AlternateScreenChanges); // une seule entrée en écran alternatif, gardée d'une attache à l'autre
        Assert.Equal(5, rig.Terminal.Output.Split("\u001b[?25h\u001b]0;sem").Length - 1); // modes réinitialisés à chaque changement et à la fin
    }

    [Fact]
    public void Sans_autre_session_N_et_P_sont_sans_effet()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var alone = new[] { Session("s1", 1, "Seule") };
        var run = new RunningAttach(rig.Client(() => alone), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("\u0002n\u0002p");
        rig.Terminal.Type("ok");
        WaitForInput(channel, "ok");
        rig.Terminal.Type("\u0002d");

        Assert.Equal(AttachExit.Detached, run.Result.Exit);
        Assert.Single(rig.Channels);
    }

    [Theory]
    [InlineData(HostEvent.Replaced, AttachExit.Replaced, "un autre terminal")]
    [InlineData(HostEvent.Closed, AttachExit.Closed, "a été fermée")]
    public void Une_attache_remplacee_ou_une_session_fermee_ramene_au_tableau_de_bord_avec_un_message(string kind, AttachExit exit, string expected)
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:3");
        WaitForRequests(channel, 3);

        channel.Event(kind);

        var result = run.Result;
        Assert.Equal(exit, result.Exit);
        Assert.Contains("Gamma", result.Message);
        Assert.Contains(expected, result.Message);
    }

    [Fact]
    public void Une_connexion_perdue_est_signalee()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        channel.HostHangsUp();

        var result = run.Result;
        Assert.Equal(AttachExit.HostLost, result.Exit);
        Assert.Contains("ne répond plus", result.Message);
        Assert.True(rig.Terminal.RawRestored);
    }

    [Fact]
    public void Un_terminal_ferme_detache()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.CloseInput();

        Assert.Equal(AttachExit.Detached, run.Result.Exit);
    }

    [Fact]
    public void Les_modes_laisses_par_le_programme_sont_reinitialises_a_la_sortie()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);
        channel.Output("\u001b[?1049h\u001b[?1003h\u001b[?1006h\u001b[?2004h\u001b[?25l");

        TextCollector.Eventually(() => rig.Terminal.Output.Contains("\u001b[?25l", StringComparison.Ordinal), "sortie du programme à l'écran");
        rig.Terminal.Type("\u0002d");
        _ = run.Result;

        var output = rig.Terminal.Output;
        var reset = output[output.LastIndexOf("\u001b[?1000l", StringComparison.Ordinal)..];
        foreach (var mode in new[] { "1000", "1002", "1003", "1006", "2004" })
            Assert.Contains($"\u001b[?{mode}l", reset);
        Assert.Contains("\u001b[?25h", reset); // curseur visible
        Assert.True(output.LastIndexOf("\u001b[?25h", StringComparison.Ordinal) > output.LastIndexOf("\u001b[?25l", StringComparison.Ordinal));
    }

    [Fact]
    public void Le_retour_au_tableau_de_bord_garde_l_ecran_alternatif_et_la_sortie_definitive_le_quitte()
    {
        var rig = new Rig();
        var first = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(first, 3);
        rig.Terminal.Type("\u00020");
        Assert.Equal(AttachExit.Dashboard, run.Result.Exit);

        Assert.Equal([true], rig.Terminal.AlternateScreenChanges); // le tableau de bord s'affiche en écran alternatif : pas de retour au shell
        Assert.DoesNotContain("\u001b[?1049l", rig.Terminal.Output);

        var second = rig.Prepare();
        var again = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(second, 3);
        rig.Terminal.Type("\u0002d");
        Assert.Equal(AttachExit.Detached, again.Result.Exit);
        Assert.Equal([true, false], rig.Terminal.AlternateScreenChanges);
    }

    [Fact]
    public void Un_programme_qui_quitte_l_ecran_alternatif_est_suivi_d_un_retour_et_un_echec_d_attache_rend_l_ecran_du_shell()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);
        channel.Output("\u001b[?1049l");
        TextCollector.Eventually(() => rig.Terminal.Output.Contains("\u001b[?1049l", StringComparison.Ordinal), "sortie du programme à l'écran");
        rig.Terminal.Type("\u0002d");
        _ = run.Result;
        Assert.Contains("\u001b[?1049l", rig.Terminal.Output); // celui du programme
        Assert.Contains("\u001b]0;sem\u0007\u001b[?1049h", rig.Terminal.Output); // rétabli par sem après la réinitialisation

        var refused = new Rig();
        refused.Prepare().AttachResponse = new HostResponse { Ok = false, Error = "non" };
        Assert.Throws<SemException>(() => refused.Client().Run("sem:1"));
        Assert.Equal([true, false], refused.Terminal.AlternateScreenChanges);
    }

    [Fact]
    public void Un_hote_injoignable_ou_un_refus_restaurent_quand_meme_le_terminal()
    {
        var rig = new Rig();
        var unreachable = Assert.Throws<SemException>(() => rig.Client().Run("sem:1")); // aucun canal à ouvrir

        var refused = new Rig();
        refused.Prepare().AttachResponse = new HostResponse { Ok = false, Error = "Session introuvable : sem:9" };
        var refusal = Assert.Throws<SemException>(() => refused.Client().Run("sem:9"));

        Assert.Contains("injoignable", unreachable.Message);
        Assert.True(rig.Terminal.RawRestored);
        Assert.Equal("Session introuvable : sem:9", refusal.Message);
        Assert.True(refused.Terminal.RawRestored);
        Assert.Contains("\u001b[?25h", refused.Terminal.Output);
    }

    [Fact]
    public void Un_client_trop_lent_coupe_par_l_hote_revient_au_tableau_de_bord_avec_un_message_juste()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        channel.Event(HostEvent.Slow);

        var result = run.Result;
        Assert.Equal(AttachExit.TooSlow, result.Exit);
        Assert.Contains("ne suivait plus", result.Message);
        Assert.DoesNotContain("ne répond plus", result.Message); // pas « l'hôte ne répond plus »
        Assert.True(rig.Terminal.RawRestored);
    }

    [Fact]
    public void Une_liste_de_sessions_en_echec_pendant_N_n_interrompt_pas_l_attache()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var calls = 0;
        var run = new RunningAttach(rig.Client(() => ++calls == 1 ? Sessions : throw new SemException("hôte injoignable")), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("\u0002n");
        rig.Terminal.Type("ok");
        WaitForInput(channel, "ok"); // la touche est ignorée, l'attache continue
        rig.Terminal.Type("\u0002d");

        Assert.Equal(AttachExit.Detached, run.Result.Exit);
        Assert.Single(rig.Channels);
    }

    [Fact]
    public void Une_exception_inattendue_du_fil_d_entree_termine_l_attache_et_restaure_le_terminal()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        channel.FailInput = new InvalidOperationException("panne simulée");
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("a");

        var result = run.Result;
        Assert.Equal(AttachExit.HostLost, result.Exit);
        Assert.Contains("panne simulée", result.Message);
        Assert.True(rig.Terminal.RawRestored);
        Assert.Equal([true], rig.Terminal.AlternateScreenChanges); // retour au tableau de bord : on reste en écran alternatif
    }

    [Fact]
    public void Les_modes_clavier_et_le_suivi_du_focus_sont_remis_a_zero_a_la_sortie()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("\u0002d");
        _ = run.Result;

        var output = rig.Terminal.Output;
        Assert.Contains("\u001b[<9u", output);   // kitty : dépile les niveaux
        Assert.Contains("\u001b[=0u", output);   // kitty : drapeaux à zéro
        Assert.Contains("\u001b[>4;0m", output); // modifyOtherKeys à 0
        Assert.Contains("\u001b[?1004l", output); // suivi du focus
    }

    [Fact]
    public void Ctrl_b_encode_par_kitty_fonctionne_dans_la_boucle_d_attache()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("\u001b[98;5u");
        rig.Terminal.Type("\u001b[98;5u"); // Ctrl+b Ctrl+b : la séquence d'origine est transmise
        WaitForInput(channel, "\u001b[98;5u");
        rig.Terminal.Type("\u001b[98;5u");
        rig.Terminal.Type("\u001b[100u"); // d encodé

        Assert.Equal(AttachExit.Detached, run.Result.Exit);
        Assert.Equal("\u001b[98;5u", Encoding.UTF8.GetString(channel.Inputs));
    }
}
