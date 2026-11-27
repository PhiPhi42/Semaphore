using System.Text;
using Semaphore.Cli.Commands;
using Semaphore.Core;
using Semaphore.Core.Hooks;
using Semaphore.Core.Sessions;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Sessions;

/// <summary>0.12.0 : hooks PermissionRequest / Notification, fichiers d'attente, notifications système.</summary>
public class Lot0120HookTests : IDisposable
{
    private const string Session = "a1b2c3d4-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(Now);
    private readonly RecordingNotifier _notifier = new();
    private bool _notifications = true;

    public void Dispose() => _dir.Dispose();

    private sealed class RecordingNotifier : INotifier
    {
        public List<(string Title, string Body)> Sent { get; } = [];
        public void Notify(string title, string body) => Sent.Add((title, body));
    }

    private sealed class ThrowingNotifier : INotifier
    {
        public void Notify(string title, string body) => throw new InvalidOperationException("boum");
    }

    private PendingStore Store => new(PendingStore.DirectoryIn(_dir.Path));

    private HookProcessor Processor(INotifier? notifier = null) => new(Store, notifier ?? _notifier, () => _notifications, _time);

    // Charges utiles au format documenté par Claude Code (champs communs + champs de l'événement).
    private static byte[] PermissionPayload(string tool = "Bash", string input = "{\"command\":\"git push origin main\",\"description\":\"Pousse\"}", string session = Session) =>
        Encoding.UTF8.GetBytes($$"""
            {"session_id":"{{session}}","transcript_path":"/home/u/.claude/projects/p/{{session}}.jsonl","cwd":"/home/u/Projects/quorum","permission_mode":"default",
             "hook_event_name":"PermissionRequest","tool_name":"{{tool}}","tool_input":{{input}},
             "permission_suggestions":[{"type":"addRules","rules":[{"toolName":"Bash","ruleContent":"git push:*"}],"behavior":"allow","destination":"localSettings"}]}
            """);

    private static byte[] NotificationPayload(string type, string message, string session = Session) =>
        Encoding.UTF8.GetBytes($$"""
            {"session_id":"{{session}}","transcript_path":"/t.jsonl","cwd":"/home/u/Projects/quorum","hook_event_name":"Notification",
             "notification_type":"{{type}}","message":"{{message}}"}
            """);

    // ---- PermissionRequest -------------------------------------------------------------------------------------

    [Fact]
    public void Demande_de_permission_ecrit_l_attente_et_notifie()
    {
        Processor().Process("PermissionRequest", PermissionPayload());

        var pending = Store.Load(Session);
        Assert.NotNull(pending);
        Assert.Equal(PendingKind.Permission, pending!.Kind);
        Assert.Equal("Bash", pending.Tool);
        Assert.Equal("git push origin main", pending.Detail);
        Assert.Equal(Now, pending.At);
        Assert.Equal("permission : Bash `git push origin main`", pending.Summary);
        var sent = Assert.Single(_notifier.Sent);
        Assert.Equal("Sémaphore · quorum", sent.Title);
        Assert.Contains("git push origin main", sent.Body);
    }

    [Theory]
    [InlineData("Edit", "{\"file_path\":\"/p/a.cs\",\"old_string\":\"x\",\"new_string\":\"y\"}", "/p/a.cs")]
    [InlineData("WebFetch", "{\"url\":\"https://exemple.fr\",\"prompt\":\"résume\"}", "https://exemple.fr")]
    [InlineData("Grep", "{\"pattern\":\"TODO\",\"path\":\"/p\"}", "TODO")]
    [InlineData("mcp__x__outil", "{\"query\":\"abc\"}", "abc")]
    [InlineData("Bash", "{\"command\":\"ls\\n  -la\"}", "ls -la")]
    public void Detail_selon_l_outil(string tool, string input, string expected)
    {
        Processor().Process("PermissionRequest", PermissionPayload(tool, input));

        Assert.Equal(expected, Store.Load(Session)!.Detail);
    }

