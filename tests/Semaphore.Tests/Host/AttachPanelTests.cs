using System.Text;
using Semaphore.Core;
using Semaphore.Core.Host;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;

namespace Semaphore.Tests.Host;

/// <summary>Panneau d'attache (deux lignes en bas) avec un terminal et des canaux simulés : taille du pseudo-terminal, marge, redessin, raccourcis, fin d'attache.</summary>
public class AttachPanelTests
{
    private const string Esc = "\u001b";

    private static HostedSession Session(string id, int position, string title, bool exited = false, string? role = null) =>
        new() { Id = id, Target = $"sem:{position}", Group = "sem", Position = position, Title = title, Pid = 100 + position, Exited = exited, Role = role };

    private static readonly HostedSession[] Sessions =
    [
        Session("s0", 0, "Tableau", role: "dashboard"),
        Session("s1", 1, "Alpha"),
        Session("s2", 2, "Beta", exited: true),
        Session("s3", 3, "Gamma")
    ];

    /// <summary>Panneau simulé : deux lignes reconnaissables, collecte comptée (ou en échec).</summary>
    internal sealed class FakePanel : IAttachPanel
    {
        private int _collected, _entered;
        internal bool Fail { get; set; }

        /// <summary>Rendu constant (sans le nombre de collectes) : une nouvelle collecte ne change rien à l'écran.</summary>
        internal bool Constant { get; set; }

        /// <summary>Si renseigné, la collecte attend ce signal (collecte lente) sans tenir compte de l'annulation.</summary>
        internal ManualResetEventSlim? Hold { get; set; }

        internal int Collected => Volatile.Read(ref _collected);
        internal int Entered => Volatile.Read(ref _entered);
        internal string? LastTarget { get; private set; }
        internal bool? CancelledOnReturn { get; private set; }
        public bool Enabled { get; set; } = true;
        public bool UsageMode { get; set; }
        public bool MouseCapture { get; set; } = true;

        /// <summary>Rapport renvoyé par chaque collecte (simule l'usage calculé en mode usage).</summary>
        internal Semaphore.Core.Usage.UsageReport? CollectedUsage { get; set; }

        private readonly List<(string Target, bool HasUsage)> _rendered = [];

        /// <summary>Chaque rendu : session et présence d'un rapport d'usage dans les informations.</summary>
        internal IReadOnlyList<(string Target, bool HasUsage)> Rendered
        {
            get
            {
                lock (_rendered) return [.. _rendered];
            }
        }

        private readonly List<bool> _usageRequests = [];

        /// <summary>Pour chaque collecte, si l'usage global était demandé (mode usage affiché).</summary>
        internal IReadOnlyList<bool> UsageRequests
        {
            get
            {
                lock (_usageRequests) return [.. _usageRequests];
            }
        }

        public AttachPanelInfo Collect(IReadOnlyList<HostedSession> sessions, string target, CancellationToken cancellation, bool includeUsage = false)
        {
            lock (_usageRequests) _usageRequests.Add(includeUsage);
            Interlocked.Increment(ref _entered);
            LastTarget = target;
            Hold?.Wait();
            Interlocked.Increment(ref _collected);
            CancelledOnReturn = cancellation.IsCancellationRequested;
            if (Fail) throw new InvalidOperationException("collecte en échec");
            return new AttachPanelInfo(sessions, [], null, CollectedUsage);
        }

        /// <summary>Zones cliquables que le panneau simulé déclare (ligne 0 = première ligne du panneau).</summary>
        internal IReadOnlyList<PanelZone> Zones { get; set; } = [];

        public AttachPanelFrame RenderFrame(AttachPanelInfo info, string target, int columns, bool usage = false, bool usageRefused = false)
        {
            lock (_rendered) _rendered.Add((target, info.Usage is not null));
            List<string> lines = [];
            if (usage) lines.AddRange(Enumerable.Range(1, AttachPanelLayout.UsageRows - AttachPanelLayout.NormalRows).Select(i => $"USAGE{i}[{columns}]"));
            lines.Add(Constant ? $"ONGLETS[{target}|{columns}]" : $"ONGLETS[{target}|{columns}|{info.Sessions.Count}|{Collected}]");
            lines.Add($"DETAIL[{target}]" + (usageRefused ? "REFUSED" : ""));
            return new AttachPanelFrame(lines, Zones);
        }
    }

