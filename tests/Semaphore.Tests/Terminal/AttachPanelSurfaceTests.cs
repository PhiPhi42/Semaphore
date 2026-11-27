using System.Text;
using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Usage;
using Semaphore.Tests.Host;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Terminal;

/// <summary>Côté terminal du panneau, sans canal ni fils : états du filtre, fin d'attache, délais de garde, redessin seulement si l'information change.</summary>
public class AttachPanelSurfaceTests
{
    private const string Esc = "\u001b";

    private static readonly HostedSession[] Sessions =
    [
        new() { Id = "s1", Target = "sem:1", Group = "sem", Position = 1, Title = "Alpha", Pid = 101 },
        new() { Id = "s2", Target = "sem:2", Group = "sem", Position = 2, Title = "Beta", Pid = 102 }
    ];

    private sealed class Rig
    {
        internal readonly FakeTerminal Terminal = new();
        internal readonly AttachPanelTests.FakePanel Panel = new() { Constant = true };
        internal readonly FakeTime Time = new(DateTimeOffset.UnixEpoch);
        internal readonly AttachPanelSurface Surface;

        internal Rig(int columns = 100, int rows = 30)
        {
            Surface = new AttachPanelSurface(Terminal, Panel, Time);
            Surface.Configure("sem:1", columns, rows, new AttachPanelInfo(Sessions, [], null));
            Surface.Paint();
        }

        internal string Since(int mark) => Terminal.Output[mark..];

        internal int Mark => Terminal.Output.Length;

