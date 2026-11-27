using System.Text;
using System.Text.RegularExpressions;
using Semaphore.Cli.Rendering;
using Semaphore.Core.Host;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Usage;
using Semaphore.Tests.Host;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Terminal;

/// <summary>Lot 0.11.0 : onglet du tableau de bord et onglets cliquables, souris pilotée par sem (et sa désactivation, Ctrl+b m), préfixe en win32-input-mode.</summary>
public class Lot0110Tests
{
    private const string Esc = "\u001b";
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

    private static HostedSession Hosted(int position, string title, bool exited = false) =>
        new() { Id = $"h{position}", Target = $"sem:{position}", Group = "sem", Position = position, Title = title, Pid = 100 + position, Exited = exited };

    private static readonly HostedSession[] Sessions = [Hosted(1, "Alpha"), Hosted(2, "Beta", exited: true), Hosted(3, "Gamma")];

    // ---- carte des zones ----

    private static AttachPanelInfo Info(IReadOnlyList<HostedSession>? sessions = null) => new(sessions ?? [Hosted(1, "cymanage"), Hosted(2, "quorum"), Hosted(3, "semaphore")], [], null);

    private static string Plain(string line) => Regex.Replace(line, "\u001b\\[[0-9;]*m", "");

    [Fact]
    public void L_onglet_du_tableau_de_bord_est_le_premier_et_sa_zone_couvre_ses_treize_colonnes()
    {
        var frame = AttachPanel.ComposeFrame(Info(), "sem:1", 120, Now);

        Assert.StartsWith(" 0 ⌂ tableau ", Plain(frame.Lines[0]), StringComparison.Ordinal);
        var dashboard = frame.Zones[0];
        Assert.Equal(new PanelZone(0, 0, 13, PanelZoneKind.Dashboard), dashboard);
    }

    [Fact]
    public void Les_zones_des_sessions_suivent_les_onglets_colonne_par_colonne()
    {
        var frame = AttachPanel.ComposeFrame(Info(), "sem:2", 120, Now);
        var line = Plain(frame.Lines[0]);

        var sessions = frame.Zones.Where(z => z.Kind == PanelZoneKind.Session).ToList();
        Assert.Equal(["sem:1", "sem:2", "sem:3"], sessions.Select(z => z.Target));
        Assert.Equal(13, sessions[0].Start); // juste après l'onglet du tableau de bord
        for (var i = 1; i < sessions.Count; i++) Assert.Equal(sessions[i - 1].End, sessions[i].Start); // sans trou
        Assert.Equal(line.TrimEnd().Length + 1, sessions[^1].End); // jusqu'à la fin des onglets
        // le texte sous chaque zone est bien celui de l'onglet
        Assert.Contains("1 cymanage", line[sessions[0].Start..sessions[0].End], StringComparison.Ordinal);
        Assert.Contains("2 quorum", line[sessions[1].Start..sessions[1].End], StringComparison.Ordinal);
        Assert.Contains("3 semaphore", line[sessions[2].Start..sessions[2].End], StringComparison.Ordinal);
        Assert.All(frame.Zones, z => Assert.Equal(0, z.Row));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(48)]
    [InlineData(60)]
    [InlineData(80)]
    [InlineData(200)]
    public void L_onglet_du_tableau_de_bord_reste_visible_et_les_zones_collent_au_texte_a_toutes_les_largeurs(int columns)
    {
        var sessions = Enumerable.Range(1, 9).Select(i => Hosted(i, $"projet-numero-{i}")).ToArray();

        foreach (var current in new[] { "sem:1", "sem:5", "sem:9" })
        {
            var frame = AttachPanel.ComposeFrame(Info(sessions), current, columns, Now);
            var line = Plain(frame.Lines[0]);

            Assert.StartsWith(" 0 ⌂ tableau ", line, StringComparison.Ordinal); // toujours là, même en troncature
            Assert.Contains(frame.Zones, z => z.Kind == PanelZoneKind.Dashboard && z is { Start: 0, End: 13 });
            Assert.True(AttachPanel.Cells(line) <= columns - 1, $"{columns} colonnes : {AttachPanel.Cells(line)}");
            Assert.Contains(frame.Zones, z => z.Kind == PanelZoneKind.Session && z.Target == current); // la session courante est toujours cliquable et visible
            foreach (var zone in frame.Zones.Where(z => z.Kind == PanelZoneKind.Session))
            {
                Assert.True(zone.End <= columns - 1);
                var number = zone.Target![^1].ToString();
                Assert.Contains($" {number} ", line[zone.Start..zone.End], StringComparison.Ordinal); // la zone couvre bien l'onglet de ce numéro
            }
        }
    }

    [Fact]
    public void Sans_session_il_ne_reste_que_l_onglet_du_tableau_de_bord()
    {
        var frame = AttachPanel.ComposeFrame(new AttachPanelInfo([], [], null), "sem:9", 100, Now);

        Assert.Equal(" 0 ⌂ tableau ", Plain(frame.Lines[0]));
        Assert.Equal([new PanelZone(0, 0, 13, PanelZoneKind.Dashboard)], frame.Zones);
    }

    [Fact]
    public void En_mode_usage_les_zones_sont_sur_la_ligne_des_onglets_pas_sur_la_premiere_du_panneau()
    {
        var frame = AttachPanel.ComposeFrame(Info(), "sem:1", 120, Now, usage: true);

        Assert.Equal(AttachPanelLayout.UsageRows, frame.Lines.Count);
        Assert.All(frame.Zones, z => Assert.Equal(AttachPanelLayout.UsageRows - 2, z.Row));
    }