    private sealed class Rig
    {
        internal readonly FakeTerminal Terminal = new();
        internal readonly FakePanel Panel = new();
        internal readonly List<FakeChannel> Channels = [];
        private readonly Queue<FakeChannel> _toOpen = new();

        internal FakeChannel Prepare()
        {
            var channel = new FakeChannel();
            _toOpen.Enqueue(channel);
            return channel;
        }

        internal AttachClient Client(IAttachPanel? panel = null, TimeSpan? refresh = null) =>
            new(Terminal, () =>
            {
                var channel = _toOpen.Dequeue();
                Channels.Add(channel);
                return channel;
            }, () => Sessions, panel ?? Panel, refresh ?? Timeout.InfiniteTimeSpan);
    }

    private static void WaitForRequests(FakeChannel channel, int count) =>
        TextCollector.Eventually(() => channel.Requests.Count >= count, $"{count} requête(s) vers l'hôte");

    private static void WaitForOutput(FakeTerminal terminal, string expected) =>
        TextCollector.Eventually(() => terminal.Output.Contains(expected, StringComparison.Ordinal), $"« {expected} » écrit (reçu : {terminal.Output})");

    [Fact]
    public void Le_pseudo_terminal_recoit_deux_lignes_de_moins_et_le_terminal_la_marge_et_le_panneau()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.Collection(channel.Requests,
            r => Assert.Equal((HostOps.Attach, 100, 28), (r.Op, r.Cols!.Value, r.Rows!.Value)),
            r => Assert.Equal((HostOps.Resize, 99, 28), (r.Op, r.Cols!.Value, r.Rows!.Value)),
            r => Assert.Equal((HostOps.Resize, 100, 28), (r.Op, r.Cols!.Value, r.Rows!.Value)));
        var output = rig.Terminal.Output;
        Assert.Contains($"{Esc}[1;28r", output, StringComparison.Ordinal);                       // marge de défilement : les 28 premières lignes
        Assert.Contains($"{Esc}[29;1H{Esc}[2KONGLETS[sem:1|100|4|0]", output, StringComparison.Ordinal); // ligne 29 : onglets (4 sessions connues de l'hôte, aucune collecte encore)
        Assert.Contains($"{Esc}[30;1H{Esc}[2KDETAIL[sem:1]", output, StringComparison.Ordinal);          // ligne 30 : session courante
        Assert.True(output.IndexOf($"{Esc}[1;28r", StringComparison.Ordinal) < output.IndexOf("ONGLETS", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(100, 11)] // trop peu de lignes
    [InlineData(39, 30)]  // trop peu de colonnes
    public void Sur_un_terminal_trop_petit_il_n_y_a_pas_de_panneau_et_la_session_garde_tout_l_ecran(int cols, int rows)
    {
        var rig = new Rig();
        rig.Terminal.CurrentSize = (cols, rows);
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        channel.Output("texte");
        rig.Terminal.WaitForText("texte");
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.Equal((HostOps.Attach, cols, rows), (channel.Requests[0].Op, channel.Requests[0].Cols!.Value, channel.Requests[0].Rows!.Value));
        Assert.DoesNotContain("ONGLETS", rig.Terminal.Output, StringComparison.Ordinal);
        Assert.DoesNotMatch("\u001b\\[[0-9;]*r", rig.Terminal.Output); // aucune marge posée ni rendue
    }

    [Fact]
    public void Le_seuil_est_de_12_lignes_et_40_colonnes()
    {
        var rig = new Rig();
        rig.Terminal.CurrentSize = (40, 12);
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.Equal(10, channel.Requests[0].Rows);
        Assert.Contains($"{Esc}[1;10r", rig.Terminal.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Sans_panneau_fourni_le_comportement_est_celui_d_avant()
    {
        var terminal = new FakeTerminal();
        var channel = new FakeChannel();
        var client = new AttachClient(terminal, () => channel, () => Sessions);
        var run = new RunningAttach(client, "sem:1");
        WaitForRequests(channel, 3);

        channel.Output($"{Esc}[1;30r");
        WaitForOutput(terminal, $"{Esc}[1;30r"); // transmise telle quelle
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.Equal(30, channel.Requests[0].Rows);
        Assert.DoesNotMatch("\u001b\\[[0-9;]*r", terminal.Output.Replace($"{Esc}[1;30r", ""));
    }

    [Fact]
    public void La_marge_de_la_session_est_reecrite_pour_ne_jamais_recouvrir_le_panneau_et_le_panneau_est_redessine()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);
        var before = rig.Terminal.Output.Length;

        channel.Output($"ab{Esc}[1;30rcd");
        WaitForOutput(rig.Terminal, $"ab{Esc}[1;28rcd");
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        var after = rig.Terminal.Output[before..];
        Assert.DoesNotContain($"{Esc}[1;30r", after, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[1;28rcd", after, StringComparison.Ordinal);
        Assert.Contains($"{Esc}7{Esc}[?6l", after, StringComparison.Ordinal); // panneau redessiné juste après (curseur sauvegardé puis restauré)
        Assert.Contains($"{Esc}8", after, StringComparison.Ordinal);
    }

    [Fact]
    public void Un_effacement_d_ecran_redessine_le_panneau_apres_la_trame_et_RIS_retablit_la_marge()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        var mark = rig.Terminal.Output.Length;
        channel.Output($"x{Esc}[2Jy");
        WaitForOutput(rig.Terminal, $"x{Esc}[2Jy{Esc}7");
        var afterClear = rig.Terminal.Output[mark..];
        channel.Output($"{Esc}c");
        WaitForOutput(rig.Terminal, $"{Esc}c{Esc}7{Esc}[?6l{Esc}[1;28r");
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.DoesNotContain($"{Esc}[1;28r", afterClear, StringComparison.Ordinal); // l'effacement ne touche pas la marge
        Assert.Contains("ONGLETS", afterClear, StringComparison.Ordinal);
    }

    [Fact]
    public void Le_panneau_n_est_jamais_injecte_au_milieu_d_une_sequence_ni_pendant_une_mise_a_jour_synchronisee()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);
        var mark = rig.Terminal.Output.Length;

        channel.Output($"{Esc}[?2026h{Esc}[2J texte"); // début d'une mise à jour synchronisée qui efface l'écran
        WaitForOutput(rig.Terminal, " texte");
        var duringSync = rig.Terminal.Output[mark..];
        channel.Output($"{Esc}[1");                       // séquence coupée
        channel.Output($";3");
        channel.Output($"0r{Esc}[?2026l");
        WaitForOutput(rig.Terminal, $"{Esc}[?2026l{Esc}7");
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.DoesNotContain("ONGLETS", duringSync, StringComparison.Ordinal);
        var all = rig.Terminal.Output[mark..];
        Assert.Contains($"{Esc}[1;28r{Esc}[?2026l{Esc}7", all, StringComparison.Ordinal); // marge réécrite, fin du bloc, puis seulement le panneau
        Assert.Equal(1, all.Split("ONGLETS").Length - 1);
    }