    [Fact]
    public void Detail_long_est_tronque_et_sans_caracteres_de_controle()
    {
        var command = new string('x', 2000) + "\\u001b[31m";
        Processor().Process("PermissionRequest", PermissionPayload(input: $"{{\"command\":\"{command}\"}}"));

        var pending = Store.Load(Session)!;
        Assert.True(pending.Detail!.Length <= 1500);
        Assert.DoesNotContain('\u001b', pending.Detail);
        Assert.False(pending.DetailComplete);
        Assert.False(pending.CanAnswerHere); // tronqué : jamais de « oui » à l'aveugle
    }

    [Fact]
    public void Detail_court_d_un_outil_connu_est_complet_et_repondable()
    {
        Processor().Process("PermissionRequest", PermissionPayload());

        var pending = Store.Load(Session)!;
        Assert.True(pending.DetailComplete);
        Assert.True(pending.CanAnswerHere);
    }

    [Fact]
    public void Outil_inconnu_ou_au_nom_tronque_n_est_pas_repondable_d_ici()
    {
        Processor().Process("PermissionRequest", PermissionPayload("mcp__serveur__outil", "{\"query\":\"abc\"}"));
        Assert.False(Store.Load(Session)!.CanAnswerHere);

        Processor().Process("PermissionRequest", PermissionPayload(new string('T', 200), "{\"command\":\"ls\"}"));
        var pending = Store.Load(Session)!;
        Assert.True(pending.Tool!.Length <= 60); // nom d'outil borné
        Assert.False(pending.CanAnswerHere);
    }

    [Fact]
    public void Stop_efface_l_attente_sans_notifier()
    {
        Processor().Process("PermissionRequest", PermissionPayload());
        _notifier.Sent.Clear();

        Processor().Process("Stop", Encoding.UTF8.GetBytes($"{{\"session_id\":\"{Session}\",\"hook_event_name\":\"Stop\",\"stop_hook_active\":false}}"));

        Assert.Null(Store.Load(Session));
        Assert.Empty(_notifier.Sent);
    }

    [Fact]
    public void Notification_arrivee_avant_la_demande_une_seule_notification_et_le_detail_est_garde()
    {
        Processor().Process("Notification", NotificationPayload("permission_prompt", "Claude needs your permission to use Bash"));
        _time.Now = Now.AddSeconds(1);

        Processor().Process("PermissionRequest", PermissionPayload());

        Assert.Single(_notifier.Sent);
        Assert.Equal("Bash", Store.Load(Session)!.Tool); // l'entrée précise remplace la générique
    }

    [Fact]
    public void Deux_demandes_successives_notifient_chacune()
    {
        Processor().Process("PermissionRequest", PermissionPayload());
        _time.Now = Now.AddSeconds(3);
        Processor().Process("PermissionRequest", PermissionPayload("Write", "{\"file_path\":\"/p/b.cs\"}"));

        Assert.Equal(2, _notifier.Sent.Count);
    }

    [Fact]
    public void Fichier_d_attente_est_prive_des_sa_creation()
    {
        if (OperatingSystem.IsWindows()) return;
        Processor().Process("PermissionRequest", PermissionPayload());

        var mode = File.GetUnixFileMode(Path.Combine(PendingStore.DirectoryIn(_dir.Path), Session + ".json"));

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }

    [Fact]
    public void Texte_de_notification_linux_est_protege_du_balisage_pango()
    {
        var command = NotificationCommand.For(NotifyPlatform.Linux, "T", "echo <b>x</b> && ls", _ => "/x")!;

        Assert.Equal("echo &lt;b&gt;x&lt;/b&gt; &amp;&amp; ls", command.Arguments[^1]);
    }

    [Fact]
    public void Notifications_desactivees_ecrivent_l_attente_sans_notifier()
    {
        _notifications = false;

        Processor().Process("PermissionRequest", PermissionPayload());

        Assert.NotNull(Store.Load(Session));
        Assert.Empty(_notifier.Sent);
    }

    [Fact]
    public void Nouvelle_demande_rafraichit_le_fichier_de_la_session()
    {
        Processor().Process("PermissionRequest", PermissionPayload());
        _time.Now = Now.AddMinutes(1);
        Processor().Process("PermissionRequest", PermissionPayload("Write", "{\"file_path\":\"/p/b.cs\"}"));

        var pending = Store.Load(Session)!;
        Assert.Equal("Write", pending.Tool);
        Assert.Equal(Now.AddMinutes(1), pending.At);
        Assert.Single(Directory.EnumerateFiles(PendingStore.DirectoryIn(_dir.Path), "*.json"));
        Assert.Empty(Directory.EnumerateFiles(PendingStore.DirectoryIn(_dir.Path), "*.tmp")); // écriture atomique : aucun résidu
    }

