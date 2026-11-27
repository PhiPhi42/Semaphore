using System.Text.RegularExpressions;
using Semaphore.Cli.Dashboard;
using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Host;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Usage;
using Semaphore.Tests.Host;
using Semaphore.Tests.Support;
using Spectre.Console;

namespace Semaphore.Tests.Terminal;

/// <summary>Lot 0.10.0 : mode usage du panneau d'attache (<c>Ctrl+b u</c>) : hauteur variable, pseudo-terminal, terminal trop bas, largeur réduite, collecte de l'usage.</summary>
public class Lot0100Tests
{
    private const string Esc = "\u001b";
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

    private static readonly HostedSession[] Sessions =
    [
        new() { Id = "s1", Target = "sem:1", Group = "sem", Position = 1, Title = "Alpha", Pid = 101 },
        new() { Id = "s2", Target = "sem:2", Group = "sem", Position = 2, Title = "Beta", Pid = 102 }
    ];

    private sealed class SurfaceRig
    {
        internal readonly FakeTerminal Terminal = new();
        internal readonly AttachPanelTests.FakePanel Panel = new() { Constant = true };
        internal readonly AttachPanelSurface Surface;

        internal SurfaceRig(int columns = 100, int rows = 30, bool usage = false)
        {
            Panel.UsageMode = usage;
            Surface = new AttachPanelSurface(Terminal, Panel);
            Ptyrows = Surface.Configure("sem:1", columns, rows, new AttachPanelInfo(Sessions, [], null));
            Surface.Paint();
        }

        internal int Ptyrows { get; }
        internal int Mark => Terminal.Output.Length;
        internal string Since(int mark) => Terminal.Output[mark..];
    }

    // ---- surface : hauteur variable ----

