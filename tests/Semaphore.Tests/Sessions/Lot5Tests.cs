using System.Text.Json;
using Semaphore.Cli.Dashboard;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Sessions;

public class WindowNameTests5
{
    [Theory]
    [InlineData("Maisonnée", "Maisonnée")]
    [InlineData("Test: sem.v2", "Test- sem-v2")]
    [InlineData("  a   b  ", "a b")]
    [InlineData("x\u001b]0;titre\u0007y", "x ]0;titre y")]
    [InlineData("", "session")]
    [InlineData(null, "session")]
    public void Nom_de_fenetre_nettoye_pour_tmux(string? name, string expected) => Assert.Equal(expected, Slug.WindowName(name));

    [Fact]
    public void Nom_trop_long_est_coupe()
    {
        var name = Slug.WindowName(new string('a', 100));

        Assert.Equal(40, name.Length);
    }
}

public class WindowRenameTests : IDisposable
{
    private const string Claude = "/usr/local/bin/claude";
    private readonly TempDir _dir = new();
    private readonly FakeTmux _tmux = new();

    public void Dispose() => _dir.Dispose();

    private SessionActions Actions(IProcessTable? processes = null)
    {
        Directory.CreateDirectory(_dir.Combine("Projects", "semaphore"));
        return new SessionActions(_tmux, new SemOptions { TmuxSession = "sem", ProjectsRoot = _dir.Combine("Projects") }, () => Claude, processes);
    }

    private static TmuxPane P(int index, string window, string? semName, string session = "sem") =>
        new(session, index, window, "%" + index, 100 + index, "claude.exe", SemName: semName);

    [Fact]
    public void La_fenetre_porte_le_nom_de_la_session_nettoye_et_dedoublonne()
    {
        _tmux.Panes.Add(P(0, "Test- sem", null));

        Actions().CreateSession(new NewSessionRequest { Project = "semaphore", Name = "Test: sem" });

        Assert.Equal("Test- sem-2", _tmux.Created.Single().Name);
        Assert.Contains(("sem:9", "@sem-name", "Test: sem"), _tmux.WindowOptions);
    }

    [Fact]
    public void Sans_nom_la_fenetre_garde_le_slug_du_dossier()
    {
        Actions().CreateSession(new NewSessionRequest { Project = "semaphore" });

        Assert.Equal("semaphore", _tmux.Created.Single().Name);
    }

    [Fact]
    public void Renommage_des_fenetres_dont_le_nom_ne_correspond_pas_sans_jamais_rien_fermer()
    {
        _tmux.Panes.Add(P(0, "projects-3", "Game"));
        _tmux.Panes.Add(P(1, "quorum-mvp", "Quorum"));
        _tmux.Panes.Add(P(2, "Game-2", "Game"));        // déjà bon (variante dédoublonnée)
        _tmux.Panes.Add(P(3, "zsh", null));              // sans @sem-name : intacte
        _tmux.Panes.Add(P(4, "projects-9", "Game"));     // « Game » et « Game-2 » pris -> « Game-3 »
        _tmux.Panes.Add(P(0, "perso-win", "Autre", session: "perso")); // autre session tmux : ignorée

        var renamed = Actions().SyncWindowNames();

        Assert.Equal(3, renamed);
        Assert.Equal([("sem:0", "Game"), ("sem:1", "Quorum"), ("sem:4", "Game-3")], _tmux.Renamed);
        Assert.Empty(_tmux.Killed);
    }

    [Fact]
    public void Un_renommage_deja_a_jour_ne_fait_rien()
    {
        _tmux.Panes.Add(P(0, "Game", "Game"));

        Assert.Equal(0, Actions().SyncWindowNames());
        Assert.Empty(_tmux.Renamed);
    }

    [Fact]
    public void Avant_une_bascule_renommage_puis_barre_d_etat_puis_bascule()
    {
        _tmux.Panes.Add(P(1, "projects-3", "Game"));

        Actions().GoToWindow("sem:1");

        Assert.Equal(["rename:sem:1=Game", "status:Ctrl+b d → retour à sem", "go:sem:1"], _tmux.Operations);
    }

    [Theory]
    [InlineData(false, null, "Ctrl+b d → retour à sem")]
    [InlineData(true, "sem", "Ctrl+b l → retour à sem")]
    [InlineData(true, "autre", "Ctrl+b L → retour à sem")]
    public void Le_raccourci_de_retour_depend_du_contexte(bool inside, string? current, string expected)
    {
        _tmux.InsideTmux = inside;
        _tmux.CurrentSessionName = current;

        Actions().GoToWindow("sem:2");

        Assert.Equal([("sem", expected)], _tmux.StatusConfigs);
    }