    // ---- Notification ------------------------------------------------------------------------------------------

    [Fact]
    public void Notification_inactif_enregistre_une_attente_de_saisie()
    {
        Processor().Process("Notification", NotificationPayload("idle_prompt", "Claude is waiting for your input"));

        var pending = Store.Load(Session)!;
        Assert.Equal(PendingKind.Input, pending.Kind);
        Assert.Equal("attend : Claude is waiting for your input", pending.Summary);
        Assert.Single(_notifier.Sent);
    }

    [Fact]
    public void Notification_permission_apres_la_demande_est_absorbee()
    {
        Processor().Process("PermissionRequest", PermissionPayload());
        _time.Now = Now.AddSeconds(5);

        Processor().Process("Notification", NotificationPayload("permission_prompt", "Claude needs your permission to use Bash"));

        Assert.Single(_notifier.Sent); // une seule notification
        var pending = Store.Load(Session)!;
        Assert.Equal("Bash", pending.Tool); // le détail de la demande est gardé
        Assert.Equal(Now, pending.At);
    }

    [Fact]
    public void Notification_permission_seule_est_enregistree_et_notifiee()
    {
        Processor().Process("Notification", NotificationPayload("permission_prompt", "Claude needs your permission to use Bash"));

        var pending = Store.Load(Session)!;
        Assert.Equal(PendingKind.Permission, pending.Kind);
        Assert.Null(pending.Tool);
        Assert.Single(_notifier.Sent);
    }

    [Fact]
    public void Notification_d_authentification_est_ignoree()
    {
        Processor().Process("Notification", NotificationPayload("auth_success", "Authentifié"));

        Assert.Null(Store.Load(Session));
        Assert.Empty(_notifier.Sent);
    }

    // ---- effacement de l'attente ---------------------------------------------------------------------------------

    [Fact]
    public void Attente_effacee_quand_la_transcription_avance()
    {
        Processor().Process("PermissionRequest", PermissionPayload());
        var pending = Store.Load(Session)!;

        Assert.False(pending.IsAnsweredBy(null));
        Assert.False(pending.IsAnsweredBy(Now.AddMilliseconds(-1)));   // entrée antérieure : le tool_use qui a provoqué la demande
        Assert.False(pending.IsAnsweredBy(Now.AddMilliseconds(500)));   // dans la seconde de grâce
        Assert.True(pending.IsAnsweredBy(Now.AddSeconds(2)));           // tool_result ou nouveau message : la session a avancé
    }

    [Fact]
    public void Effacement_explicite_apres_une_reponse()
    {
        Processor().Process("PermissionRequest", PermissionPayload());

        Store.Delete(Session);

        Assert.Null(Store.Load(Session));
        Store.Delete(Session); // sans effet si déjà absent
    }

    [Fact]
    public void Fichiers_anciens_sont_purges()
    {
        Processor().Process("PermissionRequest", PermissionPayload(session: "vieille-session"));
        var file = Path.Combine(PendingStore.DirectoryIn(_dir.Path), "vieille-session.json");
        File.SetLastWriteTimeUtc(file, Now.UtcDateTime.AddDays(-3));

        Processor().Process("PermissionRequest", PermissionPayload());

        Assert.False(File.Exists(file));
        Assert.NotNull(Store.Load(Session));
    }

    // ---- robustesse : jamais d'échec -------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("pas du json")]
    [InlineData("[1,2]")]
    [InlineData("{\"hook_event_name\":\"PermissionRequest\"}")]
    [InlineData("{\"session_id\":\"../../etc/passwd\",\"tool_name\":\"Bash\"}")]
    [InlineData("{\"session_id\":\"a/b\",\"tool_name\":\"Bash\"}")]
    public void Charges_invalides_sont_ignorees_sans_exception_ni_fichier(string json)
    {
        Processor().Process("PermissionRequest", Encoding.UTF8.GetBytes(json));

        Assert.Empty(_notifier.Sent);
        var directory = PendingStore.DirectoryIn(_dir.Path);
        Assert.True(!Directory.Exists(directory) || !Directory.EnumerateFileSystemEntries(directory).Any());
    }