    [Fact]
    public void Le_mode_usage_reserve_huit_lignes_et_dessine_les_lignes_d_usage_au_dessus_des_deux_lignes_habituelles()
    {
        var rig = new SurfaceRig();
        var mark = rig.Mark;

        var pty = rig.Surface.ToggleUsage(100, 30);

        var written = rig.Since(mark);
        Assert.Equal(22, pty); // 30 − 8 : un seul changement de taille pour le pseudo-terminal
        Assert.Equal(8, rig.Surface.PanelHeight);
        Assert.True(rig.Surface.UsageActive);
        Assert.True(rig.Panel.UsageMode); // mémorisé
        Assert.Contains($"{Esc}[1;22r", written, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[23;1H{Esc}[2KUSAGE1[100]", written, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[28;1H{Esc}[2KUSAGE6[100]", written, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[29;1H{Esc}[2KONGLETS", written, StringComparison.Ordinal);
        Assert.Contains($"{Esc}[30;1H{Esc}[2KDETAIL", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Revenir_au_mode_normal_efface_les_lignes_rendues_a_la_session_et_remet_la_marge()
    {
        var rig = new SurfaceRig(usage: true);
        Assert.Equal(22, rig.Ptyrows);
        var mark = rig.Mark;

        var pty = rig.Surface.ToggleUsage(100, 30);

        var written = rig.Since(mark);
        Assert.Equal(28, pty);
        Assert.False(rig.Panel.UsageMode);
        var clearTop = written.IndexOf($"{Esc}[23;1H{Esc}[2K", StringComparison.Ordinal);
        var margin = written.IndexOf($"{Esc}[1;28r", StringComparison.Ordinal);
        Assert.True(clearTop >= 0 && margin > clearTop, "les anciennes lignes d'usage sont effacées avant la nouvelle marge");
        Assert.Contains($"{Esc}[28;1H{Esc}[2K", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Un_terminal_trop_bas_refuse_le_mode_usage_garde_le_mode_normal_et_l_indique()
    {
        var rig = new SurfaceRig(rows: 25);
        var mark = rig.Mark;

        var pty = rig.Surface.ToggleUsage(100, 25);

        var written = rig.Since(mark);
        Assert.Equal(23, pty); // 25 − 2 : mode normal
        Assert.False(rig.Surface.UsageActive);
        Assert.True(rig.Panel.UsageMode); // la préférence est mémorisée (elle vaudra sur un terminal plus haut)
        Assert.Contains("DETAIL[sem:1]REFUSED", written, StringComparison.Ordinal);
        Assert.DoesNotContain("USAGE1", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Un_redimensionnement_active_ou_retire_le_mode_usage_selon_la_hauteur()
    {
        var rig = new SurfaceRig(usage: true);
        Assert.True(rig.Surface.UsageActive);

        Assert.Equal(23, rig.Surface.Resize(100, 25)); // trop bas : mode normal
        Assert.False(rig.Surface.UsageActive);
        Assert.Equal(2, rig.Surface.PanelHeight);

        Assert.Equal(32, rig.Surface.Resize(100, 40)); // assez haut : mode usage rétabli
        Assert.True(rig.Surface.UsageActive);
        Assert.Equal(8, rig.Surface.PanelHeight);
    }

    [Fact]
    public void Le_mode_usage_depuis_un_panneau_masque_le_fait_apparaitre()
    {
        var rig = new SurfaceRig();
        Assert.Equal(30, rig.Surface.Toggle(100, 30)); // masqué (Ctrl+b s)
        Assert.False(rig.Panel.Enabled);

        var pty = rig.Surface.ToggleUsage(100, 30);

        Assert.Equal(22, pty);
        Assert.True(rig.Panel.Enabled);
        Assert.True(rig.Panel.UsageMode);
    }

    [Fact]
    public void Ctrl_b_s_masque_aussi_le_mode_usage_et_le_reaffiche_dans_le_meme_mode()
    {
        var rig = new SurfaceRig(usage: true);

        Assert.Equal(30, rig.Surface.Toggle(100, 30));
        Assert.Equal(22, rig.Surface.Toggle(100, 30));
        Assert.True(rig.Panel.UsageMode);
    }

    // ---- attache : un seul redimensionnement, collecte de l'usage seulement en mode usage ----

    [Fact]
    public void Ctrl_b_u_change_la_taille_du_pseudo_terminal_une_seule_fois_et_l_usage_n_est_collecte_qu_en_mode_usage()
    {
        var terminal = new FakeTerminal { CurrentSize = (100, 30) };
        var channel = new FakeChannel();
        var panel = new AttachPanelTests.FakePanel { Constant = true };
        var client = new AttachClient(terminal, () => channel, () => Sessions, panel, TimeSpan.FromMilliseconds(30),
            silenceBeforeRedraw: Timeout.InfiniteTimeSpan);
        var run = new RunningAttach(client, "sem:1");
        TextCollector.Eventually(() => channel.Requests.Count >= 3, "attache");
        TextCollector.Eventually(() => panel.UsageRequests.Count >= 2, "collectes en mode normal");
        Assert.All(panel.UsageRequests, asked => Assert.False(asked)); // pas d'usage en mode normal

        terminal.Type("\u0002u");
        TextCollector.Eventually(() => channel.Requests.Count >= 4, "redimensionnement de la bascule");
        TextCollector.Eventually(() => panel.UsageRequests.Any(asked => asked), "l'usage est collecté en mode usage");
        Thread.Sleep(100);
        var toggled = channel.Requests[3];
        Assert.Equal((HostOps.Resize, 100, 22), (toggled.Op, toggled.Cols!.Value, toggled.Rows!.Value));
        Assert.Equal(4, channel.Requests.Count); // un seul changement de taille pour la bascule
        Assert.Empty(channel.Inputs); // la touche n'atteint jamais la session

        terminal.Type("\u0002u");
        TextCollector.Eventually(() => channel.Requests.Count >= 5, "retour au mode normal");
        Assert.Equal(28, channel.Requests[4].Rows);
        var seen = panel.UsageRequests.Count;
        TextCollector.Eventually(() => panel.UsageRequests.Count >= seen + 2, "collectes après le retour");
        Assert.False(panel.UsageRequests.Last());

        channel.Event(HostEvent.Closed);
        _ = run.Result;
    }

    // ---- rendu des blocs ----

    private static UsageReport Report() => new(Now,
        new UsageWindow("5 h", new TokenCounts(100, 100, 0, 0), new Dictionary<string, TokenCounts>()),
        new UsageWindow("jour", new TokenCounts(100, 100, 0, 0), new Dictionary<string, TokenCounts>()),
        new UsageWindow("7 j", new TokenCounts(900, 100, 0, 0),
            new Dictionary<string, TokenCounts> { ["claude-opus-4-5"] = new(600, 100, 0, 0), ["claude-sonnet-4-5"] = new(300, 0, 0, 0) }),
        new Dictionary<string, TokenCounts> { ["Explore"] = new(200, 0, 0, 0), ["general-purpose"] = new(100, 0, 0, 0) });

    private static AttachPanelInfo Info(bool withData = true) => new(Sessions,
        [new SessionView { Id = "a", SessionId = "a1", Name = "alpha", TmuxTarget = "sem:1", State = SessionState.Running, Alive = true }],
        withData ? new RateLimitSnapshot(new RateWindow(34, Now.AddHours(2)), new RateWindow(12, Now.AddDays(3)), Now) : null,
        withData ? Report() : null);

    private static OffscreenRenderer Offscreen() => new(AnsiConsole.Create(new AnsiConsoleSettings
    {
        Ansi = AnsiSupport.Yes,
        ColorSystem = ColorSystemSupport.TrueColor,
        Out = new AnsiConsoleOutput(TextWriter.Null)
    }));

    private static string Plain(string line) => Regex.Replace(line, "\u001b\\[[0-9;]*m", "");

    private static IReadOnlyList<string> Usage(int columns, bool withData = true, bool refused = false, OffscreenRenderer? offscreen = null) =>
        AttachPanel.Compose(Info(withData), "sem:1", columns, Now, usage: true, usageRefused: refused, offscreen: offscreen ?? Offscreen());

    [Fact]
    public void Le_mode_usage_rend_huit_lignes_separateur_blocs_puis_les_deux_lignes_habituelles()
    {
        var lines = Usage(140);

        Assert.Equal(AttachPanelLayout.UsageRows, lines.Count);
        Assert.Contains("Usage", Plain(lines[0]), StringComparison.Ordinal);
        var blocks = string.Join("\n", lines.Skip(1).Take(5).Select(Plain));
        Assert.Contains("Forfait", blocks, StringComparison.Ordinal);
        Assert.Contains("↻", blocks, StringComparison.Ordinal); // heure de réinitialisation
        Assert.Contains("Modèles · 7 j", blocks, StringComparison.Ordinal);
        Assert.Contains("opus-4-5", blocks, StringComparison.Ordinal);
        Assert.Contains("Agents · 7 j", blocks, StringComparison.Ordinal);
        Assert.Contains("Explore", blocks, StringComparison.Ordinal);
        Assert.Contains(" 1 alpha ●", Plain(lines[6]), StringComparison.Ordinal); // onglets
        Assert.Contains("alpha", Plain(lines[7]), StringComparison.Ordinal);       // session courante
        Assert.Equal(2, AttachPanel.Compose(Info(), "sem:1", 140, Now).Count);     // mode normal inchangé
    }

    [Fact]
    public void Quand_la_largeur_manque_les_agents_disparaissent_d_abord_puis_les_modeles_le_forfait_reste()
    {
        string Blocks(int columns) => string.Join("\n", Usage(columns).Skip(1).Take(5).Select(Plain));

        var wide = Blocks(140);
        var medium = Blocks(70);
        var narrow = Blocks(45);

        Assert.True(wide.Contains("Forfait") && wide.Contains("Modèles") && wide.Contains("Agents"), wide);
        Assert.True(medium.Contains("Forfait") && medium.Contains("Modèles") && !medium.Contains("Agents"), medium);
        Assert.True(narrow.Contains("Forfait") && !narrow.Contains("Modèles") && !narrow.Contains("Agents"), narrow);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(60)]
    [InlineData(80)]
    [InlineData(200)]
    public void Chaque_ligne_du_mode_usage_tient_dans_la_largeur(int columns)
    {
        foreach (var line in Usage(columns))
            Assert.True(AttachPanel.Cells(Plain(line)) <= columns - 1, $"{columns} colonnes : « {Plain(line)} »");
    }

    [Fact]
    public void Sans_donnees_d_usage_les_blocs_disent_qu_il_n_y_a_rien_et_la_hauteur_reste_la_meme()
    {
        var lines = Usage(140, withData: false);

        Assert.Equal(AttachPanelLayout.UsageRows, lines.Count);
        Assert.Contains("aucune donnée", string.Join("\n", lines.Select(Plain)), StringComparison.Ordinal);
        Assert.Equal(AttachPanelLayout.UsageRows, AttachPanel.Compose(Info(), "sem:1", 140, Now, usage: true).Count); // sans rendu hors écran : lignes vides
    }

    [Fact]
    public void Un_terminal_trop_bas_est_indique_dans_la_ligne_de_la_session()
    {
        var normal = AttachPanel.Compose(Info(), "sem:1", 140, Now, usage: false, usageRefused: true);

        Assert.Equal(2, normal.Count);
        Assert.Contains("u : fenêtre trop basse", Plain(normal[1]), StringComparison.Ordinal);
        Assert.DoesNotContain("trop basse", Plain(AttachPanel.Compose(Info(), "sem:1", 140, Now)[1]), StringComparison.Ordinal);
    }

    // ---- collecte de l'usage ----

    [Fact]
    public void L_usage_n_est_calcule_qu_en_mode_usage_et_au_plus_une_fois_par_minute()
    {
        var time = new FakeTime(Now);
        var calls = 0;
        var panel = new AttachPanel(_ => [], new RateLimitStore(null), new PreferencesStore(null), time, usage: () =>
        {
            calls++;
            return Report();
        });

        var normal = panel.Collect(Sessions, "sem:1", CancellationToken.None, includeUsage: false);
        Assert.Equal(0, calls);
        Assert.Null(normal.Usage);

        var first = panel.Collect(Sessions, "sem:1", CancellationToken.None, includeUsage: true);
        time.Now += TimeSpan.FromSeconds(30);
        var second = panel.Collect(Sessions, "sem:1", CancellationToken.None, includeUsage: true);
        Assert.Equal(1, calls); // réutilisé
        Assert.NotNull(first.Usage);
        Assert.Same(first.Usage, second.Usage);

        time.Now += TimeSpan.FromSeconds(31);
        panel.Collect(Sessions, "sem:1", CancellationToken.None, includeUsage: true);
        Assert.Equal(2, calls);

        Assert.Throws<OperationCanceledException>(() =>
        {
            time.Now += TimeSpan.FromMinutes(5);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            panel.Collect(Sessions, "sem:1", cancelled.Token, includeUsage: true);
        });
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Une_erreur_de_calcul_de_l_usage_garde_le_rapport_precedent()
    {
        var time = new FakeTime(Now);
        var fail = false;
        var panel = new AttachPanel(_ => [], new RateLimitStore(null), new PreferencesStore(null), time,
            usage: () => fail ? throw new IOException("disque") : Report());
        var good = panel.Collect(Sessions, "sem:1", CancellationToken.None, includeUsage: true);

        fail = true;
        time.Now += TimeSpan.FromMinutes(2);
        var after = panel.Collect(Sessions, "sem:1", CancellationToken.None, includeUsage: true);

        Assert.Same(good.Usage, after.Usage);
    }

    [Fact]
    public void Le_mode_usage_est_memorise_dans_les_preferences_sans_perdre_le_reste()
    {
        using var dir = new TempDir();
        var store = new PreferencesStore(dir.Combine("cfg"));
        var panel = new AttachPanel(_ => [], new RateLimitStore(null), store, TimeProvider.System);
        Assert.False(panel.UsageMode);

        store.Save(new UserPreferences(DensityMode.Compact, BackendKind.Native, AttachPanel: false));
        panel.UsageMode = true;
        var loaded = new PreferencesStore(dir.Combine("cfg")).Load();

        Assert.Equal(new UserPreferences(DensityMode.Compact, BackendKind.Native, AttachPanel: false, AttachPanelUsage: true), loaded);
        Assert.True(panel.UsageMode);
        panel.UsageMode = false;
        Assert.False(new PreferencesStore(dir.Combine("cfg")).Load().AttachPanelUsage);
    }
}
