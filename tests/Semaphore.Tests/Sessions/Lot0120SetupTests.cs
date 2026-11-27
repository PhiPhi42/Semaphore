using System.Text.Json;
using System.Text.Json.Nodes;
using Semaphore.Cli.Dashboard;
using Semaphore.Core;
using Semaphore.Core.Setup;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Sessions;

/// <summary>0.12.0 : configuration de Claude Code (settings.json) par sem setup, question au lancement, préférences.</summary>
public class Lot0120SetupTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 14, 30, 5, TimeSpan.Zero);
    private const string Sem = "/home/u/.dotnet/tools/sem";

    private readonly TempDir _dir = new();
    private readonly string _settings;

    public Lot0120SetupTests() => _settings = Path.Combine(_dir.Path, ".claude", "settings.json");

    public void Dispose() => _dir.Dispose();

    private ClaudeSettingsFile File_(string sem = Sem, bool windows = false) => new(_settings, sem, windows, new FakeTime(Now, TimeSpan.Zero));

    private void Write(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settings)!);
        File.WriteAllText(_settings, json);
    }

    private JsonObject Read() => (JsonObject)JsonNode.Parse(File.ReadAllText(_settings))!;

    private static IEnumerable<string> Commands(JsonObject root, string eventName) =>
        root["hooks"]![eventName]!.AsArray().SelectMany(g => g!["hooks"]!.AsArray()).Select(h => h!["command"]!.GetValue<string>());

    // ---- installation ----------------------------------------------------------------------------------------------

    [Fact]
    public void Fichier_absent_est_cree_avec_la_ligne_d_etat_et_les_deux_hooks()
    {
        var result = File_().Install();

        Assert.True(result.Success);
        Assert.True(result.Changed);
        Assert.Null(result.BackupPath); // rien à sauvegarder
        var root = Read();
        Assert.Equal("\"/home/u/.dotnet/tools/sem\" statusline", root["statusLine"]!["command"]!.GetValue<string>());
        Assert.Equal(60, root["statusLine"]!["refreshInterval"]!.GetValue<int>());
        Assert.Equal(["\"/home/u/.dotnet/tools/sem\" hook PermissionRequest"], Commands(root, "PermissionRequest"));
        Assert.Equal(["\"/home/u/.dotnet/tools/sem\" hook Notification"], Commands(root, "Notification"));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_settings)!, "*.tmp*"));
        Assert.True(File_().Inspect().HooksInstalled);
    }

    [Fact]
    public void Fusion_preserve_toutes_les_autres_cles_et_hooks_existants()
    {
        Write("""
            {
              "model": "opus",
              "permissions": { "allow": ["Bash(ls:*)"], "deny": [] },
              "env": { "A": "é à ü" },
              "hooks": {
                "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "/usr/bin/audit" } ] } ],
                "Notification": [ { "hooks": [ { "type": "command", "command": "notify-me.sh" } ] } ]
              },
              "bigNumber": 12345678901234567890,
              "list": [1, 2, 3]
            }
            """);

        var result = File_().Install();

        Assert.True(result.Success);
        var root = Read();
        Assert.Equal("opus", root["model"]!.GetValue<string>());
        Assert.Equal("Bash(ls:*)", root["permissions"]!["allow"]![0]!.GetValue<string>());
        Assert.Equal("é à ü", root["env"]!["A"]!.GetValue<string>());
        Assert.Equal("12345678901234567890", root["bigNumber"]!.ToJsonString());
        Assert.Equal(3, root["list"]!.AsArray().Count);
        Assert.Equal(["/usr/bin/audit"], Commands(root, "PreToolUse")); // hooks des autres événements intacts
        Assert.Equal(["notify-me.sh", "\"/home/u/.dotnet/tools/sem\" hook Notification"], Commands(root, "Notification")); // le hook existant reste, le nôtre s'ajoute
        Assert.Single(root["hooks"]!["PermissionRequest"]!.AsArray());
        Assert.Contains("é à ü", File.ReadAllText(_settings)); // pas d'échappement inutile
    }

    [Fact]
    public void Sauvegarde_horodatee_avant_ecriture_avec_le_contenu_d_origine()
    {
        const string original = "{ \"model\": \"opus\" }";
        Write(original);

        var result = File_().Install();

        Assert.Equal(_settings + ".sem-20261127-143005.bak", result.BackupPath);
        Assert.Equal(original, File.ReadAllText(result.BackupPath!));
        Assert.NotEqual(original, File.ReadAllText(_settings));
    }

    [Fact]
    public void Ajout_idempotent_deuxieme_passage_ne_change_rien()
    {
        File_().Install();
        var after = File.ReadAllText(_settings);

        var again = File_().Install();

        Assert.True(again.Success);
        Assert.False(again.Changed);
        Assert.Null(again.BackupPath);
        Assert.Equal(after, File.ReadAllText(_settings));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_settings)!, "*.bak"));
        Assert.Single(Read()["hooks"]!["Notification"]!.AsArray()); // pas de doublon
    }

    [Fact]
    public void Entree_existante_ecrite_autrement_est_reconnue_pas_dupliquee_ni_reecrite()
    {
        var unix = Path.Combine(_dir.Path, "sem").Replace('\\', '/');
        var win = Path.Combine(_dir.Path, "sem.exe").Replace('\\', '/');
        File.WriteAllText(unix, "#!/bin/sh");
        File.WriteAllText(win, "MZ");
        Write($$"""
            { "statusLine": { "type": "command", "command": "{{unix}} statusline" },
              "hooks": { "PermissionRequest": [ { "hooks": [ { "type": "command", "command": "\"{{unix}}\" hook PermissionRequest" } ] } ],
                         "Notification": [ { "matcher": "idle_prompt", "hooks": [ { "type": "command", "command": "{{win}} hook Notification" } ] } ],
                         "Stop": [ { "hooks": [ { "type": "command", "command": "{{unix}} hook Stop" } ] } ] } }
            """);
        var before = File.ReadAllText(_settings);

        var result = File_().Install();

        Assert.True(result.Success);
        Assert.False(result.Changed); // sem existe aux chemins écrits : rien n'est réécrit, rien n'est dupliqué
        Assert.Equal(before, File.ReadAllText(_settings));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_settings)!, "*.bak"));
        Assert.True(File_().Inspect().HooksInstalled);
    }

    [Fact]
    public void Chemin_de_sem_perime_est_mis_a_jour_mais_un_chemin_valide_est_laisse()
    {
        var real = Path.Combine(_dir.Path, "sem").Replace('\\', '/');
        File.WriteAllText(real, "#!/bin/sh");
        Write($$"""
            { "statusLine": { "type": "command", "command": "{{real}} statusline" },
              "hooks": { "Notification": [ { "hooks": [ { "type": "command", "command": "/ancien/chemin/sem hook Notification" } ] } ] } }
            """);

        var result = File_().Install();

        Assert.True(result.Changed);
        var root = Read();
        Assert.Equal($"{real} statusline", root["statusLine"]!["command"]!.GetValue<string>()); // sem existe : laissé tel quel
        Assert.Equal(["\"/home/u/.dotnet/tools/sem\" hook Notification"], Commands(root, "Notification")); // périmé : mis à jour
    }

    [Fact]
    public void Commande_personnalisee_qui_appelle_sem_n_est_jamais_reecrite()
    {
        Write("""{ "hooks": { "Notification": [ { "hooks": [ { "type": "command", "command": "env X=1 /ancien/sem hook Notification && echo ok" } ] } ] } }""");

        File_().Install();

        Assert.Equal(["env X=1 /ancien/sem hook Notification && echo ok"], Commands(Read(), "Notification"));
    }

    // ---- ligne d'état étrangère ------------------------------------------------------------------------------------

    [Fact]
    public void Ligne_d_etat_etrangere_n_est_pas_remplacee_et_la_marche_a_suivre_est_donnee()
    {
        Write("""{ "statusLine": { "type": "command", "command": "~/.claude/statusline.sh" } }""");

        var result = File_().Install();

        Assert.True(result.Success);
        var root = Read();
        Assert.Equal("~/.claude/statusline.sh", root["statusLine"]!["command"]!.GetValue<string>());
        Assert.Equal(StatusLineState.Foreign, File_().Inspect().StatusLine);
        var warning = Assert.Single(result.Messages, m => m.StartsWith('⚠'));
        Assert.Contains("ne la remplace pas", warning);
        Assert.Contains("\"/home/u/.dotnet/tools/sem\" statusline", warning); // comment l'appeler depuis le script existant
        Assert.True(File_().Inspect().HooksInstalled); // les hooks sont ajoutés quand même
    }

    [Fact]
    public void Ligne_d_etat_etrangere_ne_declenche_pas_la_question_si_les_hooks_sont_la()
    {
        Write("""{ "statusLine": { "type": "command", "command": "~/.claude/statusline.sh" } }""");
        File_().Install();

        Assert.False(File_().Inspect().NeedsSetup);
    }

    // ---- JSON invalide ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("{ \"a\": ")]
    [InlineData("{ // commentaire\n \"a\": 1 }")]
    [InlineData("[1, 2]")]
    [InlineData("null")]
    [InlineData("{ \"a\": 1, }")]
    public void Json_invalide_ou_hors_objet_n_est_jamais_touche_et_l_erreur_est_dite(string content)
    {
        Write(content);

        var result = File_().Install();

        Assert.False(result.Success);
        Assert.False(result.Changed);
        Assert.Contains("Rien n'a été modifié", string.Join(' ', result.Messages));
        Assert.Equal(content, File.ReadAllText(_settings));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_settings)!, "*.bak"));
        var inspection = File_().Inspect();
        Assert.False(inspection.Valid);
        Assert.False(inspection.NeedsSetup); // on ne pose pas la question pour un fichier qu'on ne peut pas modifier
        Assert.False(File_().Remove().Success);
    }

    [Fact]
    public void Structure_de_hooks_inattendue_n_est_pas_touchee()
    {
        const string content = """{ "hooks": { "Notification": "pas une liste" } }""";
        Write(content);

        var result = File_().Install();

        Assert.False(result.Success);
        Assert.Equal(content, File.ReadAllText(_settings));
    }

    [Fact]
    public void Fichier_vide_est_traite_comme_un_objet_vide()
    {
        Write("  \n");

        Assert.True(File_().Install().Success);
        Assert.True(File_().Inspect().HooksInstalled);
    }

    // ---- simulation (--dry-run) ----------------------------------------------------------------------------------------

    [Fact]
    public void Simulation_montre_le_diff_sans_rien_ecrire()
    {
        Write("{ \"model\": \"opus\" }");
        var before = File.ReadAllText(_settings);

        var result = File_().Install(dryRun: true);

        Assert.True(result.Success);
        Assert.True(result.Changed);
        Assert.Equal(before, File.ReadAllText(_settings));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_settings)!, "*.bak"));
        Assert.Contains(result.Diff, l => l.StartsWith("+") && l.Contains("\"statusLine\""));
        Assert.Contains(result.Diff, l => l.StartsWith("+") && l.Contains("hook PermissionRequest"));
        Assert.All(result.Diff.Where(l => l.StartsWith("-")), l => Assert.Contains("\"model\": \"opus\"", l)); // seule la virgule ajoutée à la dernière clé existante change
    }

    // ---- retrait (--remove) --------------------------------------------------------------------------------------------

    [Fact]
    public void Retrait_enleve_nos_entrees_et_laisse_le_reste()
    {
        Write("""
            { "model": "opus",
              "hooks": { "PreToolUse": [ { "hooks": [ { "type": "command", "command": "/usr/bin/audit" } ] } ],
                         "Notification": [ { "hooks": [ { "type": "command", "command": "notify-me.sh" } ] } ] } }
            """);
        File_().Install();

        var result = File_().Remove();

        Assert.True(result.Success);
        Assert.True(result.Changed);
        Assert.NotNull(result.BackupPath);
        var root = Read();
        Assert.Equal("opus", root["model"]!.GetValue<string>());
        Assert.Null(root["statusLine"]);
        Assert.Null(root["hooks"]!["PermissionRequest"]); // liste vidée par nous : supprimée
        Assert.Equal(["notify-me.sh"], Commands(root, "Notification")); // le hook des autres reste
        Assert.Equal(["/usr/bin/audit"], Commands(root, "PreToolUse"));
        Assert.False(File_().Inspect().PermissionHook);
    }

    [Fact]
    public void Retrait_supprime_la_cle_hooks_devenue_vide_et_ne_touche_pas_a_une_ligne_etrangere()
    {
        Write("""{ "statusLine": { "type": "command", "command": "~/.claude/statusline.sh" } }""");
        File_().Install();

        File_().Remove();

        var root = Read();
        Assert.Null(root["hooks"]);
        Assert.Equal("~/.claude/statusline.sh", root["statusLine"]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void Retrait_ne_touche_pas_une_commande_composee_et_la_signale()
    {
        Write("""
            { "statusLine": { "type": "command", "command": "~/.claude/mon.sh | /p/sem statusline > /dev/null; echo ok" },
              "hooks": { "Notification": [ { "hooks": [ { "type": "command", "command": "notify.sh && \"/p/sem\" hook Notification" } ] } ],
                         "Stop": [ { "hooks": [ { "type": "command", "command": "\"/p/sem\" hook Stop" } ] } ] } }
            """);

        var result = File_().Remove();

        Assert.True(result.Success);
        var root = Read();
        Assert.Equal("~/.claude/mon.sh | /p/sem statusline > /dev/null; echo ok", root["statusLine"]!["command"]!.GetValue<string>()); // composée : laissée
        Assert.Equal(["notify.sh && \"/p/sem\" hook Notification"], Commands(root, "Notification"));
        Assert.Null(root["hooks"]!["Stop"]); // nue : retirée
        Assert.Equal(2, result.Messages.Count(m => m.StartsWith('⚠') && m.Contains("commande composée")));
    }

    [Theory]
    [InlineData("\"/p/sem\" statusline", "statusline", true)]
    [InlineData("/p/sem statusline", "statusline", true)]
    [InlineData("C:/u/sem.exe hook Stop", "hook Stop", true)]
    [InlineData("\"/p/sem\" statusline | tee x", "statusline", false)]
    [InlineData("echo; /p/sem statusline", "statusline", false)]
    [InlineData("env X=1 /p/sem hook Stop", "hook Stop", false)]
    [InlineData("/p/autre statusline", "statusline", false)]
    [InlineData("/p/sem statusline --install", "statusline", false)]
    public void Commande_nue_de_sem(string command, string subcommand, bool expected)
    {
        Assert.Equal(expected, SemCommandLine.IsPlain(command, subcommand));
    }

    [Fact]
    public void Chemin_unix_avec_caracteres_speciaux_est_protege_et_se_relit()
    {
        const string path = "/home/u/a \"b\" $HOME `x` \\y/sem";

        var command = SemCommandLine.CommandPath(path, windows: false);

        Assert.Equal("\"/home/u/a \\\"b\\\" \\$HOME \\`x\\` \\\\y/sem\"", command);
        Assert.Equal(path, SemCommandLine.Split(command + " hook Stop").Program);
        Assert.True(SemCommandLine.IsPlain(command + " hook Stop", "hook Stop"));
    }

    [Fact]
    public void Chemin_avec_tilde_ou_variable_n_est_pas_juge_perime()
    {
        Assert.False(ClaudeSettingsFile.IsStale("~/.dotnet/tools/sem statusline"));
        Assert.False(ClaudeSettingsFile.IsStale("\"$HOME/.dotnet/tools/sem\" hook Stop"));
        Assert.False(ClaudeSettingsFile.IsStale("%USERPROFILE%/.dotnet/tools/sem.exe statusline"));
        Assert.True(ClaudeSettingsFile.IsStale("/chemin/inexistant/sem statusline"));
    }

    [Fact]
    public void Hook_de_fin_de_tour_est_installe_et_requis()
    {
        File_().Install();

        Assert.Equal(["\"/home/u/.dotnet/tools/sem\" hook Stop"], Commands(Read(), "Stop"));
        Assert.True(File_().Inspect().StopHook);
        // une configuration d'avant (deux hooks) a quelque chose à ajouter
        File_().Remove();
        Write("""
            { "hooks": { "PermissionRequest": [ { "hooks": [ { "type": "command", "command": "\"/home/u/.dotnet/tools/sem\" hook PermissionRequest" } ] } ],
                         "Notification": [ { "hooks": [ { "type": "command", "command": "\"/home/u/.dotnet/tools/sem\" hook Notification" } ] } ] } }
            """);
        Assert.False(File_().Inspect().HooksInstalled);
    }

    [Fact]
    public void Retrait_sans_entree_ne_change_rien()
    {
        Write("{ \"model\": \"opus\" }");

        var result = File_().Remove();

        Assert.True(result.Success);
        Assert.False(result.Changed);
        Assert.Equal("{ \"model\": \"opus\" }", File.ReadAllText(_settings));
    }

    [Fact]
    public void Retrait_sans_fichier_ne_cree_rien()
    {
        var result = File_().Remove();

        Assert.True(result.Success);
        Assert.False(result.Changed);
        Assert.False(File.Exists(_settings));
    }

    // ---- ecriture --------------------------------------------------------------------------------------------------

    [Fact]
    public void Lien_symbolique_reste_un_lien_et_la_cible_est_modifiee()
    {
        if (OperatingSystem.IsWindows()) return; // la création de liens demande des droits sous Windows
        var target = Path.Combine(_dir.Path, "dotfiles", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "{ \"model\": \"opus\" }");
        Directory.CreateDirectory(Path.GetDirectoryName(_settings)!);
        File.CreateSymbolicLink(_settings, target);

        var result = File_().Install();

        Assert.True(result.Success);
        Assert.NotNull(new FileInfo(_settings).LinkTarget); // toujours un lien
        Assert.Contains("hook PermissionRequest", File.ReadAllText(target));
        Assert.StartsWith(target, result.BackupPath);
    }

    [Fact]
    public void Droits_du_fichier_sont_conserves()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("{ }");
        File.SetUnixFileMode(_settings, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        File_().Install();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_settings));
    }

    // ---- chemin de sem -----------------------------------------------------------------------------------------------

    [Fact]
    public void Chemin_de_sem_suit_les_regles_de_la_ligne_d_etat_sous_windows()
    {
        File_(@"C:\Users\phil\.dotnet\tools\sem.exe", windows: true).Install();

        var root = Read();
        Assert.Equal("C:/Users/phil/.dotnet/tools/sem.exe statusline", root["statusLine"]!["command"]!.GetValue<string>()); // sans guillemets, barres obliques
        Assert.Equal(["C:/Users/phil/.dotnet/tools/sem.exe hook Notification"], Commands(root, "Notification"));
        Assert.True(File_(@"C:\Users\phil\.dotnet\tools\sem.exe", windows: true).Inspect().HooksInstalled);
    }

    [Theory]
    [InlineData("/home/u/.dotnet/tools/sem", true)]
    [InlineData("C:/Users/u/.dotnet/tools/sem.exe", true)]
    [InlineData("/usr/share/dotnet/dotnet", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Seul_l_executable_sem_peut_etre_ecrit_dans_la_configuration(string? path, bool expected)
    {
        Assert.Equal(expected, ClaudeSettingsFile.IsSemExecutable(path));
    }

    [Theory]
    [InlineData("\"/p/sem\" hook Notification", "Notification", true)]
    [InlineData("/p/sem hook notification", "Notification", true)]
    [InlineData("C:/u/sem.exe hook PermissionRequest", "PermissionRequest", true)]
    [InlineData("\"/p/sem\" hook PermissionRequest", "Notification", false)]
    [InlineData("/p/semaphore hook Notification", "Notification", false)]
    [InlineData("/p/notsem hook Notification", "Notification", false)]
    [InlineData("echo hook Notification", "Notification", false)]
    public void Reconnaissance_de_nos_hooks(string command, string eventName, bool expected)
    {
        Assert.Equal(expected, SemCommandLine.IsSemHook(command, eventName));
    }

    [Theory]
    [InlineData("\"/p/sem\" statusline", true)]
    [InlineData("/p/sem statusline", true)]
    [InlineData("C:/u/sem.exe statusline | tee x", true)]
    [InlineData("~/.claude/statusline.sh", false)]
    [InlineData("/p/semaphore statusline", false)]
    public void Reconnaissance_de_notre_ligne_d_etat(string command, bool expected)
    {
        Assert.Equal(expected, SemCommandLine.IsSemStatusLine(command));
    }

    // ---- diff -----------------------------------------------------------------------------------------------------

    [Fact]
    public void Diff_ligne_a_ligne_avec_contexte()
    {
        var lines = LineDiff.Compute("a\nb\nc\nd\ne\nf\ng\nh", "a\nb\nc\nX\ne\nf\ng\nh");

        Assert.Equal(["  b", "  c", "- d", "+ X", "  e", "  f"], lines);
        Assert.Empty(LineDiff.Compute("a\nb", "a\nb"));
    }

    // ---- question au lancement et préférences ---------------------------------------------------------------------

    /// <summary>Clavier simulé : touches en attente avant la question, et celles que l'utilisateur tape à chaque affichage de la question.</summary>
    private sealed class Keyboard
    {
        internal readonly Queue<ConsoleKeyInfo> Pending = new();
        internal int Questions;
        internal Func<int, ConsoleKeyInfo[]> Typed = _ => [];

        internal SetupChoice Run() => SetupPrompt.Ask(["question"],
            () => Pending.Count > 0 ? Pending.Dequeue() : throw new InvalidOperationException("plus de touches"),
            () => Pending.Count > 0,
            _ =>
            {
                Questions++;
                foreach (var key in Typed(Questions)) Pending.Enqueue(key);
            });
    }

    private static SetupChoice Ask(params ConsoleKeyInfo[] typed) => new Keyboard { Typed = n => n == 1 ? typed : [] }.Run();

    private static ConsoleKeyInfo Key(char c, ConsoleKey key = 0, ConsoleModifiers modifiers = 0) =>
        new(c, key, modifiers.HasFlag(ConsoleModifiers.Shift), modifiers.HasFlag(ConsoleModifiers.Alt), modifiers.HasFlag(ConsoleModifiers.Control));

    [Fact]
    public void Question_au_lancement_o_oui_p_plus_tard_j_ne_plus_demander()
    {
        Assert.Equal(SetupChoice.Yes, Ask(Key('o', ConsoleKey.O)));
        Assert.Equal(SetupChoice.Yes, Ask(Key('O', ConsoleKey.O, ConsoleModifiers.Shift)));
        Assert.Equal(SetupChoice.Later, Ask(Key('p', ConsoleKey.P)));
        Assert.Equal(SetupChoice.Never, Ask(Key('j', ConsoleKey.J)));
    }

    [Fact]
    public void Entree_echap_autres_touches_et_fin_de_fichier_ne_modifient_jamais_rien()
    {
        Assert.Equal(SetupChoice.Later, Ask(Key('\r', ConsoleKey.Enter)));
        Assert.Equal(SetupChoice.Later, Ask(Key('\u001b', ConsoleKey.Escape)));
        Assert.Equal(SetupChoice.Later, Ask(Key('\0', 0))); // fin de fichier
        Assert.Equal(SetupChoice.Yes, Ask(Key('x', ConsoleKey.X), Key('o', ConsoleKey.O))); // autre touche ignorée, la question continue
    }

    [Fact]
    public void Touche_o_collee_dans_une_rafale_ou_avec_ctrl_n_accepte_rien()
    {
        // « o » suivi d'autres touches déjà en attente : rafale vidée, question reposée ; seul un « o » tapé ensuite, seul, compte
        var burst = new Keyboard { Typed = n => n == 1 ? [Key('o', ConsoleKey.O), Key('x', ConsoleKey.X)] : [Key('\r', ConsoleKey.Enter)] };
        Assert.Equal(SetupChoice.Later, burst.Run());
        Assert.Equal(2, burst.Questions);

        Assert.Equal(SetupChoice.Later, Ask(Key('o', ConsoleKey.O, ConsoleModifiers.Control), Key('p', ConsoleKey.P)));
    }

    [Fact]
    public void Touches_tapees_d_avance_sont_videes_avant_la_question()
    {
        var keyboard = new Keyboard { Typed = n => n == 1 ? [Key('p', ConsoleKey.P)] : [] };
        keyboard.Pending.Enqueue(Key('o', ConsoleKey.O)); // tapée avant que la question n'apparaisse : jamais prise pour une réponse

        Assert.Equal(SetupChoice.Later, keyboard.Run());
    }

    [Fact]
    public void Question_posee_seulement_si_permise_et_utile()
    {
        var missing = new SettingsInspection(true, null, StatusLineState.Missing, false, false, null);
        var complete = new SettingsInspection(true, null, StatusLineState.Ours, true, true, null, StopHook: true);
        var invalid = new SettingsInspection(false, "json", StatusLineState.Missing, false, false, null);
        var hooksOnly = new SettingsInspection(true, null, StatusLineState.Foreign, false, true, "script.sh");

        Assert.True(SetupPrompt.ShouldAsk(new UserPreferences(), missing));
        Assert.True(SetupPrompt.ShouldAsk(new UserPreferences(), hooksOnly)); // un hook manque
        Assert.False(SetupPrompt.ShouldAsk(new UserPreferences(), complete));
        Assert.False(SetupPrompt.ShouldAsk(new UserPreferences(), invalid));
        Assert.False(SetupPrompt.ShouldAsk(new UserPreferences(AskSetup: false), missing)); // « j ne plus demander »
    }

    [Fact]
    public void Preferences_notifications_et_question_sont_memorisees_et_absentes_par_defaut()
    {
        var store = new PreferencesStore(_dir.Path);
        Assert.True(store.Load().Notifications);
        Assert.True(store.Load().AskSetup);

        store.Update(p => p with { Notifications = false });
        store.Update(p => p with { AskSetup = false, Density = DensityMode.Compact });

        var loaded = new PreferencesStore(_dir.Path).Load();
        Assert.False(loaded.Notifications);
        Assert.False(loaded.AskSetup);
        Assert.Equal(DensityMode.Compact, loaded.Density); // les autres préférences sont conservées

        store.Update(p => p with { Notifications = true, AskSetup = true });
        var text = File.ReadAllText(Path.Combine(_dir.Path, "prefs.json"));
        Assert.DoesNotContain("notifications", text); // la valeur par défaut n'est pas écrite
        Assert.DoesNotContain("askSetup", text);
    }
}