    [Fact]
    public void Evenement_inconnu_est_ignore()
    {
        Processor().Process("Stop", PermissionPayload());

        Assert.Null(Store.Load(Session));
    }

    [Fact]
    public void Notification_qui_echoue_n_empeche_pas_l_ecriture_et_ne_leve_rien()
    {
        Processor(new ThrowingNotifier()).Process("PermissionRequest", PermissionPayload());

        Assert.NotNull(Store.Load(Session));
    }

    [Fact]
    public void Dossier_inutilisable_ne_leve_rien()
    {
        File.WriteAllText(Path.Combine(_dir.Path, "pending"), "je suis un fichier, pas un dossier");

        Processor().Process("PermissionRequest", PermissionPayload()); // ne doit pas lever

        Assert.Null(Store.Load(Session));
        Assert.Single(_notifier.Sent); // la notification part quand même
    }

    // ---- sem hook : sortie vide, code 0, rapide --------------------------------------------------------------------

    [Fact]
    public void Commande_hook_renvoie_0_et_ecrit_l_attente()
    {
        var code = HookRunner.Run("PermissionRequest", new MemoryStream(PermissionPayload()), _dir.Path, _notifier);

        Assert.Equal(0, code);
        Assert.NotNull(Store.Load(Session));
        Assert.Single(_notifier.Sent);
    }

    [Fact]
    public void Commande_hook_respecte_la_preference_notifications()
    {
        new PreferencesStore(_dir.Path).Update(p => p with { Notifications = false });

        HookRunner.Run("PermissionRequest", new MemoryStream(PermissionPayload()), _dir.Path, _notifier);

        Assert.Empty(_notifier.Sent);
        Assert.NotNull(Store.Load(Session));
    }

    [Fact]
    public void Commande_hook_ne_leve_jamais_meme_avec_un_flux_casse()
    {
        Assert.Equal(0, HookRunner.Run("PermissionRequest", new BrokenStream(), _dir.Path, _notifier));
        Assert.Equal(0, HookRunner.Run("PermissionRequest", new MemoryStream(), _dir.Path, new ThrowingNotifier()));
    }

    [Fact]
    public void Lecture_de_stdin_abandonnee_si_le_flux_ne_se_ferme_jamais()
    {
        using var never = new NeverEndingStream(PermissionPayload());
        var started = DateTime.UtcNow;

        var data = BoundedInput.Read(never, TimeSpan.FromMilliseconds(300));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        Assert.Equal(PermissionPayload(), data); // ce qui est arrivé est gardé
    }

    [Fact]
    public void Lecture_de_stdin_bornee_en_taille()
    {
        var data = BoundedInput.Read(new MemoryStream(new byte[100_000]), maxBytes: 10_000);

        Assert.Equal(10_000, data.Length);
    }

    private sealed class BrokenStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("tuyau cassé");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NeverEndingStream(byte[] first) : Stream
    {
        private readonly ManualResetEventSlim _release = new(false);
        private int _served;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_served == 0)
            {
                _served = Math.Min(count, first.Length);
                Array.Copy(first, 0, buffer, offset, _served);
                return _served;
            }
            _release.Wait(TimeSpan.FromSeconds(10)); // personne ne ferme le tuyau
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            _release.Set();
            base.Dispose(disposing);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---- notifications système : commandes par plateforme ---------------------------------------------------------

    [Fact]
    public void Commande_macos_passe_le_texte_en_arguments_sans_shell()
    {
        var command = NotificationCommand.For(NotifyPlatform.MacOS, "Sémaphore · quorum", "permission : Bash `rm -rf \"x\"`", _ => null)!;

        Assert.Equal("osascript", command.FileName);
        Assert.Contains("--", command.Arguments);
        Assert.Equal("permission : Bash `rm -rf \"x\"`", command.Arguments[^2]); // corps et titre en arguments, jamais dans le script
        Assert.Equal("Sémaphore · quorum", command.Arguments[^1]);
        Assert.DoesNotContain("rm -rf", command.Arguments[1]);
    }

