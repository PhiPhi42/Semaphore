using System.Text.Json;
using Semaphore.Cli.Dashboard;
using Semaphore.Cli.Infrastructure;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;
using Spectre.Console;

namespace Semaphore.Tests.Sessions;

public class SessionNamingTests
{
    private static ClaudeName C(string? name, string? source = "user", long since = 0, bool former = false) => new(name, source, since, former);

    [Fact]
    public void Sans_nom_de_fenetre_le_nom_de_claude_est_utilise()
    {
        Assert.Equal(new NameDecision("Quorum", false), SessionNaming.Resolve(null, null, C("Quorum", since: 5), "fallback"));
        Assert.Equal(new NameDecision("fallback", false), SessionNaming.Resolve(null, null, C(null), "fallback"));
    }

    [Fact]
    public void Cas_de_reference_un_renommage_de_l_utilisateur_apres_la_pose_l_emporte_meme_si_c_est_Other()
    {
        // fenêtre posée avec @sem-name=Quorum (date inconnue), puis l'utilisateur renomme : Claude dit « Other » avec un historique
        var d = SessionNaming.Resolve("Quorum", null, C("Other", "user", since: 1_795_722_052_478, former: true), "x");

        Assert.Equal(new NameDecision("Other", true), d);
    }

    [Fact]
    public void Un_Other_par_defaut_sans_historique_laisse_le_nom_voulu_par_sem()
    {
        var d = SessionNaming.Resolve("Test sem", 1000, C("Other", "user", since: 2000), "x");

        Assert.Equal(new NameDecision("Test sem", false), d);
    }

    [Fact]
    public void Un_renommage_posterieur_a_la_pose_l_emporte_un_plus_ancien_non()
    {
        Assert.Equal(new NameDecision("Autre", true), SessionNaming.Resolve("Test", 1000, C("Autre", since: 2000), "x"));
        Assert.Equal(new NameDecision("Test", false), SessionNaming.Resolve("Test", 3000, C("Autre", since: 2000), "x"));
    }

    [Theory]
    [InlineData("derived")]
    [InlineData("auto")]
    public void Un_nom_automatique_ne_remplace_jamais_le_nom_voulu(string source) =>
        Assert.Equal("Test", SessionNaming.Resolve("Test", 1000, C("projects-16", source, since: 5000), "x").Name);

    [Fact]
    public void La_source_la_plus_recente_est_retenue_entre_fichier_de_session_et_etat_du_demon()
    {
        var file = C("Ancien", since: 1000);
        var job = C("Nouveau", "user");

        Assert.Equal("Nouveau", SessionNaming.MostRecent(file, job, jobUpdatedMs: 2000).Name);
        Assert.Equal("Ancien", SessionNaming.MostRecent(file, job, jobUpdatedMs: 500).Name);
        Assert.Equal("Ancien", SessionNaming.MostRecent(file, null, 2000).Name);
        Assert.Equal("Same", SessionNaming.MostRecent(C("Same", since: 1), C("Same"), 9).Name);
    }
}

public class CatalogNamesTests : IDisposable
{
    private const string Claude = "/usr/local/bin/claude";
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";

    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTmux _tmux = new();

    public void Dispose() => _dir.Dispose();

    private SessionCatalog Catalog()
    {
        var options = new SemOptions { AgentsCacheTtl = TimeSpan.Zero };
        var cache = new TranscriptCache();
        return new SessionCatalog(new SessionFileReader(_dir.Claude), new AgentsClient(new FakeRunner(), _time, options, () => Claude),
            new TmuxSessionBackend(_tmux), new FakeProcessTable(new() { [1] = 0, [10] = 1, [123] = 10 }), new TranscriptLocator(_dir.Claude), cache,
            new SubagentReader(cache, _time), options, new JobStateReader(_dir.Claude));
    }

    private void File(object extra) =>
        _dir.Write(".claude/sessions/123.json", JsonSerializer.Serialize(extra));