    [Fact]
    public void Un_curseur_sauvegarde_par_le_programme_differe_le_panneau_jusqu_a_sa_restauration()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);
        var mark = rig.Terminal.Output.Length;

        channel.Output($"{Esc}7{Esc}[2Jtexte");
        WaitForOutput(rig.Terminal, "texte");
        var saved = rig.Terminal.Output[mark..];
        channel.Output($"{Esc}8");
        WaitForOutput(rig.Terminal, $"{Esc}8{Esc}7");
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.DoesNotContain("ONGLETS", saved, StringComparison.Ordinal);
        Assert.Contains("ONGLETS", rig.Terminal.Output[(mark + saved.Length)..], StringComparison.Ordinal);
    }

    [Fact]
    public void Le_panneau_est_rafraichi_periodiquement_sur_un_fil_de_fond_et_une_erreur_de_collecte_garde_l_ancienne_valeur()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(refresh: TimeSpan.FromMilliseconds(40)), "sem:1");
        WaitForRequests(channel, 3);

        TextCollector.Eventually(() => rig.Panel.Collected >= 3, "plusieurs collectes");
        TextCollector.Eventually(() => rig.Terminal.Output.Contains("|3]"), "le panneau montre une collecte plus récente");
        rig.Panel.Fail = true;
        var failedAt = rig.Panel.Collected;
        TextCollector.Eventually(() => rig.Panel.Collected >= failedAt + 3, "des collectes en échec");
        rig.Terminal.Type("ok");
        channel.Output("encore là");
        rig.Terminal.WaitForText("encore là");
        channel.Event(HostEvent.Closed);

        Assert.Equal(AttachExit.Closed, run.Result.Exit); // l'attache n'est jamais cassée par la collecte
    }

    [Fact]
    public void A_la_sortie_la_marge_est_rendue_et_le_panneau_efface_avant_le_retour_au_tableau_de_bord()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("\u00020");
        var result = run.Result;

        Assert.Equal(AttachExit.Dashboard, result.Exit);
        var output = rig.Terminal.Output;
        var modes = output.LastIndexOf(AttachClient.ResetModes, StringComparison.Ordinal);
        Assert.True(modes >= 0);
        var tail = output[modes..];
        Assert.Contains($"{Esc}[r", tail, StringComparison.Ordinal);                      // marge pleine
        Assert.Contains($"{Esc}[29;1H{Esc}[2K", tail, StringComparison.Ordinal); // panneau effacé
        Assert.Contains($"{Esc}[30;1H{Esc}[2K", tail, StringComparison.Ordinal);
    }

    [Fact]
    public void Un_redimensionnement_ajuste_le_pseudo_terminal_la_marge_et_le_panneau_et_une_fenetre_trop_petite_le_retire()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.ChangeSize(80, 24);
        WaitForRequests(channel, 4);
        WaitForOutput(rig.Terminal, $"{Esc}[1;22r");
        rig.Terminal.ChangeSize(80, 10);
        WaitForRequests(channel, 5);
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.Equal((HostOps.Resize, 80, 22), (channel.Requests[3].Op, channel.Requests[3].Cols!.Value, channel.Requests[3].Rows!.Value));
        Assert.Equal((HostOps.Resize, 80, 10), (channel.Requests[4].Op, channel.Requests[4].Cols!.Value, channel.Requests[4].Rows!.Value));
        Assert.Contains($"{Esc}[23;1H{Esc}[2KONGLETS[sem:1|80|", rig.Terminal.Output, StringComparison.Ordinal); // panneau sur les lignes 23 et 24 du terminal redimensionné
        Assert.Contains($"{Esc}[24;1H{Esc}[2KDETAIL[sem:1]", rig.Terminal.Output, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[r", rig.Terminal.Output, StringComparison.Ordinal); // trop petit : marge pleine
    }

    [Fact]
    public void Ctrl_b_s_masque_puis_affiche_le_panneau_et_memorise_la_preference()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("\u0002s");
        WaitForRequests(channel, 4);
        Assert.Equal((HostOps.Resize, 100, 30), (channel.Requests[3].Op, channel.Requests[3].Cols!.Value, channel.Requests[3].Rows!.Value));
        Assert.False(rig.Panel.Enabled);
        WaitForOutput(rig.Terminal, $"{Esc}[r"); // marge pleine

        rig.Terminal.Type("\u0002s");
        WaitForRequests(channel, 5);
        Assert.Equal((HostOps.Resize, 100, 28), (channel.Requests[4].Op, channel.Requests[4].Cols!.Value, channel.Requests[4].Rows!.Value));
        Assert.True(rig.Panel.Enabled);
        Assert.Empty(channel.Inputs); // la touche n'atteint jamais la session

        rig.Terminal.Type("\u0002d");
        Assert.Equal(AttachExit.Detached, run.Result.Exit);
    }

    [Fact]
    public void Un_panneau_masque_par_la_preference_n_est_pas_dessine_a_l_attache()
    {
        var rig = new Rig();
        rig.Panel.Enabled = false;
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);
        channel.Event(HostEvent.Closed);
        _ = run.Result;

        Assert.Equal(30, channel.Requests[0].Rows);
        Assert.DoesNotContain("ONGLETS", rig.Terminal.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Ctrl_b_chiffre_va_a_la_session_de_cet_onglet_et_ignore_un_numero_inconnu_ou_la_session_courante()
    {
        var rig = new Rig();
        var channels = Enumerable.Range(0, 2).Select(_ => rig.Prepare()).ToList();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channels[0], 3);

        // Onglets : 1 Alpha (sem:1), 2 Gamma (sem:3) ; Beta est terminée et le tableau de bord ne compte pas.
        rig.Terminal.Type("\u00021\u00029ok"); // numéro de la session courante et numéro inexistant : sans effet, rien n'est transmis
        TextCollector.Eventually(() => Encoding.UTF8.GetString(channels[0].Inputs) == "ok", "les touches ignorées ne sont pas transmises");
        Assert.Single(rig.Channels);

        rig.Terminal.Type("\u00022");
        WaitForRequests(channels[1], 3);
        rig.Terminal.Type("\u0002d");

        var result = run.Result;
        Assert.Equal(AttachExit.Detached, result.Exit);
        Assert.Equal("sem:3", result.Target);
        Assert.Equal(["sem:1", "sem:3"], rig.Channels.Select(c => c.Requests[0].Target));
    }

    [Fact]
    public void Ctrl_b_chiffre_fonctionne_sans_panneau()
    {
        var terminal = new FakeTerminal();
        FakeChannel first = new(), second = new();
        var channels = new Queue<FakeChannel>([first, second]);
        var client = new AttachClient(terminal, () => channels.Dequeue(), () => Sessions);
        var run = new RunningAttach(client, "sem:1");
        WaitForRequests(first, 3);

        terminal.Type("\u00022");
        WaitForRequests(second, 3);
        terminal.Type("s"); // « s » seul n'est pas une commande
        terminal.Type("\u0002s");
        terminal.Type("\u0002d");

        Assert.Equal("sem:3", run.Result.Target);
    }

    [Fact]
    public void Une_collecte_plus_longue_que_l_attache_ne_fait_pas_tomber_le_processus_et_n_ecrit_plus_rien_apres_la_fin()
    {
        var rig = new Rig();
        rig.Panel.Hold = new ManualResetEventSlim(false);
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(refresh: TimeSpan.FromMilliseconds(30)), "sem:1");
        WaitForRequests(channel, 3);
        TextCollector.Eventually(() => rig.Panel.Entered >= 1, "une collecte est en cours");
        Assert.Equal("sem:1", rig.Panel.LastTarget);

        rig.Terminal.Type("\u00020"); // retour au tableau de bord pendant la collecte
        Assert.Equal(AttachExit.Dashboard, run.Result.Exit);
        var length = rig.Terminal.Output.Length;

        rig.Panel.Hold.Set(); // la collecte se termine bien après l'attache
        TextCollector.Eventually(() => rig.Panel.Collected >= 1, "la collecte se termine");
        Assert.True(rig.Panel.CancelledOnReturn); // elle a vu l'annulation
        Thread.Sleep(150); // un jeton libéré, une écriture tardive ou une exception sur ce fil de fond se verraient ici
        Assert.Equal(length, rig.Terminal.Output.Length);
    }

    [Fact]
    public void A_la_sortie_la_marge_est_remise_apres_le_retour_en_ecran_alternatif_et_avant_aussi()
    {
        var rig = new Rig();
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        rig.Terminal.Type("\u00020");
        _ = run.Result;

        var output = rig.Terminal.Output;
        var modes = output.LastIndexOf(AttachClient.ResetModes, StringComparison.Ordinal);
        var tail = output[modes..];
        var alternate = tail.IndexOf(AttachClient.AfterReset, StringComparison.Ordinal);
        Assert.True(alternate > 0, "retour en écran alternatif");
        Assert.True(tail.IndexOf($"{Esc}[r", StringComparison.Ordinal) < alternate, "marge remise sur le tampon courant");
        Assert.True(tail.LastIndexOf($"{Esc}[r", StringComparison.Ordinal) > alternate, "puis sur l'écran alternatif");
    }

    [Fact]
    public void Un_panneau_inactif_transmet_la_sortie_sans_filtre_meme_coupee_en_pleine_sequence()
    {
        var rig = new Rig();
        rig.Terminal.CurrentSize = (100, 8);
        var channel = rig.Prepare();
        var run = new RunningAttach(rig.Client(), "sem:1");
        WaitForRequests(channel, 3);

        channel.Output($"abc{Esc}[1;3");
        WaitForOutput(rig.Terminal, $"abc{Esc}[1;3"); // pas de rétention
        channel.Output("0r");
        WaitForOutput(rig.Terminal, $"{Esc}[1;30r"); // et pas de réécriture
        channel.Event(HostEvent.Closed);
        _ = run.Result;
    }
}