    [Fact]
    public void Commande_windows_encode_le_script_et_passe_le_texte_par_l_environnement()
    {
        var command = NotificationCommand.For(NotifyPlatform.Windows, "Titre", "Corps '; calc.exe ;'", _ => null)!;

        Assert.Equal("powershell.exe", command.FileName);
        Assert.Contains("-EncodedCommand", command.Arguments);
        Assert.Equal("Corps '; calc.exe ;'", command.Environment["SEM_NOTIFY_BODY"]);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(command.Arguments[^1]));
        Assert.Contains("ToastNotificationManager", script);
        Assert.DoesNotContain("calc.exe", script);
    }

    [Fact]
    public void Commande_linux_utilise_notify_send_s_il_existe_sinon_rien()
    {
        var with = NotificationCommand.For(NotifyPlatform.Linux, "T", "C", name => name == "notify-send" ? "/usr/bin/notify-send" : null);
        Assert.Equal("/usr/bin/notify-send", with!.FileName);
        Assert.Equal(["-a", "Sémaphore", "--", "T", "C"], with.Arguments);

        Assert.Null(NotificationCommand.For(NotifyPlatform.Linux, "T", "C", _ => null));
    }

    [Fact]
    public void Texte_de_notification_est_nettoye_et_borne()
    {
        var command = NotificationCommand.For(NotifyPlatform.Linux, "T\u001b[31m", new string('a', 1000), _ => "/x")!;

        Assert.DoesNotContain('\u001b', command.Arguments[^2]);
        Assert.True(command.Arguments[^1].Length <= 240);
    }

    [Fact]
    public void Notifier_systeme_ne_leve_jamais_et_lance_la_commande_construite()
    {
        var launched = new List<NotificationCommand>();
        new SystemNotifier(NotifyPlatform.MacOS, _ => null, launched.Add).Notify("T", "C");
        Assert.Single(launched);

        new SystemNotifier(NotifyPlatform.MacOS, _ => null, _ => throw new InvalidOperationException("pas de osascript")).Notify("T", "C"); // ne lève pas
        new SystemNotifier(NotifyPlatform.Linux, _ => null, launched.Add).Notify("T", "C"); // pas de notify-send : rien
        Assert.Single(launched);
    }

    // ---- ouverture des liens ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://claude.ai/artifact/8xopzBpuuvfkhEn8jp5AZJ", true)]
    [InlineData("https://claude.ai/public/artifacts/abc-123_def", true)]
    [InlineData("http://claude.ai/artifact/abc123", false)]
    [InlineData("https://claude.ai.evil.com/artifact/abc123", false)]
    [InlineData("https://evil.com/https://claude.ai/artifact/abc", false)]
    [InlineData("https://claude.ai/artifact/abc 123", false)]
    [InlineData("https://claude.ai/artifact/abc\";calc", false)]
    [InlineData("", false)]
    public void Seuls_les_liens_claude_ai_sans_caractere_inattendu_sont_ouverts(string url, bool allowed)
    {
        Assert.Equal(allowed, UrlOpener.IsAllowed(url));
    }

    [Fact]
    public void Ouverture_passe_l_url_au_programme_de_la_plateforme_et_refuse_les_autres()
    {
        var calls = new List<(string Program, string Url)>();
        var opener = new UrlOpener((program, url) => calls.Add((program, url)));

        opener.Open("https://claude.ai/artifact/AAAAAA111111");
        Assert.Equal("https://claude.ai/artifact/AAAAAA111111", Assert.Single(calls).Url);

        Assert.Throws<SemException>(() => opener.Open("https://evil.example/x"));
        Assert.Single(calls);
        Assert.Equal("open", UrlOpener.ProgramFor(windows: false, macOS: true));
        Assert.Equal("explorer.exe", UrlOpener.ProgramFor(windows: true, macOS: false));
        Assert.Equal("xdg-open", UrlOpener.ProgramFor(windows: false, macOS: false));
    }

    [Fact]
    public void Echec_du_lancement_devient_une_erreur_de_sem()
    {
        var opener = new UrlOpener((_, _) => throw new System.ComponentModel.Win32Exception("introuvable"));

        Assert.Throws<SemException>(() => opener.Open("https://claude.ai/artifact/AAAAAA111111"));
    }
}