    [Fact]
    public void La_barre_d_etat_n_est_pas_modifiee_pour_une_fenetre_d_une_autre_session()
    {
        Actions().GoToWindow("perso:2");

        Assert.Empty(_tmux.StatusConfigs);
        Assert.Equal(["perso:2"], _tmux.GoTargets);
    }
}

public class TmuxStatusTests
{
    private const string Bin = "/usr/local/bin/tmux";
    private readonly FakeRunner _runner = new();

    private Tmux NewTmux() => new(_runner, () => null, () => Bin);

    [Fact]
    public void ConfigureStatus_regle_les_options_de_la_session_seulement_sans_g()
    {
        _runner.Handler = c => c.Args[0] == "list-windows" ? new ProcessResult(0, "sem:0\nsem:3\n", "") : new ProcessResult(0, "", "");

        NewTmux().ConfigureStatus("sem", "Ctrl+b d → retour à sem");

        Assert.Equal(["list-windows", "-t", "=sem", "-F", "#{session_name}:#{window_index}"], _runner.Calls[0].Args);
        var args = _runner.Calls[1].Args;
        Assert.DoesNotContain("-g", args);
        Assert.Equal(
            ["set-option", "-t", "=sem:", "status-style", "bg=colour235,fg=colour252", ";",
             "set-option", "-t", "=sem:", "status-left-length", "40", ";",
             "set-option", "-t", "=sem:", "status-left", " #{?#{@sem-name},#{@sem-name},#W} │ ", ";",
             "set-option", "-t", "=sem:", "status-left-style", "bold", ";",
             "set-option", "-t", "=sem:", "status-right-length", "80", ";",
             "set-option", "-t", "=sem:", "status-right", " Ctrl+b d → retour à sem ", ";",
             "set-option", "-t", "=sem:", "status-right-style", "fg=colour180", ";",
             "set-option", "-w", "-t", "=sem:0", "window-status-format", " #I #{?#{@sem-name},#{@sem-name},#W} ", ";",
             "set-option", "-w", "-t", "=sem:0", "window-status-current-format", "#[fg=colour235,bg=colour180,bold] #I #{?#{@sem-name},#{@sem-name},#W} #[default]", ";",
             "set-option", "-w", "-t", "=sem:3", "window-status-format", " #I #{?#{@sem-name},#{@sem-name},#W} ", ";",
             "set-option", "-w", "-t", "=sem:3", "window-status-current-format", "#[fg=colour235,bg=colour180,bold] #I #{?#{@sem-name},#{@sem-name},#W} #[default]"],
            args);
    }

    [Fact]
    public void ConfigureStatus_echappe_le_diese_du_raccourci()
    {
        NewTmux().ConfigureStatus("sem", "a#b");

        Assert.Contains(" a##b ", _runner.Calls.Last().Args);
    }

    [Fact]
    public void CreateWindow_regle_le_format_d_affichage_de_la_nouvelle_fenetre()
    {
        _runner.Handler = c => c.Args[0] == "has-session" ? new ProcessResult(0, "", "") : new ProcessResult(0, "sem:5", "");

        NewTmux().CreateWindow("sem", "w", "/tmp", ["claude", "--resume", "x"]);

        var format = _runner.Calls.Last().Args;
        Assert.Contains("window-status-format", format);
        Assert.Equal(["-w", "-t", "sem:5"], format.Skip(1).Take(3));
    }

    [Fact]
    public void RenameWindow_utilise_rename_window()
    {
        NewTmux().RenameWindow("sem:2", "Mon nom\u001b");

        Assert.Equal(["rename-window", "-t", "sem:2", "Mon nom "], _runner.Calls.Single().Args);
    }
}

public class LauncherTests : IDisposable
{
    private const string Claude = "/usr/local/bin/claude";
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";

    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTmux _tmux = new();
    private readonly FakeRunner _runner = new();

    public LauncherTests() => Directory.CreateDirectory(_dir.Combine("Projects", "semaphore"));

    public void Dispose() => _dir.Dispose();

    private SessionLauncher Launcher(Action<TimeSpan> sleep)
    {
        var processes = new FakeProcessTable(new() { [1] = 0, [10] = 1, [123] = 10 });
        var options = new SemOptions { TmuxSession = "sem", ProjectsRoot = _dir.Combine("Projects"), AgentsCacheTtl = TimeSpan.Zero };
        var cache = new TranscriptCache();
        var catalog = new SessionCatalog(new SessionFileReader(_dir.Claude), new AgentsClient(_runner, _time, options, () => Claude),
            _tmux, processes, new TranscriptLocator(_dir.Claude), cache, new SubagentReader(cache, _time), options);
        var actions = new SessionActions(_tmux, options, () => Claude, processes, runner: _runner, sleep: _ => { });
        return new SessionLauncher(actions, catalog, sleep);
    }

