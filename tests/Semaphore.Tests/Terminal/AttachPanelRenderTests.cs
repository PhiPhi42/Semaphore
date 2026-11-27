using System.Text.RegularExpressions;
using Semaphore.Cli.Rendering;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Usage;

namespace Semaphore.Tests.Terminal;

/// <summary>Rendu du panneau d'attache : onglets, ligne de la session courante, troncature selon la largeur.</summary>
public class AttachPanelRenderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

    private static HostedSession Hosted(int position, string title, bool exited = false, string? role = null) => new()
    {
        Id = $"h{position}", Target = $"sem:{position}", Group = "sem", Position = position, Title = title, Pid = 100 + position, Exited = exited, Role = role
    };

    private static SessionView View(string target, string name, SessionState state = SessionState.Idle, long context = 0, long max = 1_000_000,
        string? model = null, int agentsActive = 0, int agentsTotal = 0, string? needs = null) => new()
    {
        Id = name, SessionId = name + "-id", Name = name, TmuxTarget = target, State = state, Alive = true, ContextTokens = context, ContextMax = max,
        Model = model, AgentsActive = agentsActive, AgentsTotal = agentsTotal, Needs = needs
    };

    private static readonly HostedSession[] Three = [Hosted(0, "Tableau", role: "dashboard"), Hosted(1, "cymanage"), Hosted(2, "quorum"), Hosted(3, "semaphore")];

    private static AttachPanelInfo Info(IReadOnlyList<SessionView>? views = null, RateLimitSnapshot? limits = null, IReadOnlyList<HostedSession>? sessions = null) =>
        new(sessions ?? Three, views ??
        [
            View("sem:1", "cymanage", SessionState.Running, 340_000, model: "claude-opus-4-5-20251101", agentsActive: 1, agentsTotal: 3),
            View("sem:2", "quorum", SessionState.WaitingInput),
            View("sem:3", "semaphore", SessionState.Running, 50_000)
        ], limits);

    private static string Plain(string line) => Regex.Replace(line, "\u001b\\[[0-9;]*m", "");

    private static int Cells(string line) => AttachPanel.Cells(Plain(line));

    private static IReadOnlyList<string> Render(AttachPanelInfo info, string target, int columns) => AttachPanel.Compose(info, target, columns, Now);

    private static RateLimitSnapshot Limits(double five = 34, double seven = 12) =>
        new(new RateWindow(five, Now.AddHours(2)), new RateWindow(seven, Now.AddDays(3)), Now);

    [Fact]
    public void La_ligne_des_onglets_numerote_les_sessions_sans_le_tableau_de_bord_avec_une_pastille_d_etat()
    {
        var lines = Render(Info(), "sem:1", 120);

        Assert.Equal(2, lines.Count);
        Assert.Equal(" 0 ⌂ tableau  1 cymanage ●  2 quorum ?  3 semaphore ● ", Plain(lines[0])); // onglet du tableau de bord en tête
    }

    [Fact]
    public void La_session_courante_est_en_evidence_avec_les_couleurs_de_la_barre_tmux_et_l_attente_ressort()
    {
        var lines = Render(Info(), "sem:2", 120);

        Assert.Contains("\u001b[1;38;5;235;48;5;180m 2 quorum ", lines[0], StringComparison.Ordinal); // fg 235, bg 180, gras
        Assert.Contains("\u001b[1;30;43m?", Render(Info(), "sem:1", 120)[0], StringComparison.Ordinal); // en attente, non courante : fond jaune
    }

    [Fact]
    public void Les_sessions_terminees_sont_exclues_sauf_la_courante_comme_pour_la_navigation()
    {
        HostedSession[] sessions = [Hosted(1, "a"), Hosted(2, "b", exited: true), Hosted(3, "c")];

        Assert.Equal(" 0 ⌂ tableau  1 a ○  2 c ○ ", Plain(Render(Info([], null, sessions), "sem:1", 100)[0]));
        Assert.Equal(" 0 ⌂ tableau  1 a ○  2 b ✓  3 c ○ ", Plain(Render(Info([], null, sessions), "sem:2", 100)[0]));
    }

    [Fact]
    public void La_ligne_de_la_session_montre_nom_modele_contexte_agents_forfait_et_rappel()
    {
        var line = Plain(Render(Info(limits: Limits()), "sem:1", 200)[1]);

        Assert.Equal(" opus-4-5 · ██░░░ 34 % 340k/1M · agents 1/3 · 5 h 34 % · 7 j 12 % · Ctrl+b puis : 0 tableau · n/p · d quitter · u usage · s masquer · m souris", line);
    }

    [Fact]
    public void Sans_donnees_de_forfait_ni_agents_ni_modele_ces_elements_sont_omis()
    {
        var line = Plain(Render(Info(), "sem:3", 200)[1]);

        Assert.Equal(" ░░░░░ 5 % 50k/1M · Ctrl+b puis : 0 tableau · n/p · d quitter · u usage · s masquer · m souris", line);
    }

    [Fact]
    public void Une_fenetre_de_forfait_echue_n_est_pas_affichee()
    {
        var expired = new RateLimitSnapshot(new RateWindow(80, Now.AddMinutes(-1)), new RateWindow(12, Now.AddDays(3)), Now.AddHours(-6));

        var line = Plain(Render(Info(limits: expired), "sem:3", 200)[1]);

        Assert.DoesNotContain("5 h", line, StringComparison.Ordinal);
        Assert.Contains("7 j 12 %", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Le_contexte_inconnu_est_une_barre_vide()
    {
        var line = Plain(Render(Info(), "sem:2", 200)[1]);

        Assert.StartsWith(" ░░░░░ - · Ctrl+b", line, StringComparison.Ordinal);
    }

    [Fact]
    public void L_action_attendue_passe_en_premier()
    {
        var views = new[] { View("sem:1", "cymanage", SessionState.WaitingInput, 340_000, needs: "Autoriser Bash : rm -rf build") };

        var line = Plain(Render(Info(views), "sem:1", 200)[1]);

        Assert.StartsWith(" ◆ Autoriser Bash : rm -rf build · ██░░░ ", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(60)]
    [InlineData(80)]
    [InlineData(200)]
    public void Chaque_ligne_tient_dans_la_largeur_a_toutes_les_tailles(int columns)
    {
        var views = new[]
        {
            View("sem:1", "cymanage", SessionState.Running, 340_000, model: "claude-opus-4-5-20251101", agentsActive: 1, agentsTotal: 3,
                needs: "Autoriser la commande Bash : git push origin main --force-with-lease"),
            View("sem:2", "quorum", SessionState.WaitingInput),
            View("sem:3", "semaphore", SessionState.Running, 50_000)
        };

        foreach (var target in new[] { "sem:1", "sem:2", "sem:3" })
        foreach (var line in Render(Info(views, Limits()), target, columns))
            Assert.True(Cells(line) <= columns - 1, $"{columns} colonnes, {target} : {Cells(line)} colonnes « {Plain(line)} »");
    }

    [Fact]
    public void Quand_la_largeur_manque_le_forfait_les_agents_le_modele_puis_le_nom_disparaissent_en_premier()
    {
        var info = Info(limits: Limits());

        var wide = Plain(Render(info, "sem:1", 150)[1]);
        var tighter = Plain(Render(info, "sem:1", 85)[1]);
        var narrow = Plain(Render(info, "sem:1", 48)[1]);
        var narrowest = Plain(Render(info, "sem:1", 40)[1]);

        Assert.Contains("7 j 12 %", wide, StringComparison.Ordinal);
        Assert.DoesNotContain("7 j", tighter, StringComparison.Ordinal);
        Assert.Contains("34 % 340k/1M", tighter, StringComparison.Ordinal);
        Assert.Contains("Ctrl+b puis : 0 tableau · n/p · d quitter", tighter, StringComparison.Ordinal);
        Assert.DoesNotContain("s masquer", tighter, StringComparison.Ordinal); // version moyenne du rappel
        Assert.DoesNotContain("agents", narrow, StringComparison.Ordinal);
        Assert.DoesNotContain("opus", narrow, StringComparison.Ordinal);
        Assert.Contains("34 %", narrow, StringComparison.Ordinal);
        Assert.Contains("34 %", narrowest, StringComparison.Ordinal); // le contexte et le rappel restent en dernier
        Assert.Contains("Ctrl+b d : quitter", narrowest, StringComparison.Ordinal);
    }

    [Fact]
    public void Une_action_attendue_trop_longue_est_tronquee_en_gardant_le_contexte()
    {
        var views = new[] { View("sem:1", "cymanage", SessionState.WaitingInput, 340_000, needs: new string('x', 70)) };

        var line = Plain(Render(Info(views), "sem:1", 60)[1]);

        Assert.Contains("…", line, StringComparison.Ordinal);
        Assert.Contains("34 %", line, StringComparison.Ordinal);
        Assert.True(Cells(line) <= 59);
    }

    [Fact]
    public void Trop_d_onglets_gardent_la_courante_visible_avec_des_reperes()
    {
        var sessions = Enumerable.Range(1, 9).Select(i => Hosted(i, $"projet-numero-{i}")).ToArray();

        var line = Plain(Render(Info([], null, sessions), "sem:5", 40)[0]);

        Assert.Contains("5 proje…", line, StringComparison.Ordinal);
        Assert.True(Cells(line) <= 39);
        Assert.Contains("‹", line, StringComparison.Ordinal);
        Assert.Contains("›", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Les_noms_longs_sont_raccourcis_avant_de_cacher_des_onglets()
    {
        var sessions = new[] { Hosted(1, new string('a', 40)), Hosted(2, new string('b', 40)) };

        var line = Plain(Render(Info([], null, sessions), "sem:1", 60)[0]);

        Assert.Contains("1 ", line, StringComparison.Ordinal);
        Assert.Contains("2 ", line, StringComparison.Ordinal);
        Assert.Contains("…", line, StringComparison.Ordinal);
        Assert.True(Cells(line) <= 59);
    }

    [Fact]
    public void Les_caracteres_de_controle_d_un_nom_n_atteignent_jamais_le_terminal()
    {
        var views = new[] { View("sem:1", "evil\u001b]0;pirate\u0007\r\nname", needs: "a\u001b[2Jb") };

        var lines = Render(Info(views), "sem:1", 120);

        Assert.All(lines, l => Assert.DoesNotMatch("\u001b\\][^m]*", l));
        Assert.All(lines, l => Assert.DoesNotContain("\u001b[2J", l, StringComparison.Ordinal));
        Assert.All(lines, l => Assert.DoesNotContain("\n", l, StringComparison.Ordinal));
        Assert.All(lines, l => Assert.DoesNotContain("\r", l, StringComparison.Ordinal));
    }

    [Fact]
    public void Les_caracteres_larges_comptent_double()
    {
        Assert.Equal(4, AttachPanel.Cells("日本"));
        Assert.Equal(2, AttachPanel.Cells("e\u0301e")); // l'accent combiné ne compte pas
        Assert.Equal("日…", AttachPanel.Fit("日本語", 3));
    }
}