    [Fact]
    public void Le_renommage_de_claude_l_emporte_sur_le_nom_de_fenetre_et_la_vue_le_signale()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 7, "Quorum-2", "%7", 10, "claude", SemName: "Quorum"));
        File(new
        {
            pid = 123, sessionId = S1, cwd = "/p", name = "Other", nameSource = "user", nameSince = 1_795_722_052_478L,
            formerNames = new[] { new { name = "Quorum", until = 1_795_722_052_478L } }
        });

        var view = Assert.Single(Catalog().Load());

        Assert.Equal("Other", view.Name);
        Assert.True(view.NameFromClaude);
        Assert.Equal("Quorum", view.WindowSemName);
    }

    [Fact]
    public void Une_session_neuve_nommee_par_sem_garde_son_nom_tant_que_claude_dit_Other()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 7, "Test", "%7", 10, "claude", SemName: "Test sem", SemNameSince: 1000));
        File(new { pid = 123, sessionId = S1, cwd = "/p", name = "Other", nameSource = "user", nameSince = 2000L });

        var view = Assert.Single(Catalog().Load());

        Assert.Equal("Test sem", view.Name);
        Assert.False(view.NameFromClaude);
    }

    [Fact]
    public void Le_nom_de_l_etat_du_demon_est_utilise_quand_il_est_plus_recent_que_le_fichier_de_session()
    {
        File(new { pid = 123, sessionId = S1, cwd = "/p", name = "Ancien", nameSource = "user", nameSince = 1000L, jobId = "j1" });
        _dir.Write(".claude/jobs/j1/state.json", """{"name":"Maisonnee","nameSource":"user","state":"done"}""");

        var view = Assert.Single(Catalog().Load());

        Assert.Equal("Maisonnee", view.Name); // state.json (écrit après nameSince) est la source la plus récente
    }

    [Fact]
    public void Le_fichier_de_session_lit_nameSince_et_formerNames()
    {
        File(new { pid = 123, sessionId = S1, name = "X", nameSince = 42L, formerNames = new[] { new { name = "Y" } } });

        var file = Assert.Single(new SessionFileReader(_dir.Claude).ReadAll());

        Assert.Equal(42, file.NameSince);
        Assert.True(file.HasFormerNames);
    }
}

public class SyncSessionNamesTests
{
    private const string Claude = "/usr/local/bin/claude";
    private readonly FakeTmux _tmux = new();

    private SessionActions Actions() => new(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, () => Claude, nowMs: () => 123_456);

