using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Terminal;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Terminal;

public class TmuxTests
{
    private const string Bin = "/opt/homebrew/bin/tmux";
    private const string Format = "#{session_name}:#{window_index}";

    private readonly FakeRunner _runner = new();

    private Tmux NewTmux(bool insideTmux = false, string? binary = Bin) =>
        new(_runner, () => insideTmux ? "/tmp/tmux-501/default,123,0" : null, () => binary);

    // ---- disponibilité -------------------------------------------------------------------------------------------

    [Fact]
    public void Tmux_absent_ListPanes_et_HasSession_ne_lancent_rien()
    {
        var tmux = NewTmux(binary: null);

        Assert.False(tmux.IsAvailable);
        Assert.Empty(tmux.ListPanes());
        Assert.False(tmux.HasSession("sem"));
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public void Tmux_absent_les_actions_levent_une_erreur_explicite()
    {
        var tmux = NewTmux(binary: null);

        var ex = Assert.Throws<SemException>(() => tmux.CreateWindow("sem", "w", "/tmp", ["claude"]));
        Assert.Contains("tmux est introuvable", ex.Message);
        Assert.Throws<SemException>(() => tmux.SendLine("%1", "x"));
        Assert.Throws<SemException>(() => tmux.Go("sem:1"));
    }

    [Theory]
    [InlineData("/tmp/tmux-501/default,1,0", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void InsideTmux_depend_de_la_variable_TMUX(string? env, bool expected)
    {
        Assert.Equal(expected, new Tmux(_runner, () => env, () => Bin).InsideTmux);
    }

    // ---- list-panes ----------------------------------------------------------------------------------------------

    [Fact]
    public void ListPanes_appelle_list_panes_avec_le_format_attendu()
    {
        NewTmux().ListPanes();

        var call = Assert.Single(_runner.Calls);
        Assert.Equal(Bin, call.FileName);
        Assert.Equal(
            ["list-panes", "-a", "-F", "#{session_name}\t#{window_index}\t#{pane_pid}\t#{pane_id}\t#{pane_in_mode}\t#{pane_current_command}\t#{@sem-name}\t#{@sem-attach}\t#{@sem-session}\t#{pane_dead}\t#{pane_start_command}\t#{@sem-role}\t#{@sem-name-since}\t#{window_name}"],
            call.Args);
    }

    [Fact]
    public void ListPanes_analyse_la_sortie()
    {
        _runner.Handler = _ => new ProcessResult(0, "sem\t1\t100\t%1\tquorum\nsem\t2\t200\t%2\tsgeelt\nperso\t0\t300\t%3\tzsh\n", "");

        var panes = NewTmux().ListPanes();

        Assert.Equal(3, panes.Count);
        Assert.Equal(new TmuxPane("sem", 1, "quorum", "%1", 100), panes[0]);
        Assert.Equal("sem:2", panes[1].WindowTarget);
        Assert.Equal("perso", panes[2].Session);
    }

    [Fact]
    public void ListPanes_sans_serveur_tmux_donne_une_liste_vide()
    {
        _runner.Handler = _ => new ProcessResult(1, "", "no server running on /tmp/tmux-501/default");

        Assert.Empty(NewTmux().ListPanes());
    }

    [Fact]
    public void ParsePanes_ignore_les_lignes_malformees_et_accepte_crlf()
    {
        var output = string.Join('\n',
            "sem\t1\t100\t%1\tok\r",
            "trop\tcourt",
            "sem\tx\t100\t%2\tindex-invalide",
            "sem\t3\ty\t%3\tpid-invalide",
            "",
            "sem\t4\t400\t%4\t0\tzsh\t\tnom\tavec\ttabulations");

        var panes = Tmux.ParsePanes(output);

        Assert.Equal(2, panes.Count);
        Assert.Equal("ok", panes[0].WindowName);
        Assert.Equal("nom\tavec\ttabulations", panes[1].WindowName);
    }

    // ---- has-session / new-window / new-session ------------------------------------------------------------------

    [Fact]
    public void HasSession_utilise_la_correspondance_exacte()
    {
        _runner.Handler = _ => new ProcessResult(0, "", "");

        Assert.True(NewTmux().HasSession("sem"));
        Assert.Equal(["has-session", "-t", "=sem"], _runner.Calls.Single().Args);
    }

    [Fact]
    public void CreateWindow_dans_une_session_existante_utilise_new_window_avec_les_arguments_exacts()
    {
        _runner.Handler = call => call.Args[0] switch
        {
            "has-session" => new ProcessResult(0, "", ""),
            "list-windows" => new ProcessResult(0, "0\n1\n", ""), // 0 = tableau de bord, 1 = une session : la suivante prend 2
            _ => new ProcessResult(0, "sem:5\n", "")
        };

        var target = NewTmux().CreateWindow("sem", "quorum", "/Users/p/Projects/quorum",
            ["/usr/local/bin/claude", "--model", "opus", "--", "-x"]);

        Assert.Equal("sem:5", target);
        Assert.Equal(5, _runner.Calls.Count); // has-session, list-windows, new-window, remain-on-exit, formats de la barre d'état
        Assert.Equal(["set-option", "-w", "-t", "sem:5", "remain-on-exit", "failed"], _runner.Calls[3].Args);
        Assert.Equal(
            ["new-window", "-d", "-t", "sem:2", "-n", "quorum", "-c", "/Users/p/Projects/quorum", "-P", "-F", Format, "--",
             "/usr/local/bin/claude", "--model", "opus", "--", "-x"],
            _runner.Calls[2].Args);
        Assert.All(_runner.Calls, c => Assert.Equal(Bin, c.FileName));
    }

    [Fact]
    public void CreateWindow_sans_session_utilise_new_session()
    {
        _runner.Handler = call => call.Args[0] == "has-session" ? new ProcessResult(1, "", "can't find session") : new ProcessResult(0, "sem:0", "");

        var target = NewTmux().CreateWindow("sem", "quorum", "/tmp/p", ["claude", "--resume", "abc", "--fork-session"]);

        Assert.Equal("sem:0", target);
        Assert.Equal(
            ["new-session", "-d", "-s", "sem", "-n", "quorum", "-c", "/tmp/p", "-P", "-F", Format, "--",
             "claude", "--resume", "abc", "--fork-session"],
            _runner.Calls[1].Args);
    }

    [Fact]
    public void CreateWindow_en_echec_remonte_la_premiere_ligne_de_l_erreur()
    {
        _runner.Handler = call => call.Args[0] == "has-session"
            ? new ProcessResult(0, "", "")
            : new ProcessResult(1, "", "create window failed: boom\nautre ligne\n");

        var ex = Assert.Throws<SemException>(() => NewTmux().CreateWindow("sem", "w", "/tmp", ["claude"]));

        Assert.Contains("create window failed: boom", ex.Message);
        Assert.DoesNotContain("autre ligne", ex.Message);
    }

    [Fact]
    public void CreateWindow_ne_passe_jamais_par_un_shell_les_arguments_restent_separes()
    {
        _runner.Handler = _ => new ProcessResult(0, "sem:1", "");

        NewTmux().CreateWindow("sem", "w", "/tmp", ["claude", "message avec $(rm -rf /) ; et 'quotes'"]);

        Assert.Equal("message avec $(rm -rf /) ; et 'quotes'", _runner.Calls.First(c => c.Args[0] == "new-window").Args[^1]);
    }

    // ---- send-keys -----------------------------------------------------------------------------------------------

    [Fact]
    public void SendLine_envoie_le_texte_litteral_puis_Entree()
    {
        NewTmux().SendLine("%7", "/compact garde tout");

        Assert.Equal(2, _runner.Calls.Count);
        Assert.Equal(["send-keys", "-t", "%7", "-l", "--", "/compact garde tout"], _runner.Calls[0].Args);
        Assert.Equal(["send-keys", "-t", "%7", "Enter"], _runner.Calls[1].Args);
    }

    [Fact]
    public void SendLine_aplatit_les_retours_a_la_ligne_pour_ne_pas_valider_trop_tot()
    {
        NewTmux().SendLine("%1", "ligne1\nligne2\r\nligne3\rligne4");

        Assert.Equal("ligne1 ligne2 ligne3 ligne4", _runner.Calls[0].Args[^1]);
    }

    [Fact]
    public void SendLine_texte_commencant_par_un_tiret_reste_litteral()
    {
        NewTmux().SendLine("%1", "-n test");

        Assert.Equal(["send-keys", "-t", "%1", "-l", "--", "-n test"], _runner.Calls[0].Args);
    }

    [Fact]
    public void SendLine_n_envoie_pas_Entree_si_l_envoi_du_texte_echoue()
    {
        _runner.Handler = _ => new ProcessResult(1, "", "can't find pane: %9");

        var ex = Assert.Throws<SemException>(() => NewTmux().SendLine("%9", "x"));

        Assert.Contains("l'envoi du texte", ex.Message);
        Assert.Contains("can't find pane", ex.Message);
        Assert.Single(_runner.Calls);
    }

    [Fact]
    public void SendLine_echec_de_Entree_est_signale()
    {
        _runner.Handler = call => call.Args[^1] == "Enter" ? new ProcessResult(1, "", "boom") : new ProcessResult(0, "", "");

        var ex = Assert.Throws<SemException>(() => NewTmux().SendLine("%1", "x"));

        Assert.Contains("l'envoi d'Entrée", ex.Message);
    }

    // ---- go ------------------------------------------------------------------------------------------------------

    [Fact]
    public void Go_dans_tmux_utilise_switch_client()
    {
        // display-message ne donne pas de session (sortie vide) : on change de session avec switch-client
        NewTmux(insideTmux: true).Go("sem:3");

        Assert.Equal(["switch-client", "-t", "=sem:3"], _runner.Calls.Last().Args);
        Assert.Empty(_runner.InteractiveCalls);
    }

    [Fact]
    public void Go_hors_tmux_selectionne_la_fenetre_puis_s_attache_a_la_session()
    {
        NewTmux(insideTmux: false).Go("sem:3");

        Assert.Equal(["select-window", "-t", "=sem:3"], _runner.Calls.Single().Args);
        var attach = Assert.Single(_runner.InteractiveCalls);
        Assert.Equal(Bin, attach.FileName);
        Assert.Equal(["attach-session", "-t", "=sem"], attach.Args);
    }

    [Fact]
    public void Go_hors_tmux_ne_s_attache_pas_si_la_selection_echoue()
    {
        _runner.Handler = _ => new ProcessResult(1, "", "can't find window");

        Assert.Throws<SemException>(() => NewTmux(insideTmux: false).Go("sem:3"));
        Assert.Empty(_runner.InteractiveCalls);
    }
}

public class ProcessTreeTests
{
    [Fact]
    public void Parse_lit_la_sortie_de_ps()
    {
        var tree = ProcessTree.Parse("    1     0\n  100     1\n  200   100\nligne invalide\n  abc   def\n");

        Assert.True(tree.Exists(1));
        Assert.True(tree.Exists(200));
        Assert.False(tree.Exists(999));
        Assert.Equal([200, 100, 1], tree.SelfAndAncestors(200));
    }

    [Fact]
    public void Un_processus_inconnu_n_a_pas_d_ancetres()
    {
        Assert.Empty(new ProcessTree(new() { [1] = 0 }).SelfAndAncestors(42));
    }

    [Fact]
    public void Un_cycle_dans_l_arbre_se_termine()
    {
        var tree = new ProcessTree(new() { [1] = 2, [2] = 1, [3] = 3 });

        Assert.True(tree.SelfAndAncestors(1).Count() <= 257);
        Assert.Equal([3], tree.SelfAndAncestors(3));
    }

    [Fact]
    public void L_ascendance_s_arrete_a_la_racine()
    {
        var tree = new ProcessTree(new() { [1] = 0, [10] = 1 });

        Assert.Equal([10, 1], tree.SelfAndAncestors(10));
    }

    [Fact]
    public void PsProcessTable_appelle_ps_et_renvoie_un_arbre_vide_en_cas_d_echec()
    {
        var runner = new FakeRunner { Handler = _ => new ProcessResult(0, "1 0\n2 1\n", "") };
        var tree = new PsProcessTable(runner).Snapshot();

        Assert.Equal(["LC_ALL=C", "ps", "-A", "-o", "pid=,ppid=,lstart=,comm="], runner.Calls.Single().Args); // LC_ALL=C : dates en anglais
        Assert.True(tree.Exists(2));

        runner.Handler = _ => new ProcessResult(1, "", "erreur");
        Assert.False(new PsProcessTable(runner).Snapshot().Exists(1));
    }
}

public class ExecutableLocatorTests
{
    [Fact]
    public void Cherche_dans_le_path_dans_l_ordre_puis_dans_les_dossiers_de_repli()
    {
        var a = Path.Combine(Path.GetTempPath(), "a");
        var b = Path.Combine(Path.GetTempPath(), "b");
        var repli = Path.Combine(Path.GetTempPath(), "repli");
        var existing = new HashSet<string> { Path.Combine(b, "claude"), Path.Combine(repli, "claude") };
        var path = a + Path.PathSeparator + b;

        Assert.Equal(Path.Combine(b, "claude"), ExecutableLocator.Find("claude", path, [repli], existing.Contains, extensions: []));
        Assert.Equal(Path.Combine(repli, "claude"), ExecutableLocator.Find("claude", a, [repli], existing.Contains, extensions: []));
        Assert.Null(ExecutableLocator.Find("claude", a, [Path.Combine(Path.GetTempPath(), "z")], existing.Contains, extensions: []));
        Assert.Null(ExecutableLocator.Find("claude", "", [], _ => false, extensions: []));
    }

    [Fact]
    public void Essaie_les_extensions_de_PATHEXT_dans_l_ordre_pour_chaque_dossier()
    {
        var bin = Path.Combine(Path.GetTempPath(), "bin");
        var other = Path.Combine(Path.GetTempPath(), "other");
        string[] pathext = [".exe", ".cmd"]; // sous Windows : « .EXE;.CMD », le système de fichiers ignore la casse

        // « claude.cmd » dans le premier dossier l'emporte sur « claude.exe » du second : le PATH prime sur PATHEXT.
        var existing = new HashSet<string> { Path.Combine(bin, "claude.cmd"), Path.Combine(other, "claude.exe") };
        Assert.Equal(Path.Combine(bin, "claude.cmd"),
            ExecutableLocator.Find("claude", bin + Path.PathSeparator + other, [], existing.Contains, pathext));

        // Dans un même dossier, l'ordre de PATHEXT décide.
        existing = [Path.Combine(bin, "claude.cmd"), Path.Combine(bin, "claude.exe")];
        Assert.Equal(Path.Combine(bin, "claude.exe"), ExecutableLocator.Find("claude", bin, [], existing.Contains, pathext));

        // Nom déjà suivi d'une extension connue : tel quel, sans doubler l'extension.
        existing = [Path.Combine(bin, "claude.exe")];
        Assert.Equal(Path.Combine(bin, "claude.exe"), ExecutableLocator.Find("claude.exe", bin, [], existing.Contains, pathext));

        // Le nom nu (sans extension) n'est pas un exécutable sous Windows.
        existing = [Path.Combine(bin, "claude")];
        Assert.Null(ExecutableLocator.Find("claude", bin, [], existing.Contains, pathext));
    }
}
