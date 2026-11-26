using System.Text.Json;
using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;
using static Semaphore.Tests.Support.Jsonl;

namespace Semaphore.Tests.Sessions;

public class ContextWindowTests
{
    [Theory]
    [InlineData("claude-opus-5-5")]
    [InlineData("claude-sonnet-5-5")]
    [InlineData("claude-haiku-5-5")]
    [InlineData("claude-fable-5")]
    [InlineData("claude-haiku-5-5-20260101")]
    public void La_famille_5_a_un_million_de_tokens_par_defaut(string model) =>
        Assert.Equal(1_000_000, new SemOptions().ContextMaxFor(model, 10));

    [Theory]
    [InlineData("claude-opus-4-7")]
    [InlineData("claude-sonnet-4-5")]
    [InlineData("claude-opus-50")]
    public void Les_modeles_plus_anciens_restent_a_200k(string model) =>
        Assert.Equal(200_000, new SemOptions().ContextMaxFor(model, 10));

    [Fact]
    public void Le_motif_est_configurable_et_un_motif_invalide_est_ignore()
    {
        Assert.Equal(1_000_000, new SemOptions { ExtendedContextModelPattern = "^claude-opus-4" }.ContextMaxFor("claude-opus-4-7", 10));
        Assert.Equal(200_000, new SemOptions { ExtendedContextModelPattern = "(" }.ContextMaxFor("claude-opus-5-5", 10));
    }
}

public class TrustCheckerTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private TrustChecker Checker(string? json)
    {
        if (json != null) _dir.Write(".claude.json", json);
        return new TrustChecker(_dir.Claude);
    }

    [Fact]
    public void Dossier_approuve_directement_ou_par_un_parent()
    {
        var projets = _dir.Combine("p", "projets");
        var autre = _dir.Combine("p", "autre");
        var ailleurs = _dir.Combine("ailleurs");
        var checker = Checker(Projects((projets, true), (autre, false)));

        Assert.True(checker.IsTrusted(projets));
        Assert.True(checker.IsTrusted(Path.Combine(projets, "quorum", "sous-dossier")));
        Assert.False(checker.IsTrusted(autre));
        Assert.False(checker.IsTrusted(ailleurs));
        Assert.Null(checker.WarningFor(projets));
        Assert.Equal(TrustChecker.Warning, checker.WarningFor(ailleurs));
    }

    private static string Projects(params (string Path, bool Trusted)[] entries) =>
        JsonSerializer.Serialize(new { projects = entries.ToDictionary(e => e.Path, e => new { hasTrustDialogAccepted = e.Trusted }) });

    [Fact]
    public void Chemins_Windows_cle_avec_barres_obliques_et_lecteur_en_minuscule()
    {
        using var doc = JsonDocument.Parse("""{"projects":{"c:/Dev/Projets":{"hasTrustDialogAccepted":true}}}""");
        var projects = doc.RootElement.GetProperty("projects");

        Assert.True(TrustChecker.TryGetProject(projects, @"C:\dev\projets", windowsPaths: true, out var found));
        Assert.True(found.GetProperty("hasTrustDialogAccepted").GetBoolean());
        Assert.False(TrustChecker.TryGetProject(projects, @"C:\dev\autre", windowsPaths: true, out _));
        // Hors Windows : comparaison exacte (la casse et le séparateur comptent).
        Assert.False(TrustChecker.TryGetProject(projects, @"C:\dev\projets", windowsPaths: false, out _));
        Assert.True(TrustChecker.TryGetProject(projects, "c:/Dev/Projets", windowsPaths: false, out _));
    }

    [Fact]
    public void La_cle_peut_etre_ecrite_avec_des_barres_obliques()
    {
        var projets = _dir.Combine("p", "projets");
        var checker = Checker(Projects((projets.Replace('\\', '/'), true)));

        Assert.True(checker.IsTrusted(projets));
        Assert.True(checker.IsTrusted(Path.Combine(projets, "quorum")));
    }

    [Fact]
    public void Fichier_absent_donne_non_approuve_et_fichier_illisible_ne_conclut_pas()
    {
        Assert.False(Checker(null).IsTrusted("/p"));

        var broken = Checker("{pas du json");
        Assert.Null(broken.IsTrusted("/p"));
        Assert.Null(broken.WarningFor("/p")); // pas d'avertissement si on ne peut pas conclure
    }
}

public class WindowNameTests : IDisposable
{
    private const string Claude = "/usr/local/bin/claude";
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";

    private readonly TempDir _dir = new();
    private readonly FakeTmux _tmux = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Le_nom_voulu_est_memorise_dans_la_fenetre_tmux()
    {
        Directory.CreateDirectory(_dir.Combine("Projects", "semaphore"));
        _tmux.NextTarget = "sem:4";
        var actions = new SessionActions(new TmuxSessionBackend(_tmux), new SemOptions { ProjectsRoot = _dir.Combine("Projects") }, () => Claude);

        actions.CreateSession(new NewSessionRequest { Project = "semaphore", Name = "Test sem" });

        Assert.Contains(("sem:4", "@sem-name", "Test sem"), _tmux.WindowOptions);
    }

    [Fact]
    public void Sans_nom_aucune_option_n_est_posee()
    {
        Directory.CreateDirectory(_dir.Combine("Projects", "semaphore"));
        var actions = new SessionActions(new TmuxSessionBackend(_tmux), new SemOptions { ProjectsRoot = _dir.Combine("Projects") }, () => Claude);

        actions.CreateSession(new NewSessionRequest { Project = "semaphore" });

        Assert.Empty(_tmux.WindowOptions);
    }