    private void Prepare()
    {
        _tmux.NextTarget = "sem:4";
        _tmux.Panes.Add(new TmuxPane("sem", 4, "Test", "%4", 10, "claude"));
    }

    [Fact]
    public void Le_nom_est_envoye_avec_rename_quand_la_session_est_prete()
    {
        Prepare();
        var sleeps = 0;
        var launcher = Launcher(_ =>
        {
            // la session devient « prête » (fichier de session) pendant la première attente
            if (sleeps++ == 0)
                _dir.Write(".claude/sessions/123.json", JsonSerializer.Serialize(new { pid = 123, sessionId = S1, cwd = "/p", name = "Other", status = "idle" }));
        });

        var result = launcher.Launch(new NewSessionRequest { Project = "semaphore", Name = "Test sem" });

        Assert.Equal("sem:4", result.Target);
        Assert.Null(result.Warning);
        Assert.Equal([("%4", "/rename Test sem")], _tmux.Sent);
    }

    [Fact]
    public void Si_la_session_n_est_jamais_prete_rien_n_est_envoye_et_un_avertissement_est_renvoye()
    {
        Prepare();
        var sleeps = 0;
        var launcher = Launcher(_ => sleeps++);

        var result = launcher.Launch(new NewSessionRequest { Project = "semaphore", Name = "Test sem" });

        Assert.Empty(_tmux.Sent);
        Assert.Contains("pas prête", result.Warning);
        Assert.Contains("/rename Test sem", result.Warning);
        Assert.Equal(40, sleeps); // 20 s au plus
    }

    [Fact]
    public void Sans_nom_il_n_y_a_ni_attente_ni_envoi()
    {
        Prepare();
        var launcher = Launcher(_ => Assert.Fail("aucune attente attendue"));

        var result = launcher.Launch(new NewSessionRequest { Project = "semaphore" });

        Assert.Null(result.Warning);
        Assert.Empty(_tmux.Sent);
    }

    [Fact]
    public void Le_resolveur_accepte_le_nom_de_fenetre_nettoye_comme_l_ancien_slug()
    {
        var views = new[]
        {
            Views.Session("aaaaaaaa-0000-0000-0000-000000000001", name: "Maisonnée", windowName: "Maisonnée"),
            Views.Session("bbbbbbbb-0000-0000-0000-000000000002", name: "Game", windowName: "projects-3")
        };

        Assert.Equal("Maisonnée", SessionResolver.Resolve(views, "maisonnée").Name);
        Assert.Equal("Game", SessionResolver.Resolve(views, "projects-3").Name);
        Assert.Equal("Game", SessionResolver.Resolve(views, "game").Name);
    }
}

public class PreferencesTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Par_defaut_la_densite_est_automatique_et_le_choix_est_memorise()
    {
        var store = new PreferencesStore(_dir.Combine("cfg"));
        Assert.Equal(DensityMode.Auto, store.Load().Density);

        store.Save(new UserPreferences(DensityMode.Compact));

        Assert.Equal(DensityMode.Compact, new PreferencesStore(_dir.Combine("cfg")).Load().Density);
    }

    [Fact]
    public void Fichier_corrompu_ou_valeur_inconnue_donnent_les_valeurs_par_defaut()
    {
        _dir.Write("cfg/prefs.json", "{pas du json");
        Assert.Equal(DensityMode.Auto, new PreferencesStore(_dir.Combine("cfg")).Load().Density);

        _dir.Write("cfg/prefs.json", """{"density":"enorme"}""");
        Assert.Equal(DensityMode.Auto, new PreferencesStore(_dir.Combine("cfg")).Load().Density);
    }
}

public class DashboardRenderTests
{
    private static SessionView S(int i, SessionState state = SessionState.Idle, string? needs = null) =>
        Views.Session($"{i:D8}-0000-0000-0000-000000000000", name: $"Sess {i}", tmuxTarget: i % 2 == 0 ? $"sem:{i}" : null) with
        {
            State = state,
            Needs = needs,
            LastQuestion = "Une question assez longue pour vérifier la troncature dans le tableau",
            Tokens = new TokenCounts(1, 2, 3, 4000),
            ContextTokens = 50_000,
            ContextMax = 200_000
        };