        internal void Write(string text) => Surface.Output(Encoding.UTF8.GetBytes(text));
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public void Le_panneau_remet_a_zero_attributs_et_jeu_de_caracteres_avant_chaque_effacement_de_ligne()
    {
        var rig = new Rig();

        var output = rig.Terminal.Output;

        Assert.Contains($"{Esc}[0m{Esc}(B\u000f{Esc}[29;1H{Esc}[2K", output, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[0m{Esc}(B\u000f{Esc}[30;1H{Esc}[2K", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Un_changement_d_ecran_alternatif_rétablit_la_marge_et_redessine_le_panneau()
    {
        var rig = new Rig();
        var mark = rig.Mark;

        rig.Write($"{Esc}[?1049h");

        var written = rig.Since(mark);
        Assert.Contains($"{Esc}[?1049h", written, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[1;28r", written, StringComparison.Ordinal); // marge du nouveau tampon
        Assert.Contains("ONGLETS", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Le_panneau_n_est_redessine_que_si_ce_qu_il_montre_change()
    {
        var rig = new Rig();
        var mark = rig.Mark;

        rig.Surface.SetInfo(new AttachPanelInfo(Sessions, [], null)); // même rendu
        Assert.Equal("", rig.Since(mark));

        rig.Panel.Constant = false; // le rendu dépend maintenant du nombre de collectes
        rig.Surface.SetInfo(new AttachPanelInfo(Sessions, [], null));
        Assert.Equal(1, Count(rig.Since(mark), "ONGLETS"));
    }

    [Fact]
    public void Une_mise_a_jour_synchronisee_jamais_terminee_ne_prive_pas_le_panneau_de_dessin_apres_une_seconde()
    {
        var rig = new Rig();
        rig.Write($"{Esc}[?2026h{Esc}[2Jtexte");
        var mark = rig.Mark;

        rig.Surface.Tick();
        Assert.Equal("", rig.Since(mark)); // bloc en cours : rien

        rig.Time.Now += PanelOutputFilter.SynchronizedLimit + TimeSpan.FromMilliseconds(50);
        rig.Surface.Tick(); // l'horloge du fil de rafraîchissement
        Assert.Contains("ONGLETS", rig.Since(mark), StringComparison.Ordinal);
    }

    [Fact]
    public void Un_curseur_sauvegarde_jamais_restaure_ne_prive_pas_le_panneau_de_dessin_apres_trois_secondes()
    {
        var rig = new Rig();
        rig.Write($"{Esc}7{Esc}[2J");
        var mark = rig.Mark;

        rig.Time.Now += TimeSpan.FromSeconds(2);
        rig.Surface.Tick();
        Assert.Equal("", rig.Since(mark));

        rig.Time.Now += TimeSpan.FromSeconds(2);
        rig.Surface.SetInfo(new AttachPanelInfo(Sessions, [], null)); // SetInfo sert aussi d'horloge
        Assert.Contains("ONGLETS", rig.Since(mark), StringComparison.Ordinal);
    }

    [Fact]
    public void Un_terminal_qui_grandit_efface_les_anciennes_lignes_du_panneau_avant_de_poser_le_nouveau()
    {
        var rig = new Rig(rows: 30);
        var mark = rig.Mark;

        var ptyRows = rig.Surface.Resize(100, 40);

        var written = rig.Since(mark);
        Assert.Equal(38, ptyRows);
        var oldLine = written.IndexOf($"{Esc}[29;1H{Esc}[2K", StringComparison.Ordinal);
        var newMargin = written.IndexOf($"{Esc}[1;38r", StringComparison.Ordinal);
        Assert.True(oldLine >= 0 && newMargin > oldLine, written);
        Assert.Contains($"{Esc}[30;1H{Esc}[2K", written, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[39;1H{Esc}[2KONGLETS", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Apres_la_fin_plus_rien_n_est_ecrit_par_aucun_chemin()
    {
        var rig = new Rig();
        rig.Surface.End();
        var mark = rig.Mark;

        rig.Write($"texte{Esc}[2J");
        rig.Surface.Paint();
        rig.Surface.SetInfo(new AttachPanelInfo(Sessions, [], null));
        rig.Surface.Tick();
        var afterResize = rig.Surface.Resize(80, 24);
        var afterToggle = rig.Surface.Toggle(80, 24);
        rig.Surface.End("rien");

        Assert.Equal("", rig.Since(mark));
        Assert.Equal(28, afterResize); // les lignes ne bougent plus (dernier état connu)
        Assert.Equal(28, afterToggle);
        Assert.True(rig.Panel.Enabled); // la bascule n'a pas été prise en compte
        Assert.False(rig.Surface.Active);
    }

    [Fact]
    public void La_bascule_enregistre_la_preference_et_rend_les_lignes_du_pseudo_terminal()
    {
        var rig = new Rig();

        var hidden = rig.Surface.Toggle(100, 30);
        var mark = rig.Mark;
        var shown = rig.Surface.Toggle(100, 30);

        Assert.Equal(30, hidden);
        Assert.Equal(28, shown);
        Assert.True(rig.Panel.Enabled);
        Assert.Contains($"{Esc}[1;28r", rig.Since(mark), StringComparison.Ordinal);
    }

    [Fact]
    public void Un_panneau_masque_ne_filtre_rien_et_la_reapparition_repart_d_un_filtre_neuf()
    {
        var rig = new Rig();
        rig.Surface.Toggle(100, 30); // masqué
        var mark = rig.Mark;

        rig.Write($"{Esc}7{Esc}[1;3"); // transmis tel quel, rien de retenu
        Assert.Equal($"{Esc}7{Esc}[1;3", rig.Since(mark));

        rig.Surface.Toggle(100, 30); // affiché : l'état « curseur sauvegardé » d'avant ne bloque pas
        mark = rig.Mark;
        rig.Write("x");
        Assert.Equal("x", rig.Since(mark));
        Assert.True(rig.Surface.Active);
    }

    [Fact]
    public void La_collecte_du_panneau_ne_lit_que_les_sessions_des_onglets_et_respecte_l_annulation()
    {
        var asked = new List<string>();
        var panel = new AttachPanel(targets =>
        {
            asked.AddRange(targets);
            return [];
        }, new RateLimitStore(null), new PreferencesStore(null), TimeProvider.System);
        HostedSession[] hosted =
        [
            new() { Id = "d", Target = "sem:0", Group = "sem", Position = 0, Title = "Tableau", Pid = 1, Role = "dashboard" },
            new() { Id = "a", Target = "sem:1", Group = "sem", Position = 1, Title = "Alpha", Pid = 2 },
            new() { Id = "b", Target = "sem:2", Group = "sem", Position = 2, Title = "Beta", Pid = 3, Exited = true },
            new() { Id = "c", Target = "sem:3", Group = "sem", Position = 3, Title = "Gamma", Pid = 4 },
            new() { Id = "x", Target = "autre:1", Group = "autre", Position = 1, Title = "Ailleurs", Pid = 5 }
        ];

        var info = panel.Collect(hosted, "sem:1", CancellationToken.None);

        Assert.Equal(["sem:1", "sem:3"], asked);
        Assert.Equal(5, info.Sessions.Count);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => panel.Collect(hosted, "sem:1", cancelled.Token));
        Assert.Equal(2, asked.Count); // aucune collecte n'a commencé
    }
}