    [Fact]
    public void Le_nom_de_la_fenetre_prime_sur_celui_enregistre_par_claude()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
        _dir.Write(".claude/sessions/10.json", JsonSerializer.Serialize(new { pid = 10, sessionId = S1, cwd = "/p/proj", name = "Other" }));
        _tmux.Panes.Add(new TmuxPane("sem", 0, "semaphore", "%1", 10, "claude", false, "Test sem"));
        var options = new SemOptions();
        var cache = new TranscriptCache();
        var catalog = new SessionCatalog(
            new SessionFileReader(_dir.Claude),
            new AgentsClient(new FakeRunner(), time, options, () => Claude),
            new TmuxSessionBackend(_tmux), new FakeProcessTable(new() { [1] = 0, [10] = 1 }), new TranscriptLocator(_dir.Claude), cache,
            new SubagentReader(cache, time), options);

        var view = Assert.Single(catalog.Load());

        Assert.Equal("Test sem", view.Name);
        Assert.Equal(S1, catalog.Find("test sem").SessionId); // la résolution utilise aussi ce nom
    }

    [Fact]
    public void ParsePanes_lit_le_nom_sem()
    {
        var pane = Assert.Single(Tmux.ParsePanes("sem\t0\t100\t%1\t0\tclaude\tTest sem\tsemaphore\n"));

        Assert.Equal("Test sem", pane.SemName);
        Assert.Equal("semaphore", pane.WindowName);
        Assert.Null(Assert.Single(Tmux.ParsePanes("sem\t0\t100\t%1\t0\tclaude\t\tsemaphore\n")).SemName);
    }

    [Fact]
    public void SetWindowOption_appelle_set_option_sur_la_fenetre()
    {
        var runner = new FakeRunner();

        new Tmux(runner, () => null, () => "/usr/local/bin/tmux").SetWindowOption("sem:1", "@sem-name", "Mon\u001b nom");

        Assert.Equal(["set-option", "-w", "-t", "sem:1", "@sem-name", "Mon  nom"], runner.Calls.Single().Args);
    }
}

public class SessionFilterTests
{
    [Fact]
    public void Seules_les_sessions_hors_tmux_inactives_et_sans_token_sont_masquees()
    {
        var vide = Views.Session("aaaaaaaa-0000-0000-0000-000000000001") with { State = SessionState.Idle };
        var enTmux = Views.Session("aaaaaaaa-0000-0000-0000-000000000002", tmuxTarget: "sem:1") with { State = SessionState.Idle };
        var avecTokens = Views.Session("aaaaaaaa-0000-0000-0000-000000000003") with { State = SessionState.Idle, Tokens = new Semaphore.Core.TokenCounts(1, 2, 0, 0) };
        var enCours = Views.Session("aaaaaaaa-0000-0000-0000-000000000004") with { State = SessionState.Running };
        var attend = Views.Session("aaaaaaaa-0000-0000-0000-000000000005") with { State = SessionState.WaitingInput };
        var all = new[] { vide, enTmux, avecTokens, enCours, attend };

        Assert.Equal([enTmux, avecTokens, enCours, attend], SessionFilter.Visible(all, showAll: false));
        Assert.Equal(all, SessionFilter.Visible(all, showAll: true));
    }
}

public class SessionTableLayoutTests
{
    [Fact]
    public void A_80_colonnes_les_colonnes_facultatives_tiennent_sur_une_ligne()
    {
        var l = SessionTable.ComputeLayout(80);

        Assert.True(l.Tokens && l.Place && l.Agents);
        Assert.True(l.QuestionWidth >= 14);
        // somme des colonnes (+1 d'espacement chacune) <= largeur - 1
        var total = (l.NameWidth + 1) + 11 + 11 + 9 + 6 + 6 + (l.QuestionWidth + 1);
        Assert.True(total <= 79, $"total {total}");
    }

    [Fact]
    public void Sur_un_terminal_tres_etroit_les_colonnes_facultatives_disparaissent_dans_l_ordre()
    {
        var l = SessionTable.ComputeLayout(60);

        Assert.Equal(0, l.QuestionWidth);
        Assert.False(l.Agents && !l.Place);
        var minimal = SessionTable.ComputeLayout(45);
        Assert.False(minimal.Tokens || minimal.Place || minimal.Agents);
    }

    [Fact]
    public void L_id_n_apparait_que_sur_demande_et_si_la_place_le_permet()
    {
        Assert.False(SessionTable.ComputeLayout(120).Id);
        Assert.True(SessionTable.ComputeLayout(120, showId: true).Id);
    }

    [Theory]
    [InlineData(20, 0, 5, 0, 0)]    // tient en entier
    [InlineData(20, 7, 5, 0, 3)]    // la sélection sort par le bas : le haut avance
    [InlineData(20, 2, 5, 8, 2)]    // la sélection sort par le haut
    [InlineData(20, 19, 5, 0, 15)]  // fin de liste
    [InlineData(20, 10, 5, 8, 8)]   // sélection déjà visible : pas de saut
    [InlineData(3, 2, 5, 0, 0)]
    public void Le_defilement_suit_la_selection(int count, int selected, int rows, int top, int expected) =>
        Assert.Equal(expected, SessionTable.ScrollTop(count, selected, rows, top));

    [Theory]
    [InlineData(950, "950")]
    [InlineData(9_500, "9,5k")]
    [InlineData(143_600, "143k")]
    [InlineData(1_400_000, "1,4M")]
    [InlineData(18_000_000, "18M")]
    public void Tokens_compacts(long n, string expected) => Assert.Equal(expected, Fmt.TokensShort(n));
}