    // ---- modes souris : suivi, modes retirés ----

    private static string Run(PanelOutputFilter filter, string text) => Encoding.UTF8.GetString(filter.Process(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void Les_modes_souris_de_la_session_sont_suivis_et_retires_quand_sem_pilote_la_souris()
    {
        var filter = new PanelOutputFilter { ContentRows = 28, InterceptMouse = true };

        var output = Run(filter, $"a{Esc}[?1000h{Esc}[?1006hb{Esc}[?1003hc");

        Assert.Equal("abc", output); // rien n'est relayé au terminal
        Assert.Equal(new MouseModes(false, true, false, true, false, true, false), filter.Mouse);
        Assert.True(filter.MouseChanged);

        filter.AcknowledgeMouse();
        Assert.Equal("", Run(filter, $"{Esc}[?1003;1006l"));
        Assert.Equal(new MouseModes(false, true, false, false, false, false, false), filter.Mouse);
    }

    [Fact]
    public void Une_demande_melangee_est_reecrite_sans_les_modes_souris_et_une_coupure_entre_trames_ne_change_rien()
    {
        var filter = new PanelOutputFilter { ContentRows = 28, InterceptMouse = true };

        Assert.Equal($"{Esc}[?2004h", Run(filter, $"{Esc}[?1000;2004;1006h"));
        Assert.Equal("", Run(filter, $"{Esc}[?10"));
        Assert.False(filter.Safe);
        Assert.Equal("x", Run(filter, "02hx"));
        Assert.Equal(new MouseModes(false, true, true, false, false, true, false), filter.Mouse);
    }

    [Fact]
    public void Sans_interception_les_modes_souris_sont_relayes_tels_quels_et_suivis_quand_meme()
    {
        var filter = new PanelOutputFilter { ContentRows = 0, InterceptMouse = false };

        var output = Run(filter, $"{Esc}[?1000h{Esc}[?1006h");

        Assert.Equal($"{Esc}[?1000h{Esc}[?1006h", output);
        Assert.True(filter.Mouse.Press && filter.Mouse.Sgr);
    }

    [Fact]
    public void Un_reset_complet_efface_les_modes_souris_suivis_et_demande_de_les_redemander_au_terminal()
    {
        var filter = new PanelOutputFilter { ContentRows = 28, InterceptMouse = true };
        Run(filter, $"{Esc}[?1000h");
        filter.AcknowledgeMouse();

        Run(filter, $"{Esc}c");

        Assert.Equal(default, filter.Mouse);
        Assert.True(filter.TerminalReset);
    }

    // ---- encodage des événements souris pour la session ----

    private static MouseReport Click(int x = 5, int y = 3) => new(0, x, y, false);

    [Fact]
    public void Sans_mode_souris_demande_par_la_session_l_evenement_est_ignore()
    {
        Assert.Null(default(MouseModes).Encode(Click()));
        Assert.Null(default(MouseModes).Encode(new MouseReport(64, 5, 3, false))); // molette comprise
        Assert.Null(new MouseModes(false, false, false, false, false, true, false).Encode(Click())); // un encodage seul ne demande rien
    }

    [Fact]
    public void L_encodage_SGR_est_transmis_tel_quel_press_et_release()
    {
        var modes = new MouseModes(false, true, false, false, false, true, false);

        Assert.Equal("\u001b[<0;5;3M", Encoding.ASCII.GetString(modes.Encode(Click())!));
        Assert.Equal("\u001b[<0;5;3m", Encoding.ASCII.GetString(modes.Encode(new MouseReport(0, 5, 3, true))!));
        Assert.Equal("\u001b[<65;5;3M", Encoding.ASCII.GetString(modes.Encode(new MouseReport(65, 5, 3, false))!)); // molette
    }

    [Fact]
    public void Sans_SGR_la_session_recoit_l_encodage_X10_avec_le_bouton_3_pour_un_relachement()
    {
        var modes = new MouseModes(false, true, false, false, false, false, false);

        Assert.Equal([0x1B, (byte)'[', (byte)'M', 32, 37, 35], modes.Encode(Click(5, 3)));
        Assert.Equal([0x1B, (byte)'[', (byte)'M', 35, 37, 35], modes.Encode(new MouseReport(0, 5, 3, true))); // relâchement = bouton 3
    }

    [Fact]
    public void L_encodage_X10_ne_sait_pas_ecrire_des_coordonnees_au_dela_de_223_et_l_UTF8_va_plus_loin()
    {
        var x10 = new MouseModes(false, true, false, false, false, false, false);
        var utf8 = new MouseModes(false, true, false, false, true, false, false);

        Assert.Null(x10.Encode(Click(224, 3)));
        Assert.NotNull(x10.Encode(Click(223, 3)));
        var far = utf8.Encode(Click(300, 3))!;
        Assert.Equal("\u001b[M" + " " + char.ConvertFromUtf32(332) + "#", Encoding.UTF8.GetString(far));
        Assert.Null(utf8.Encode(Click(2100, 3)));
    }

    [Fact]
    public void L_encodage_urxvt_n_est_pas_gere_donc_ignore_et_les_mouvements_ne_passent_que_s_ils_sont_demandes()
    {
        Assert.Null(new MouseModes(false, true, false, false, false, false, true).Encode(Click()));

        var press = new MouseModes(false, true, false, false, false, true, false);
        var drag = press with { Drag = true };
        var any = press with { Any = true };
        var motionWithButton = new MouseReport(32, 5, 3, false);
        var motionNoButton = new MouseReport(35, 5, 3, false);
        Assert.Null(press.Encode(motionWithButton));
        Assert.NotNull(drag.Encode(motionWithButton));
        Assert.Null(drag.Encode(motionNoButton));
        Assert.NotNull(any.Encode(motionNoButton));
    }

    [Fact]
    public void Le_mode_X10_historique_ne_transmet_que_les_appuis()
    {
        var x10 = new MouseModes(true, false, false, false, false, true, false);

        Assert.NotNull(x10.Encode(Click()));
        Assert.Null(x10.Encode(new MouseReport(0, 5, 3, true)));
        Assert.Null(x10.Encode(new MouseReport(64, 5, 3, false)));
    }

    [Fact]
    public void Les_modes_demandes_au_terminal_sont_ceux_du_panneau_plus_les_glisses_de_la_session()
    {
        Assert.Equal(new MouseModes(false, true, false, false, false, true, false), MouseModes.ForPanel(default));
        Assert.Equal(new MouseModes(false, true, true, false, false, true, false), MouseModes.ForPanel(new MouseModes(false, true, true, false, true, false, true)));
        Assert.Equal("\u001b[?1002h", MouseModes.Diff(MouseModes.ForPanel(default), MouseModes.ForPanel(new MouseModes(false, false, true, false, false, false, false))));
        Assert.Contains("\u001b[?1000h", MouseModes.ForPanel(default).Absolute(), StringComparison.Ordinal);
        Assert.Contains("\u001b[?1003l", MouseModes.ForPanel(default).Absolute(), StringComparison.Ordinal);
    }

    // ---- lecture des événements souris dans l'entrée ----

    private static List<string> Describe(IReadOnlyList<InputChunk> chunks) =>
        chunks.Select(c => c.Mouse is { } m ? $"mouse({m.Code},{m.X},{m.Y},{(m.Release ? "m" : "M")})" : "data:" + Encoding.UTF8.GetString(c.Data!)).ToList();

    [Fact]
    public void Le_routeur_isole_les_evenements_souris_dans_l_ordre_et_transmet_le_reste()
    {
        var router = new MouseInputRouter();

        var chunks = router.Process(Encoding.UTF8.GetBytes($"ab{Esc}[<0;12;5Mcd{Esc}[<0;12;5m{Esc}[A"), intercept: true);

        Assert.Equal(["data:ab", "mouse(0,12,5,M)", "data:cd", "mouse(0,12,5,m)", $"data:{Esc}[A"], Describe(chunks));
    }

    [Fact]
    public void Une_sequence_souris_coupee_entre_deux_lectures_est_reconstituee()
    {
        var router = new MouseInputRouter();

        Assert.Equal(["data:x"], Describe(router.Process(Encoding.UTF8.GetBytes($"x{Esc}[<0;1"), true)));
        Assert.Empty(Describe(router.Process(Encoding.UTF8.GetBytes("2;"), true)));
        Assert.Equal(["mouse(0,12,5,M)", "data:y"], Describe(router.Process(Encoding.UTF8.GetBytes("5My"), true)));
    }

    [Theory]
    [InlineData("\u001b[")]
    [InlineData("\u001b[<")]
    [InlineData("\u001b[<0;12")]
    public void Un_debut_de_sequence_sans_suite_est_rendu_a_la_lecture_vide_suivante(string partial)
    {
        var router = new MouseInputRouter();

        Assert.Empty(Describe(router.Process(Encoding.UTF8.GetBytes(partial), true))); // retenu
        Assert.Equal([$"data:{partial}"], Describe(router.Flush()));                     // rendu : ce n'était pas une séquence souris
        Assert.Empty(Describe(router.Flush()));
    }

    [Fact]
    public void Un_Echap_seul_n_est_jamais_retenu_et_le_reste_ne_ressemblant_pas_a_une_souris_passe()
    {
        var router = new MouseInputRouter();

        Assert.Equal([$"data:{Esc}"], Describe(router.Process([0x1B], true)));
        Assert.Equal([$"data:{Esc}[<a;b;cM"], Describe(router.Process(Encoding.UTF8.GetBytes($"{Esc}[<a;b;cM"), true)));
        Assert.Equal([$"data:{Esc}[<0;1M"], Describe(router.Process(Encoding.UTF8.GetBytes($"{Esc}[<0;1M"), true))); // incomplète (2 nombres)
        Assert.Equal([$"data:{Esc}OP"], Describe(router.Process(Encoding.UTF8.GetBytes($"{Esc}OP"), true)));
    }

    [Fact]
    public void Sans_interception_tout_passe_tel_quel_et_ce_qui_etait_retenu_est_rendu()
    {
        var router = new MouseInputRouter();
        router.Process(Encoding.UTF8.GetBytes($"{Esc}[<0"), true);

        var chunks = router.Process(Encoding.UTF8.GetBytes(";1;1M"), intercept: false);

        Assert.Equal([$"data:{Esc}[<0;1;1M"], Describe(chunks));
    }

    // ---- surface : zones sous la souris, modes demandés au terminal ----

    private sealed class SurfaceRig
    {
        internal readonly FakeTerminal Terminal = new();
        internal readonly AttachPanelTests.FakePanel Panel = new()
        {
            Constant = true,
            Zones = [new PanelZone(0, 0, 13, PanelZoneKind.Dashboard), new PanelZone(0, 13, 25, PanelZoneKind.Session, "sem:1"), new PanelZone(0, 25, 37, PanelZoneKind.Session, "sem:3")]
        };
        internal readonly AttachPanelSurface Surface;

        internal SurfaceRig(int columns = 100, int rows = 30)
        {
            Surface = new AttachPanelSurface(Terminal, Panel);
            Surface.Configure("sem:1", columns, rows, new AttachPanelInfo(Sessions, [], null));
            Surface.Paint();
        }

        internal int Mark => Terminal.Output.Length;
        internal string Since(int mark) => Terminal.Output[mark..];
        internal void Write(string text) => Surface.Output(Encoding.UTF8.GetBytes(text));
    }

    [Fact]
    public void La_zone_sous_un_point_est_trouvee_dans_le_panneau_et_rien_ailleurs()
    {
        var rig = new SurfaceRig(); // panneau sur les lignes 29 et 30 ; onglets sur la ligne 29

        Assert.Equal((true, new PanelZone(0, 0, 13, PanelZoneKind.Dashboard)), rig.Surface.HitTest(5, 29));
        Assert.Equal((true, new PanelZone(0, 13, 25, PanelZoneKind.Session, "sem:1")), rig.Surface.HitTest(14, 29)); // colonne 14 = cellule 13
        Assert.Equal((true, new PanelZone(0, 25, 37, PanelZoneKind.Session, "sem:3")), rig.Surface.HitTest(37, 29));
        Assert.Equal((true, (PanelZone?)null), rig.Surface.HitTest(38, 29));  // à droite des onglets : panneau, sans zone
        Assert.Equal((true, (PanelZone?)null), rig.Surface.HitTest(5, 30));   // seconde ligne : panneau, sans zone
        Assert.Equal((false, (PanelZone?)null), rig.Surface.HitTest(5, 28));  // écran de la session
        Assert.Equal((false, (PanelZone?)null), rig.Surface.HitTest(5, 1));
    }

    [Fact]
    public void Panneau_masque_ou_trop_petit_il_n_y_a_pas_de_zone_et_pas_de_pilotage_de_la_souris()
    {
        var small = new SurfaceRig(rows: 10);
        Assert.False(small.Surface.MouseActive);
        Assert.Equal((false, (PanelZone?)null), small.Surface.HitTest(5, 9));

        var rig = new SurfaceRig();
        Assert.True(rig.Surface.MouseActive);
        rig.Surface.Toggle(100, 30);
        Assert.False(rig.Surface.MouseActive);
        Assert.Equal((false, (PanelZone?)null), rig.Surface.HitTest(5, 29));
    }

    [Fact]
    public void A_l_affichage_sem_demande_les_clics_en_SGR_au_terminal()
    {
        var rig = new SurfaceRig();

        var output = rig.Terminal.Output;

        Assert.Contains("\u001b[?1000h", output, StringComparison.Ordinal);
        Assert.Contains("\u001b[?1006h", output, StringComparison.Ordinal);
        Assert.Contains("\u001b[?1003l", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Les_demandes_souris_de_la_session_ne_sont_pas_relayees_mais_les_glisses_et_mouvements_sont_demandes_au_terminal()
    {
        var rig = new SurfaceRig();
        var mark = rig.Mark;

        rig.Write($"x{Esc}[?1000h{Esc}[?1006hy{Esc}[?1003hz");

        var written = rig.Since(mark);
        Assert.StartsWith("xyz", written, StringComparison.Ordinal);
        Assert.DoesNotContain("?1006h", written, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[?1003h", written, StringComparison.Ordinal); // la session veut les mouvements : le terminal doit les envoyer à sem
        Assert.Equal(new MouseModes(false, true, false, true, false, true, false), rig.Surface.SessionMouseModes);
    }

    [Fact]
    public void Masquer_le_panneau_rend_la_souris_du_terminal_a_la_session_exactement_comme_elle_l_a_demandee()
    {
        var rig = new SurfaceRig();
        rig.Write($"{Esc}[?1002h{Esc}[?1005h"); // la session veut les glissés en UTF-8
        var mark = rig.Mark;

        rig.Surface.Toggle(100, 30);

        var written = rig.Since(mark);
        Assert.Contains($"{Esc}[?1002h", written, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[?1005h", written, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[?1000l", written, StringComparison.Ordinal); // celui de sem est coupé
        Assert.Contains($"{Esc}[?1006l", written, StringComparison.Ordinal);

        // panneau masqué : les demandes suivantes de la session sont relayées directement
        mark = rig.Mark;
        rig.Write($"{Esc}[?1000h");
        Assert.Equal($"{Esc}[?1000h", rig.Since(mark));
    }

    // ---- attache : clics ----

    private static string Sgr(int code, int x, int y, bool release = false) => $"{Esc}[<{code};{x};{y}{(release ? 'm' : 'M')}";

    private static (FakeTerminal Terminal, List<FakeChannel> Channels, RunningAttach Run, AttachPanelTests.FakePanel Panel) Attached(int rows = 30, int channelCount = 2)
    {
        var terminal = new FakeTerminal { CurrentSize = (100, rows) };
        var channels = Enumerable.Range(0, channelCount).Select(_ => new FakeChannel()).ToList();
        var queue = new Queue<FakeChannel>(channels);
        var panel = new AttachPanelTests.FakePanel
        {
            Constant = true,
            Zones = [new PanelZone(0, 0, 13, PanelZoneKind.Dashboard), new PanelZone(0, 13, 25, PanelZoneKind.Session, "sem:1"), new PanelZone(0, 25, 37, PanelZoneKind.Session, "sem:3")]
        };
        var client = new AttachClient(terminal, () => queue.Dequeue(), () => Sessions, panel, Timeout.InfiniteTimeSpan, silenceBeforeRedraw: Timeout.InfiniteTimeSpan);
        var run = new RunningAttach(client, "sem:1");
        TextCollector.Eventually(() => channels[0].Requests.Count >= 3, "attache");
        return (terminal, channels, run, panel);
    }

    [Fact]
    public void Un_clic_sur_l_onglet_du_tableau_de_bord_y_retourne_comme_Ctrl_b_0()
    {
        var (terminal, channels, run, _) = Attached();

        terminal.Type(Sgr(0, 5, 29) + Sgr(0, 5, 29, release: true));

        var result = run.Result;
        Assert.Equal(AttachExit.Dashboard, result.Exit);
        Assert.Empty(channels[0].Inputs); // les clics du panneau ne sont jamais transmis à la session
    }

    [Fact]
    public void Un_clic_sur_l_onglet_d_une_autre_session_y_bascule_comme_Ctrl_b_N_et_celui_de_la_courante_ne_fait_rien()
    {
        var (terminal, channels, run, _) = Attached();

        terminal.Type(Sgr(0, 14, 29)); // onglet de la session courante (sem:1) : rien
        terminal.Type("ok");
        TextCollector.Eventually(() => Encoding.UTF8.GetString(channels[0].Inputs) == "ok", "la saisie suit, rien n'a changé");
        terminal.Type(Sgr(0, 30, 29)); // onglet de sem:3 : bascule
        TextCollector.Eventually(() => channels[1].Requests.Count >= 1, "attache à sem:3");
        terminal.Type("\u0002d");

        var result = run.Result;
        Assert.Equal("sem:3", result.Target);
        Assert.Equal("sem:3", channels[1].Requests[0].Target);
    }

    [Fact]
    public void Seul_le_clic_gauche_appuye_sur_un_onglet_agit_relachement_molette_et_clic_droit_sont_pour_sem_sans_effet()
    {
        var (terminal, channels, run, _) = Attached();

        terminal.Type(Sgr(0, 5, 29, release: true) + Sgr(64, 5, 29) + Sgr(65, 30, 29) + Sgr(2, 5, 29) + Sgr(32, 5, 29));
        terminal.Type("ok");
        TextCollector.Eventually(() => Encoding.UTF8.GetString(channels[0].Inputs) == "ok", "aucune action, aucune transmission");
        terminal.Type("\u0002d");

        Assert.Equal(AttachExit.Detached, run.Result.Exit);
        Assert.Single(channels[0].Requests, r => r.Op == HostOps.Attach);
    }

    [Fact]
    public void Un_clic_coupe_entre_deux_lectures_agit_quand_meme()
    {
        var (terminal, _, run, _) = Attached();

        terminal.Type($"{Esc}[<0;5");
        terminal.Type(";29M");

        Assert.Equal(AttachExit.Dashboard, run.Result.Exit);
    }

    [Fact]
    public void Hors_du_panneau_sans_mode_souris_de_la_session_l_evenement_est_ignore_molette_comprise()
    {
        var (terminal, channels, run, _) = Attached();

        terminal.Type(Sgr(0, 5, 3) + Sgr(0, 5, 3, release: true) + Sgr(64, 5, 3));
        terminal.Type("ok");
        TextCollector.Eventually(() => Encoding.UTF8.GetString(channels[0].Inputs) == "ok", "seule la saisie est transmise");
        terminal.Type("\u0002d");

        Assert.Equal(AttachExit.Detached, run.Result.Exit);
    }

    [Fact]
    public void Hors_du_panneau_avec_la_souris_demandee_par_la_session_l_evenement_lui_est_transmis_dans_son_encodage()
    {
        var (terminal, channels, run, _) = Attached(channelCount: 1);
        channels[0].Output($"{Esc}[?1000h{Esc}[?1006hTRAITE"); // le texte qui suit prouve que les demandes ont été traitées
        terminal.WaitForText("TRAITE");
        var terminalModes = terminal.Output;

        terminal.Type(Sgr(0, 5, 3));
        TextCollector.Eventually(() => channels[0].Inputs.Length > 0, "clic transmis");
        Assert.Equal(Sgr(0, 5, 3), Encoding.ASCII.GetString(channels[0].Inputs)); // coordonnées inchangées : le panneau est en bas

        Assert.Single(Regex.Matches(terminalModes, Regex.Escape($"{Esc}[?1000h"))); // demandé une fois au terminal (par sem), pas relayé en plus

        terminal.Type("\u0002d");
        _ = run.Result;
    }

    [Fact]
    public void Une_session_en_X10_recoit_les_clics_en_octets_bruts()
    {
        var (terminal, channels, run, _) = Attached(channelCount: 1);
        channels[0].Output($"{Esc}[?1000hTRAITE"); // pas d'encodage demandé : X10
        terminal.WaitForText("TRAITE");

        terminal.Type(Sgr(0, 5, 3));

        TextCollector.Eventually(() => channels[0].Inputs.Length >= 6, "clic transmis");
        Assert.Equal([0x1B, (byte)'[', (byte)'M', 32, 37, 35], channels[0].Inputs);
        terminal.Type("\u0002d");
        _ = run.Result;
    }

    [Fact]
    public void Panneau_masque_les_clics_ne_sont_plus_interceptes_et_la_souris_de_la_session_est_relayee_directement()
    {
        var (terminal, channels, run, _) = Attached(channelCount: 1);
        terminal.Type("\u0002s"); // masque le panneau
        TextCollector.Eventually(() => channels[0].Requests.Count >= 4, "pseudo-terminal agrandi");
        Thread.Sleep(250); // les événements encore en route sont jetés pendant un court instant

        terminal.Type(Sgr(0, 5, 29)); // sur l'ancien emplacement des onglets : plus rien n'est à sem, l'entrée va telle quelle à la session

        TextCollector.Eventually(() => channels[0].Inputs.Length > 0, "transmis tel quel");
        Assert.Equal(Sgr(0, 5, 29), Encoding.ASCII.GetString(channels[0].Inputs));
        terminal.Type("\u0002d");
        Assert.Equal(AttachExit.Detached, run.Result.Exit);
    }

    [Fact]
    public void La_fin_de_l_attache_coupe_tous_les_modes_souris()
    {
        Assert.Contains("\u001b[?1000l", AttachClient.ResetModes, StringComparison.Ordinal);
        Assert.Contains("\u001b[?1002l", AttachClient.ResetModes, StringComparison.Ordinal);
        Assert.Contains("\u001b[?1003l", AttachClient.ResetModes, StringComparison.Ordinal);
        Assert.Contains("\u001b[?1006l", AttachClient.ResetModes, StringComparison.Ordinal);
        Assert.Contains("\u001b[?9l", AttachClient.ResetModes, StringComparison.Ordinal);
        Assert.Contains("\u001b[?1005l", AttachClient.ResetModes, StringComparison.Ordinal);
        Assert.Contains("\u001b[?1015l", AttachClient.ResetModes, StringComparison.Ordinal);
        Assert.Contains(AttachClient.MouseOff, ConsoleAttachTerminal.EmergencySequence, StringComparison.Ordinal); // SIGTERM, exception non gérée
    }

    // ---- préfixe en win32-input-mode (Windows Terminal) ----

    /// <summary>Touche en win32-input-mode : <c>CSI Vk;Sc;Uc;Kd;Cs;Rc _</c>.</summary>
    private static string Win32(int vk, int sc, int unicode, bool down, int state = 0) => $"{Esc}[{vk};{sc};{unicode};{(down ? 1 : 0)};{state};1_";

    private static string CtrlBDown => Win32(66, 48, 2, true, 8);   // la séquence réelle : ESC[66;48;2;1;8;1_
    private static string CtrlBUp => Win32(66, 48, 2, false, 8);
    private static string CtrlDown => Win32(17, 29, 0, true, 8);
    private static string CtrlUp => Win32(17, 29, 0, false, 0);

    private static (string Forwarded, string Commands) Parse(PrefixParser parser, string input)
    {
        var events = parser.Feed(Encoding.UTF8.GetBytes(input));
        return (Encoding.UTF8.GetString(events.Where(e => e.Kind == PrefixEventKind.Forward).SelectMany(e => e.Data).ToArray()),
            new string(events.Where(e => e.Kind == PrefixEventKind.Command).Select(e => e.Command).ToArray()));
    }

    [Theory]
    [InlineData('d', 68, 100)]
    [InlineData('n', 78, 110)]
    [InlineData('0', 48, 48)]
    [InlineData('5', 53, 53)]
    [InlineData('s', 83, 115)]
    [InlineData('u', 85, 117)]
    public void Ctrl_b_puis_une_commande_en_win32_input_mode_est_une_commande_et_rien_n_est_relaye(char command, int vk, int unicode)
    {
        var parser = new PrefixParser();

        // la suite réelle : Ctrl enfoncé, b enfoncé (le préfixe), b relâché, Ctrl relâché, commande enfoncée puis relâchée
        var (forwarded, commands) = Parse(parser, CtrlDown + CtrlBDown + CtrlBUp + CtrlUp + Win32(vk, 0, unicode, true) + Win32(vk, 0, unicode, false));

        Assert.Equal(command.ToString(), commands);
        Assert.Equal(CtrlDown, forwarded); // seule la touche Ctrl enfoncée, avant le préfixe, est relayée (la session l'ignore sans la lettre)
    }

    [Fact]
    public void Les_touches_modificatrices_seules_entre_le_prefixe_et_la_commande_ne_l_annulent_pas()
    {
        var parser = new PrefixParser();

        var (forwarded, commands) = Parse(parser, CtrlBDown + Win32(16, 42, 0, true, 16) + Win32(16, 42, 0, false) + Win32(18, 56, 0, true, 2) + Win32(18, 56, 0, false) + CtrlUp
            + Win32(68, 32, 100, true));

        Assert.Equal("d", commands);
        Assert.Equal("", forwarded);
    }

    [Fact]
    public void Le_relachement_de_la_touche_de_commande_est_avale_une_seule_fois()
    {
        var parser = new PrefixParser();

        var (forwarded, commands) = Parse(parser, CtrlBDown + CtrlBUp + Win32(68, 32, 100, true) + Win32(68, 32, 100, false));
        Assert.Equal(("", "d"), (forwarded, commands));

        // une saisie normale ensuite : appui et relâchement de « x » sont relayés intacts
        var typed = Win32(88, 45, 120, true) + Win32(88, 45, 120, false);
        Assert.Equal((typed, ""), Parse(parser, typed));
    }

    [Fact]
    public void Ctrl_b_Ctrl_b_renvoie_la_sequence_d_origine_a_la_session()
    {
        var parser = new PrefixParser();

        var (forwarded, commands) = Parse(parser, CtrlBDown + CtrlBUp + CtrlBDown);

        Assert.Equal(CtrlBDown, forwarded);
        Assert.Equal("", commands);
    }

    [Fact]
    public void Une_autre_touche_apres_le_prefixe_est_ignoree_et_annule_le_prefixe()
    {
        var parser = new PrefixParser();

        var (forwarded, commands) = Parse(parser, CtrlBDown + CtrlBUp + Win32(37, 75, 0, true)); // flèche gauche : ignorée

        Assert.Equal("", commands);
        Assert.Equal("", forwarded);
        // le préfixe n'est plus ouvert : un « d » ensuite est une saisie normale, relayée
        var d = Win32(68, 32, 100, true);
        Assert.Equal((d, ""), Parse(parser, d));
    }

    [Fact]
    public void Une_sequence_win32_coupee_entre_deux_lectures_est_relayee_au_fil_de_l_eau_et_jamais_prise_pour_le_prefixe()
    {
        var parser = new PrefixParser();

        var first = Parse(parser, "\u001b[66;48;");
        var second = Parse(parser, "2;1;8;1_" + Win32(68, 32, 100, true));

        // comme pour CSI u : une séquence coupée est transmise telle quelle (la session la reconstitue), la commande qui suit est alors une saisie normale
        Assert.Equal(CtrlBDown + Win32(68, 32, 100, true), first.Forwarded + second.Forwarded);
        Assert.Equal("", first.Commands + second.Commands);
    }

    [Fact]
    public void La_saisie_ordinaire_en_win32_input_mode_est_relayee_intacte_y_compris_les_lettres_ctrl_autres_que_b()
    {
        var parser = new PrefixParser();
        var input = Win32(65, 30, 97, true) + Win32(65, 30, 97, false) + Win32(67, 46, 3, true, 8) + Win32(13, 28, 13, true) + Win32(8, 14, 8, true);

        Assert.Equal((input, ""), Parse(parser, input)); // a, Ctrl+c, Entrée, Retour arrière : relayés tels quels
    }

    [Fact]
    public void Sans_prefixe_les_chiffres_et_lettres_en_win32_ne_sont_jamais_des_commandes()
    {
        var parser = new PrefixParser();
        var input = Win32(68, 32, 100, true) + Win32(48, 11, 48, true);

        Assert.Equal((input, ""), Parse(parser, input));
    }

    // ---- revue : verrou, octets retenus, capture désactivable, restes en route ----

    /// <summary>Terminal dont l'écriture peut être bloquée (écran qui ne suit plus) : prouve que l'entrée n'attend jamais la sortie.</summary>
    private sealed class BlockingTerminal : IAttachTerminal
    {
        internal volatile bool BlockWrites;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new(false);

        public IDisposable EnterRawMode() => throw new NotSupportedException();
        public int Read(byte[] buffer, CancellationToken cancellation) => throw new NotSupportedException();
        public (int Cols, int Rows) Size => (100, 30);
        public IDisposable WatchResize(Action changed) => throw new NotSupportedException();
        public bool AlternateScreen { get; set; }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (!BlockWrites) return;
            Entered.TrySetResult();
            Release.Wait(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task La_lecture_de_la_souris_ne_prend_jamais_le_verrou_d_une_sortie_bloquee()
    {
        var terminal = new BlockingTerminal();
        var panel = new AttachPanelTests.FakePanel
        {
            Constant = true,
            Zones = [new PanelZone(0, 0, 13, PanelZoneKind.Dashboard)]
        };
        var surface = new AttachPanelSurface(terminal, panel);
        surface.Configure("sem:1", 100, 30, new AttachPanelInfo(Sessions, [], null));
        surface.Paint();
        surface.Output(Encoding.UTF8.GetBytes($"{Esc}[?1000h")); // suivi par le filtre
        terminal.BlockWrites = true;
        var writing = Task.Run(() => surface.Output("la sortie reste bloquée dans l'écriture"u8));
        await terminal.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var probe = Task.Run(() => (surface.MouseActive, surface.HitTest(5, 29), surface.EncodeForSession(new MouseReport(0, 5, 3, false)), surface.SessionMouseModes));
        var finished = await Task.WhenAny(probe, Task.Delay(TimeSpan.FromSeconds(5)));
        terminal.Release.Set();
        await writing;

        Assert.Same(probe, finished); // l'entrée (Ctrl+b d compris) n'attend pas l'écriture de la sortie
        var (active, hit, encoded, modes) = await probe;
        Assert.True(active);
        Assert.Equal((true, new PanelZone(0, 0, 13, PanelZoneKind.Dashboard)), hit);
        Assert.NotNull(encoded);
        Assert.True(modes.Press);
    }

    [Fact]
    public void A_l_affichage_du_panneau_les_octets_retenus_par_le_filtre_sont_ecrits_pas_jetes()
    {
        var terminal = new FakeTerminal();
        var panel = new AttachPanelTests.FakePanel { Constant = true };
        var surface = new AttachPanelSurface(terminal, panel);
        surface.Configure("sem:1", 100, 10, null); // trop bas : pas de panneau
        surface.Output(Encoding.UTF8.GetBytes($"abc{Esc}[")); // « ESC [ » est retenu le temps de savoir ce qui suit
        Assert.Equal("abc", terminal.Output);

        surface.Resize(100, 30); // le panneau apparaît au milieu de la séquence

        Assert.Contains($"{Esc}[", terminal.Output, StringComparison.Ordinal);
        Assert.StartsWith($"abc{Esc}[", terminal.Output, StringComparison.Ordinal); // écrits avant tout le reste, dans l'ordre
    }

    [Fact]
    public void Un_filtre_sans_interception_ni_lignes_reservees_ne_retient_aucun_octet_de_mode_ou_de_marge()
    {
        var filter = new PanelOutputFilter { ContentRows = 0, InterceptMouse = false };

        Assert.Equal($"{Esc}[?1000", Run(filter, $"{Esc}[?1000"));
        Assert.Equal("h", Run(filter, "h"));
        Assert.True(filter.Mouse.Press); // suivi au passage
        Assert.Equal($"{Esc}[1;3", Run(filter, $"{Esc}[1;3"));
        Assert.Equal("h", Run(filter, "h"));
    }

    [Fact]
    public void Ctrl_b_m_desactive_la_capture_de_la_souris_et_rend_les_modes_a_la_session_puis_la_reactive()
    {
        var rig = new SurfaceRig();
        rig.Write($"{Esc}[?1002h{Esc}[?1005h");
        var mark = rig.Mark;

        rig.Surface.ToggleMouse();

        var written = rig.Since(mark);
        Assert.False(rig.Panel.MouseCapture); // mémorisé
        Assert.False(rig.Surface.MouseActive);
        Assert.Equal((false, (PanelZone?)null), rig.Surface.HitTest(5, 29)); // onglets non cliquables
        Assert.Contains($"{Esc}[?1002h", written, StringComparison.Ordinal); // la session retrouve exactement ses modes
        Assert.Contains($"{Esc}[?1000l", written, StringComparison.Ordinal); // celui de sem est coupé
        mark = rig.Mark;
        rig.Write($"{Esc}[?1000h"); // relais direct
        Assert.Equal($"{Esc}[?1000h", rig.Since(mark));

        mark = rig.Mark;
        rig.Surface.ToggleMouse();
        Assert.True(rig.Panel.MouseCapture);
        Assert.True(rig.Surface.MouseActive);
        Assert.Contains($"{Esc}[?1006h", rig.Since(mark), StringComparison.Ordinal);
    }

    [Fact]
    public void Une_capture_desactivee_au_depart_ne_demande_aucune_souris_au_terminal()
    {
        var terminal = new FakeTerminal();
        var panel = new AttachPanelTests.FakePanel { Constant = true, MouseCapture = false };
        var surface = new AttachPanelSurface(terminal, panel);
        surface.Configure("sem:1", 100, 30, new AttachPanelInfo(Sessions, [], null));
        surface.Paint();

        Assert.DoesNotContain("?1000h", terminal.Output, StringComparison.Ordinal);
        Assert.False(surface.MouseActive);
        surface.Output(Encoding.UTF8.GetBytes($"{Esc}[?1000h"));
        Assert.EndsWith($"{Esc}[?1000h", terminal.Output, StringComparison.Ordinal); // la session garde sa souris
    }

    [Fact]
    public void Apres_Ctrl_b_m_les_clics_vont_a_la_session_et_les_onglets_ne_sont_plus_cliquables()
    {
        var (terminal, channels, run, panel) = Attached(channelCount: 1);

        terminal.Type("\u0002m");
        TextCollector.Eventually(() => !panel.MouseCapture, "capture désactivée");
        Thread.Sleep(250); // les événements encore en route sont jetés pendant un court instant
        terminal.Type(Sgr(0, 5, 29)); // sur l'onglet du tableau de bord : plus rien n'est à sem

        TextCollector.Eventually(() => channels[0].Inputs.Length > 0, "transmis tel quel à la session");
        Assert.Equal(Sgr(0, 5, 29), Encoding.ASCII.GetString(channels[0].Inputs));
        terminal.Type("\u0002d");
        Assert.Equal(AttachExit.Detached, run.Result.Exit);
    }

    [Fact]
    public void Les_evenements_souris_en_route_juste_apres_un_reglage_sont_jetes_pas_transmis_bruts()
    {
        var router = new MouseInputRouter();
        router.DropMouseFor(TimeSpan.FromSeconds(30));

        var chunks = router.Process(Encoding.UTF8.GetBytes($"a{Esc}[<0;5;3Mb"), intercept: false);

        Assert.Equal(["data:a", "data:b"], Describe(chunks));
        var after = new MouseInputRouter();
        Assert.Equal([$"data:{Esc}[<0;5;3M"], Describe(after.Process(Encoding.UTF8.GetBytes($"{Esc}[<0;5;3M"), intercept: false)));
    }

    [Fact]
    public void Le_relachement_de_la_commande_win32_qui_change_de_session_n_est_pas_relaye_a_la_nouvelle_session()
    {
        var terminal = new FakeTerminal { CurrentSize = (100, 30) };
        FakeChannel first = new(), second = new();
        var queue = new Queue<FakeChannel>([first, second]);
        var client = new AttachClient(terminal, () => queue.Dequeue(), () => Sessions, null, Timeout.InfiniteTimeSpan, silenceBeforeRedraw: Timeout.InfiniteTimeSpan);
        var run = new RunningAttach(client, "sem:1");
        TextCollector.Eventually(() => first.Requests.Count >= 3, "attache");

        terminal.Type(CtrlBDown + CtrlBUp + Win32(78, 49, 110, true)); // Ctrl+b n : appui de « n »
        TextCollector.Eventually(() => second.Requests.Count >= 1, "attache à la session suivante");
        terminal.Type(Win32(78, 49, 110, false)); // son relâchement arrive après le changement de session
        terminal.Type("ok");
        TextCollector.Eventually(() => Encoding.UTF8.GetString(second.Inputs) == "ok", "seule la saisie suivante est transmise");
        terminal.Type("\u0002d");

        Assert.Equal(AttachExit.Detached, run.Result.Exit);
    }
}