    [Fact]
    public void Quand_claude_l_emporte_la_fenetre_est_mise_a_jour_puis_renommee()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 7, "Quorum-2", "%7", 10, "claude", SemName: "Quorum"));
        var view = Views.Session("aaaaaaaa-0000-0000-0000-000000000001", name: "Other", tmuxTarget: "sem:7", paneId: "%7")
            with { NameFromClaude = true, WindowSemName = "Quorum" };

        var updated = Actions().SyncSessionNames([view]);

        Assert.Equal(1, updated);
        Assert.Contains(("sem:7", "@sem-name", "Other"), _tmux.WindowOptions);
        Assert.Contains(("sem:7", "@sem-name-since", "123456"), _tmux.WindowOptions);
        Assert.Equal(["sem:7"], _tmux.Renamed.Select(r => r.Target)); // renommage de la fenêtre (le faux tmux garde l'ancien @sem-name)
        Assert.Empty(_tmux.Killed);
    }

    [Fact]
    public void Rien_si_le_nom_est_deja_a_jour_si_claude_ne_l_emporte_pas_ou_hors_de_la_session_sem()
    {
        var upToDate = Views.Session("aaaaaaaa-0000-0000-0000-000000000001", name: "Other", tmuxTarget: "sem:7") with { NameFromClaude = true, WindowSemName = "Other" };
        var notClaude = Views.Session("aaaaaaaa-0000-0000-0000-000000000002", name: "X", tmuxTarget: "sem:8") with { NameFromClaude = false, WindowSemName = "Y" };
        var elsewhere = Views.Session("aaaaaaaa-0000-0000-0000-000000000003", name: "Z", tmuxTarget: "perso:1") with { NameFromClaude = true, WindowSemName = "W" };

        Assert.Equal(0, Actions().SyncSessionNames([upToDate, notClaude, elsewhere]));
        Assert.Empty(_tmux.WindowOptions);
        Assert.Empty(_tmux.Renamed);
    }

    [Fact]
    public void Une_fenetre_creee_avec_un_nom_memorise_la_date_de_pose()
    {
        var dir = Path.Combine(Path.GetTempPath(), "semtests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "semaphore"));
        try
        {
            var actions = new SessionActions(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem", ProjectsRoot = dir }, () => Claude, nowMs: () => 777);

            actions.CreateSession(new NewSessionRequest { Project = "semaphore", Name = "Test" });

            Assert.Contains(("sem:9", "@sem-name-since", "777"), _tmux.WindowOptions);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class NoDuplicateAttachTests
{
    private const string Claude = "/usr/local/bin/claude";
    private readonly FakeTmux _tmux = new();

    private SessionView Bg() =>
        Views.Session("11111111-aaaa-bbbb-cccc-000000000001", name: "Quorum", cwd: Path.GetTempPath(), kind: "bg", alive: true)
            with { JobId = "2544393f", State = SessionState.Idle };

    [Fact]
    public void Une_fenetre_apparue_entre_la_recherche_et_la_creation_est_reutilisee_au_lieu_d_en_creer_une_seconde()
    {
        // 1re lecture : rien ; la fenêtre apparaît (créée par un autre processus sem) avant la création : le garde-fou la voit
        _tmux.OnListPanes = n =>
        {
            if (n == 2 && _tmux.Panes.Count == 0)
                _tmux.Panes.Add(new TmuxPane("sem", 4, "Quorum", "%4", 99, "claude.exe", StartCommand: "/usr/local/bin/claude attach 2544393f"));
        };

        var target = new SessionActions(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, () => Claude).EnsureWindow(Bg());

        Assert.Equal("sem:4", target);
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public void Plusieurs_appels_successifs_ne_creent_qu_une_seule_fenetre_d_attache()
    {
        var actions = new SessionActions(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, () => Claude);
        _tmux.NextTarget = "sem:4";

        var first = actions.EnsureWindow(Bg());
        _tmux.Panes.Add(new TmuxPane("sem", 4, "Quorum", "%4", 99, "claude.exe", StartCommand: "/usr/local/bin/claude attach 2544393f", SemAttach: "2544393f"));
        var second = actions.EnsureWindow(Bg());
        var third = actions.EnsureWindow(Bg() with { Name = "Other" }); // même après un renommage de la session

        Assert.Equal(["sem:4", "sem:4", "sem:4"], [first, second, third]);
        Assert.Single(_tmux.Created);
    }

    [Fact]
    public void Un_panneau_mort_est_relance_quel_que_soit_le_nom_actuel_de_la_session()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 2, "Quorum", "%2", 99, "claude.exe", Dead: true, SemName: "Quorum", SemAttach: "2544393f"));

        var target = new SessionActions(new TmuxSessionBackend(_tmux), new SemOptions { TmuxSession = "sem" }, () => Claude).EnsureWindow(Bg() with { Name = "Other" });

        Assert.Equal("sem:2", target);
        Assert.Equal(["%2"], _tmux.Respawned);
        Assert.Empty(_tmux.Created);
    }

    [Fact]
    public async Task Le_verrou_serialise_la_recherche_et_la_creation_entre_processus()
    {
        var dir = Path.Combine(Path.GetTempPath(), "semlock-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = new WindowLock(dir).Acquire(TimeSpan.FromSeconds(1));
            var second = Task.Run(() => new WindowLock(dir).Acquire(TimeSpan.FromSeconds(5)));

            await Task.Delay(300);
            Assert.False(second.IsCompleted); // attend tant que le premier détient le verrou

            first.Dispose();
            (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}

public class HelpAndMouseTests
{
    private static string Plain(string markup) => Markup.Remove(markup);

    [Fact]
    public void L_aide_est_explicite_groupee_par_theme_et_alignee()
    {
        var lines = DashboardRenderer.HelpLines(140, 40, inner: true, showAll: false, hidden: 3, returnShortcut: "Ctrl+b 0").Select(Plain).ToList();

        Assert.Equal(4, lines.Count);
        Assert.StartsWith("Naviguer  ", lines[0]);
        Assert.Contains("↑↓ choisir une session", lines[0]);
        Assert.Contains("⏎ ouvrir la session", lines[0]);
        Assert.Contains("c compacter (/compact)", lines[1]);
        Assert.Contains("x vider (/clear)", lines[1]);
        Assert.Contains("h sessions vides (+3)", lines[2]);
        Assert.Contains("d densité aérée/compacte", lines[2]);
        Assert.StartsWith("tmux      ", lines[3]);
        Assert.Contains("Ctrl+b 0 revenir ici", lines[3]);
        Assert.Contains("Ctrl+b n/p session suivante/précédente", lines[3]);
        Assert.Contains("q quitter sans rien arrêter", lines[3]);
        Assert.Contains("Q fermer le tableau de bord", lines[3]);
    }

    [Fact]
    public void A_80_colonnes_un_groupe_passe_a_la_ligne_sans_couper_une_paire_touche_libelle()
    {
        var lines = DashboardRenderer.HelpLines(80, 24, inner: true, showAll: false, hidden: 0, returnShortcut: "Ctrl+b 0").Select(Plain).ToList();

        Assert.All(lines, l => Assert.True(l.Length <= 79, $"ligne trop large ({l.Length}) : {l}"));
        Assert.True(lines.Count > 4);
        var text = string.Join('\n', lines);
        foreach (var pair in new[] { "↑↓ choisir une session", "⏎ ouvrir la session", "s envoyer un message", "c compacter (/compact)", "f fermer la session",
                                      "Ctrl+b n/p session suivante/précédente", "Q fermer le tableau de bord" })
            Assert.Contains(pair, text); // chaque paire est entière, sur une seule ligne
        Assert.All(lines.Skip(1).Where(l => l.StartsWith(' ')), l => Assert.StartsWith(new string(' ', 10), l)); // suites alignées
    }

    [Fact]
    public void Sous_20_lignes_l_aide_se_reduit_a_une_ligne_aide()
    {
        var lines = DashboardRenderer.HelpLines(100, 19, inner: true, showAll: false, hidden: 0, returnShortcut: "Ctrl+b 0").Select(Plain).ToList();

        var single = Assert.Single(lines);
        Assert.StartsWith("? aide", single);
        Assert.Equal(20, DashboardRenderer.CollapsedHelpBelowHeight);
        Assert.True(DashboardRenderer.HelpLines(100, 20, true, false, 0, "Ctrl+b 0").Count > 1);
    }

    [Fact]
    public void Hors_fenetre_0_l_aide_ne_parle_pas_de_tmux()
    {
        var text = string.Join('\n', DashboardRenderer.HelpLines(140, 40, inner: false, showAll: true, hidden: 0, returnShortcut: "Ctrl+b 0").Select(Plain));

        Assert.DoesNotContain("tmux", text);
        Assert.Contains("q quitter le tableau de bord", text);
        Assert.Contains("h masquer les sessions vides", text);
    }

    [Fact]
    public void La_souris_est_activee_pour_la_session_sem_seulement()
    {
        var runner = new FakeRunner();

        new Tmux(runner, () => null, () => "/usr/local/bin/tmux").ConfigureStatus("sem", "Ctrl+b 0 → tableau de bord");

        var args = runner.Calls.Last().Args;
        Assert.Equal(["set-option", "-t", "=sem:", "mouse", "on"], args.Skip(args.ToList().IndexOf("mouse") - 3).Take(5));
        Assert.DoesNotContain("-g", args);
    }

    [Fact]
    public void ParsePanes_lit_la_date_de_pose_du_nom()
    {
        var pane = Assert.Single(Tmux.ParsePanes("sem\t1\t51\t%1\t0\tclaude\tQuorum\t\t\t0\tclaude\t\t1795722052478\tQuorum\n"));

        Assert.Equal(1_795_722_052_478, pane.SemNameSince);
        Assert.Equal("Quorum", pane.SemName);
        Assert.Equal("Quorum", pane.WindowName);
    }

    [UnixFact] // dossiers système Unix (/usr/bin…) et séparateur « : »
    public void Le_PATH_du_tableau_de_bord_est_reduit_a_l_essentiel()
    {
        var command = DashboardCommandLine.Build()!;

        Assert.Equal("env", command[0]);
        Assert.StartsWith("PATH=", command[1]);
        Assert.Equal(["dashboard", "--inner"], command.TakeLast(2));
        var path = DashboardCommandLine.MinimalPath("/usr/local/bin/sem").Split(':');
        Assert.Equal(path.Length, path.Distinct().Count());
        Assert.All(path, d => Assert.True(Directory.Exists(d)));
        Assert.Contains("/usr/bin", path);
        Assert.True(path.Length <= 10);
    }
}