    private static DashboardView View(int count, int finished = 0, string? selected = null, DensityMode density = DensityMode.Auto, string? needs = null)
    {
        var sessions = Enumerable.Range(1, count)
            .Select(i => S(i, i > count - finished ? SessionState.Finished : i == 1 && needs != null ? SessionState.WaitingInput : SessionState.Idle, i == 1 ? needs : null))
            .ToList();
        return new DashboardView(sessions, null, selected ?? sessions[0].Id, null, null, true, density, "Ctrl+b d", new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
    }

    private static string[] Render(DashboardRenderer renderer, DashboardView view, int width, int height)
    {
        var writer = new StringWriter();
        var console = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings
        {
            Ansi = Spectre.Console.AnsiSupport.No,
            ColorSystem = Spectre.Console.ColorSystemSupport.NoColors,
            Out = new Spectre.Console.AnsiConsoleOutput(writer),
            Interactive = Spectre.Console.InteractionSupport.No
        });
        console.Profile.Width = width;
        console.Profile.Height = height;
        console.Write(renderer.Render(view, width, height));
        return writer.ToString().TrimEnd('\n').Split('\n');
    }

    [Theory]
    [InlineData(140, 40, 8, 2)]
    [InlineData(100, 30, 6, 0)]
    [InlineData(80, 24, 8, 2)]
    [InlineData(80, 24, 40, 0)]
    [InlineData(140, 24, 15, 3)]
    [InlineData(140, 14, 30, 0)]
    public void Le_rendu_ne_depasse_jamais_la_hauteur_du_terminal(int width, int height, int count, int finished)
    {
        var lines = Render(new DashboardRenderer(), View(count, finished), width, height);

        Assert.True(lines.Length <= height - 1, $"{lines.Length} lignes pour {height}");
        Assert.All(lines, l => Assert.True(l.Length <= width, $"ligne trop large ({l.Length}) : {l}"));
    }

    [Fact]
    public void Automatique_choisit_aere_quand_tout_tient_et_compact_sinon()
    {
        var roomy = new DashboardRenderer();
        Render(roomy, View(6), 140, 40);
        Assert.True(roomy.LastRoomy);

        var tooMany = new DashboardRenderer();
        Render(tooMany, View(30), 140, 40);
        Assert.False(tooMany.LastRoomy);

        var narrow = new DashboardRenderer();
        Render(narrow, View(3), 80, 40);
        Assert.False(narrow.LastRoomy); // trop étroit pour le mode aéré
    }

    [Fact]
    public void La_densite_forcee_prime_sur_l_automatique()
    {
        var compact = new DashboardRenderer();
        Render(compact, View(3, density: DensityMode.Compact), 140, 40);
        Assert.False(compact.LastRoomy);

        var roomy = new DashboardRenderer();
        Render(roomy, View(30, density: DensityMode.Roomy), 140, 40);
        Assert.True(roomy.LastRoomy);
    }

    [Fact]
    public void Le_mode_aere_a_des_sections_et_une_ligne_vide_entre_les_sessions()
    {
        var lines = Render(new DashboardRenderer(), View(4, finished: 1), 140, 40);
        var text = string.Join('\n', lines);

        Assert.Contains("Sessions actives (3)", text);
        Assert.Contains("Terminées (1)", text);
        Assert.Contains("Sémaphore ", text);
        Assert.Contains("retour : Ctrl+b d", text);
        var first = Array.FindIndex(lines, l => l.Contains("Sess 1"));
        Assert.True(string.IsNullOrWhiteSpace(lines[first + 1]));
        Assert.Contains("Sess 2", lines[first + 2]);
    }

    [Fact]
    public void La_demande_en_attente_est_dans_un_panneau_sous_le_tableau()
    {
        var lines = Render(new DashboardRenderer(), View(3, needs: "Créer le projet Pages"), 140, 40);
        var text = string.Join('\n', lines);

        Assert.Contains("Demande en attente", text);
        Assert.Contains("attend : Créer le projet Pages", text);
    }

    [Fact]
    public void Le_defilement_suit_la_selection_dans_les_deux_modes()
    {
        foreach (var (w, h) in new[] { (140, 20), (80, 12) })
        {
            var renderer = new DashboardRenderer();
            var all = View(30);
            var last = all.All[^1].Id;

            var lines = Render(renderer, all with { SelectedId = last }, w, h);

            Assert.Contains(lines, l => l.Contains("Sess 30"));
            Assert.True(lines.Length <= h - 1);
        }
    }

    [Fact]
    public void Le_pied_de_page_aere_regroupe_les_touches_et_passe_sur_plusieurs_lignes_si_etroit()
    {
        var wide = DashboardRenderer.FooterKeyLines(140, "Ctrl+b d");
        Assert.Equal(2, wide.Count); // touches + rappel du retour
        Assert.Contains("Naviguer", wide[0]);
        Assert.Contains("Ctrl+b d", wide[1]);

        Assert.True(DashboardRenderer.FooterKeyLines(60, "Ctrl+b d").Count > 2);
    }
}
