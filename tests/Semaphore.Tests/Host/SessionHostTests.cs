using System.Diagnostics;
using Semaphore.Core;
using Semaphore.Core.Host;
using Semaphore.Core.Terminal;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Host;

/// <summary>Hôte réel dans le processus de test (socket, pseudo-terminaux, faux programme console) et backend natif client.</summary>
public class SessionHostTests
{
    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public void Une_session_creee_est_listee_avec_son_pid_reel_et_sa_commande()
    {
        using var harness = new HostHarness();

        var target = harness.Backend.Create(harness.Spec("Mon jeu"));
        var session = Assert.Single(harness.Backend.List());

        Assert.Equal("sem:1", target);
        Assert.Equal(target, session.Target);
        Assert.Equal("sem", session.Group);
        Assert.Equal(1, session.Position);
        Assert.Equal("Mon jeu", session.Title);
        Assert.True(IsAlive(session.Pid));
        Assert.Equal("dotnet", session.ForegroundCommand); // exécutable de l'enfant, sans chemin ni extension
        Assert.Contains("Semaphore.TestChild.dll", session.StartCommand);
        Assert.Equal(harness.Dir, session.WorkingDirectory);
        Assert.False(session.Exited);
        Assert.Null(session.Role);
        Assert.True(harness.Backend.GroupExists("sem"));
        Assert.False(harness.Backend.GroupExists("autre"));
    }

    [Fact]
    public void Les_rangs_se_distribuent_a_partir_de_1_et_le_rang_0_est_reserve_au_tableau_de_bord()
    {
        using var harness = new HostHarness();

        var first = harness.Backend.Create(harness.Spec("a"));
        var second = harness.Backend.Create(harness.Spec("b"));
        var dashboard = harness.Backend.Create(harness.Spec("tableau", position: 0));
        var other = harness.Backend.Create(harness.Spec("c", group: "autre"));

        Assert.Equal(["sem:1", "sem:2", "sem:0", "autre:1"], [first, second, dashboard, other]);
        Assert.Equal(["autre:1", "sem:0", "sem:1", "sem:2"], harness.Backend.List().Select(s => s.Target));
        var taken = Assert.Throws<SemException>(() => harness.Backend.Create(harness.Spec("d", position: 2)));
        Assert.Contains("rang 2", taken.Message);
    }

    [Fact]
    public void Move_deplace_une_session_vers_un_rang_libre_et_refuse_un_rang_pris()
    {
        using var harness = new HostHarness();
        harness.Backend.Create(harness.Spec("a"));
        harness.Backend.Create(harness.Spec("b"));

        harness.Backend.Move("sem:1", "sem:5");
        var taken = Assert.Throws<SemException>(() => harness.Backend.Move("sem:2", "sem:5"));
        harness.Backend.Move("sem:5", "sem:5"); // sans effet

        Assert.Equal(["sem:2", "sem:5"], harness.Backend.List().Select(s => s.Target));
        Assert.Contains("rang 5", taken.Message);
        Assert.Throws<SemException>(() => harness.Backend.Move("sem:2", "n'importe quoi"));
        Assert.Throws<SemException>(() => harness.Backend.Move("sem:9", "sem:3"));
    }

    [Fact]
    public void Titre_et_metadonnees_sont_memorises_et_nettoyes()
    {
        using var harness = new HostHarness();
        var target = harness.Backend.Create(harness.Spec("a"));

        harness.Backend.Rename(target, "Nouveau\u001b[31m titre");
        harness.Backend.SetMetadata(target, HostedMetadata.DisplayName, "Mon nom");
        harness.Backend.SetMetadata(target, HostedMetadata.DisplayNameSince, "1700000000000");
        harness.Backend.SetMetadata(target, HostedMetadata.AttachId, "job-1");
        harness.Backend.SetMetadata(target, HostedMetadata.SessionId, "sess-1");
        harness.Backend.SetMetadata(target, HostedMetadata.Role, HostedSessionExtensions.DashboardRoleFor("0.8.0"));
        var session = harness.Backend.List().Single();

        Assert.Equal("Nouveau [31m titre", session.Title);
        Assert.Equal("Mon nom", session.DisplayName);
        Assert.Equal(1700000000000, session.DisplayNameSince);
        Assert.Equal("job-1", session.AttachId);
        Assert.Equal("sess-1", session.SessionId);
        Assert.True(session.IsDashboard());
        Assert.Empty(harness.Backend.SessionsOnly());
    }

    [Fact]
    public void WriteLine_tape_le_texte_et_valide_et_Write_envoie_les_octets_bruts()
    {
        using var harness = new HostHarness();
        var (target, session, output, channel) = harness.CreateAttached();
        using var guard = channel;

        harness.Backend.WriteLine(session.Id, "bonjour\r\nle monde");
        output.WaitFor("GOT:bonjour le monde");
        harness.Backend.Write(session.Id, "brut\r"u8);
        output.WaitFor("GOT:brut");
        harness.Backend.WriteLine(target, "par la cible"); // la cible désigne la session comme l'identifiant
        output.WaitFor("GOT:par la cible");

        Assert.Equal("Le message est vide.", Assert.Throws<SemException>(() => harness.Backend.WriteLine(session.Id, " \u001b ")).Message);
        Assert.Throws<SemException>(() => harness.Backend.WriteLine("s999", "x"));
    }

    // Ctrl+U vide la ligne en cours dans un terminal en mode ligne (Unix) ; la console Windows ne le fait pas.
    [UnixFact]
    public void WriteLine_avec_effacement_vide_d_abord_la_saisie()
    {
        using var harness = new HostHarness();
        var (_, session, output, channel) = harness.CreateAttached();
        using var guard = channel;

        harness.Backend.Write(session.Id, "abc"u8); // saisie en cours, non validée
        harness.Backend.WriteLine(session.Id, "xyz", clearInputFirst: true);

        output.WaitFor("GOT:xyz");
        Assert.DoesNotContain("GOT:abcxyz", output.Text);
    }

    [Fact]
    public void Resize_est_percu_par_l_enfant()
    {
        using var harness = new HostHarness();
        var (_, session, output, channel) = harness.CreateAttached(); // l'attache a fixé 100x30
        using var guard = channel;

        harness.Backend.WriteLine(session.Id, "size");
        output.WaitFor("SIZE 100x30");
        harness.Backend.Resize(session.Id, 90, 25);
        TextCollector.Eventually(() =>
        {
            harness.Backend.WriteLine(session.Id, "size");
            Thread.Sleep(100);
            return output.Text.Contains("SIZE 90x25", StringComparison.Ordinal);
        }, "SIZE 90x25");
        Assert.Throws<SemException>(() => harness.Backend.Resize(session.Id, 0, 10));
    }

    [Fact]
    public void Une_session_terminee_reste_listee_puis_Restart_la_relance_avec_un_nouveau_pid()
    {
        using var harness = new HostHarness();
        var (target, session, output, channel) = harness.CreateAttached();
        using var guard = channel;
        harness.Backend.SetMetadata(target, HostedMetadata.DisplayName, "garde");

        harness.Backend.WriteLine(session.Id, "exit 3");
        var ended = output.WaitForEvent(HostEvent.Exited);
        var listed = harness.Backend.List().Single();

        Assert.Equal(3, ended.ExitCode);
        Assert.True(listed.Exited);
        Assert.Equal(session.Id, listed.Id);
        Assert.Equal(session.Pid, listed.Pid); // le dernier pid reste affiché
        Assert.Contains("terminée", Assert.Throws<SemException>(() => harness.Backend.WriteLine(session.Id, "x")).Message);

        harness.Backend.Restart(session.Id);
        var restarted = harness.Backend.List().Single();

        Assert.False(restarted.Exited);
        Assert.NotEqual(session.Pid, restarted.Pid);
        Assert.True(IsAlive(restarted.Pid));
        Assert.Equal(session.Id, restarted.Id);
        Assert.Equal(target, restarted.Target);
        Assert.Equal("garde", restarted.DisplayName); // le classement et les métadonnées survivent à la relance

        using var second = harness.Client.Open(autoStart: false);
        second.Send(new HostRequest { Op = HostOps.Attach, Target = target });
        Assert.True(second.ReadResponse().Ok);
        var secondOutput = TextCollector.FromChannel(second);
        harness.Backend.WriteLine(session.Id, "encore");
        secondOutput.WaitFor("GOT:encore");
    }

    [Fact]
    public void Restart_arrete_aussi_une_session_encore_en_vie()
    {
        using var harness = new HostHarness();
        var (_, session, _, channel) = harness.CreateAttached();
        using var guard = channel;

        harness.Backend.Restart(session.Id);

        var restarted = harness.Backend.List().Single();
        Assert.NotEqual(session.Pid, restarted.Pid);
        Assert.False(restarted.Exited);
        TextCollector.Eventually(() => !IsAlive(session.Pid), "ancien processus arrêté");
    }

    [Fact]
    public void Close_arrete_l_enfant_et_retire_la_session()
    {
        using var harness = new HostHarness();
        var (target, session, output, channel) = harness.CreateAttached();
        using var guard = channel;

        harness.Backend.Close(target);

        Assert.Empty(harness.Backend.List());
        output.WaitForEvent(HostEvent.Closed);
        TextCollector.Eventually(() => !IsAlive(session.Pid), "enfant arrêté");
        Assert.Throws<SemException>(() => harness.Backend.Close(target));
    }

    [Fact]
    public void Une_seule_attache_par_session_la_nouvelle_remplace_l_ancienne()
    {
        using var harness = new HostHarness();
        var (target, _, firstOutput, first) = harness.CreateAttached();
        using var guard = first;

        using var second = harness.Client.Open(autoStart: false);
        second.Send(new HostRequest { Op = HostOps.Attach, Target = target });
        Assert.True(second.ReadResponse().Ok);
        var secondOutput = TextCollector.FromChannel(second);
        firstOutput.WaitForEvent(HostEvent.Replaced);

        // L'entrée de la nouvelle attache arrive à la session, et seule elle reçoit la sortie.
        second.SendInput("depuis la deuxieme\r"u8);
        secondOutput.WaitFor("GOT:depuis la deuxieme");
        Assert.DoesNotContain("GOT:depuis la deuxieme", firstOutput.Text);
    }

    [Fact]
    public void Detach_arrete_le_flux_de_sortie_et_une_session_terminee_signale_sa_fin_a_l_attache()
    {
        using var harness = new HostHarness();
        var (target, session, output, channel) = harness.CreateAttached();
        using var guard = channel;

        channel.Send(new HostRequest { Op = HostOps.Detach });
        TextCollector.Eventually(() => !harness.Client.Call(new HostRequest { Op = HostOps.List }).Sessions!.Single().Attached, "détachement pris en compte");
        harness.Backend.WriteLine(session.Id, "apres detachement");
        harness.Backend.WriteLine(session.Id, "exit 4");
        TextCollector.Eventually(() => harness.Backend.List().Single().Exited, "session terminée");

        Assert.DoesNotContain("apres detachement", output.Text);
        using var late = harness.Client.Open(autoStart: false);
        late.Send(new HostRequest { Op = HostOps.Attach, Target = target });
        Assert.True(late.ReadResponse().Ok);
        Assert.Equal(4, TextCollector.FromChannel(late).WaitForEvent(HostEvent.Exited).ExitCode);
    }

    [Fact]
    public void Une_version_de_protocole_differente_est_refusee_clairement()
    {
        using var harness = new HostHarness();

        var response = harness.Client.TryCall(new HostRequest { V = HostProtocol.Version + 1, Op = HostOps.List });

        Assert.False(response!.Ok);
        Assert.Equal(HostProtocol.VersionMismatchCode, response.Code);
        Assert.Equal(HostProtocol.Version, response.V);
        Assert.Contains("incompatible", response.Error);
    }

    [Fact]
    public void Ping_donne_la_version_de_l_hote_et_son_pid()
    {
        using var harness = new HostHarness();

        var response = harness.Client.Call(new HostRequest { Op = HostOps.Ping });

        Assert.Equal("test", response.HostVersion);
        Assert.Equal(Environment.ProcessId, response.HostPid);
        Assert.True(harness.Backend.IsAvailable);
    }

    [Fact]
    public void Les_requetes_invalides_sont_refusees_sans_toucher_l_hote_ni_les_autres_sessions()
    {
        using var harness = new HostHarness();
        var target = harness.Backend.Create(harness.Spec("survivante"));

        Assert.Contains("inconnue", harness.Client.TryCall(new HostRequest { Op = "nimporte" })!.Error);
        Assert.Contains("base64", harness.Client.TryCall(new HostRequest { Op = HostOps.Write, Target = target, Data = "***" })!.Error);
        Assert.Throws<SemException>(() => harness.Backend.Create(new HostedSessionSpec("sem", "x", harness.Dir, [])));
        Assert.Contains("introuvable", Assert.Throws<SemException>(() =>
            harness.Backend.Create(new HostedSessionSpec("sem", "x", harness.Dir, ["commande-qui-n-existe-pas-sem"]))).Message);
        Assert.Throws<SemException>(() =>
            harness.Backend.Create(new HostedSessionSpec("sem", "x", Path.Combine(harness.Dir, "absent"), TestChild.Command())));
        Assert.Throws<SemException>(() => harness.Backend.SetMetadata(target, (HostedMetadata)99, "x"));

        // Trames corrompues : la connexion est coupée, l'hôte continue de servir.
        using (var garbage = harness.Client.Open(autoStart: false))
        {
            garbage.Send(new HostRequest { Op = HostOps.Ping });
            garbage.ReadResponse();
            garbage.SendInput([1, 2, 3]); // Input sans attache : ignoré
        }
        using (var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
        {
            socket.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(harness.SocketPath));
            socket.Send([0xFF, 0xFF, 0xFF, 0xFF, 0x01]);
        }

        Assert.Equal(target, Assert.Single(harness.Backend.List()).Target);
        Assert.True(harness.Client.Call(new HostRequest { Op = HostOps.Ping }).Ok);
    }

    [Fact]
    public void Sans_hote_la_liste_est_vide_sans_le_demarrer_et_les_actions_echouent_clairement()
    {
        var socket = Path.Combine(TestChild.NewTempDir(), "absent.sock");
        var launched = false;
        var backend = new NativeSessionBackend(new HostClient(socket, () => launched = true));

        Assert.Empty(backend.List());
        Assert.False(backend.GroupExists("sem"));
        Assert.False(launched); // lister ne démarre jamais l'hôte
        Assert.True(backend.IsAvailable); // il saura le démarrer à la création
        Assert.Contains("ne répond pas", Assert.Throws<SemException>(() => backend.Close("sem:1")).Message);
        Assert.False(launched);
        Assert.False(new NativeSessionBackend(new HostClient(socket)).IsAvailable);
    }

    [Fact]
    public void Go_et_Detach_ne_sont_pas_encore_disponibles()
    {
        using var harness = new HostHarness();

        Assert.Contains("W3", Assert.Throws<SemException>(() => harness.Backend.Go("sem:1")).Message);
        Assert.Contains("W3", Assert.Throws<SemException>(() => harness.Backend.Detach()).Message);
        harness.Backend.ConfigureChrome("sem", "Ctrl+b 0"); // sans objet, sans erreur
    }

    [Fact]
    public void L_hote_s_arrete_apres_l_inactivite_seulement_quand_plus_aucune_session_ne_reste()
    {
        using var harness = new HostHarness(idle: TimeSpan.FromSeconds(1));
        var target = harness.Backend.Create(harness.Spec("occupe"));

        Thread.Sleep(2500); // une session garde l'hôte en vie
        Assert.False(harness.Host.Stopped.IsCompleted);
        Assert.Single(harness.Backend.List());

        harness.Backend.Close(target);
        harness.WaitStopped();
        Assert.False(File.Exists(harness.SocketPath));
        Assert.False(HostClient.CanConnect(harness.SocketPath));
    }

    [Fact]
    public void Shutdown_arrete_l_hote_et_ses_sessions()
    {
        using var harness = new HostHarness();
        var pid = (harness.Backend.Create(harness.Spec("a")), harness.Backend.List().Single().Pid).Pid;

        harness.Backend.ShutdownHost();

        harness.WaitStopped();
        TextCollector.Eventually(() => !IsAlive(pid), "enfant arrêté avec l'hôte");
        Assert.Empty(harness.Backend.List());
    }

    [Fact]
    public void Un_second_hote_sur_la_meme_socket_est_refuse_et_un_fichier_perime_est_remplace()
    {
        using var harness = new HostHarness();
        var duplicate = new SessionHost(new HostOptions(harness.SocketPath));

        Assert.Contains("répond déjà", Assert.Throws<SemException>(duplicate.Start).Message);

        var stale = Path.Combine(harness.Dir, "perime.sock");
        File.WriteAllText(stale, "reste d'un hôte tombé");
        using var replacement = new SessionHost(new HostOptions(stale));
        replacement.Start();
        Assert.True(HostClient.CanConnect(stale));
    }

    [UnixFact]
    public void La_socket_est_reservee_a_l_utilisateur()
    {
        using var harness = new HostHarness();

        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(harness.SocketPath));
    }

    [Fact]
    public void Plusieurs_sessions_vivent_ensemble_et_une_defaillance_n_atteint_pas_les_autres()
    {
        using var harness = new HostHarness();
        var (_, one, oneOutput, oneChannel) = harness.CreateAttached("un");
        using var _1 = oneChannel;
        var (_, two, twoOutput, twoChannel) = harness.CreateAttached("deux");
        using var _2 = twoChannel;

        harness.Backend.WriteLine(one.Id, "exit 1");
        oneOutput.WaitForEvent(HostEvent.Exited);
        harness.Backend.WriteLine(two.Id, "toujours la");

        twoOutput.WaitFor("GOT:toujours la");
        var sessions = harness.Backend.List();
        Assert.True(sessions.Single(s => s.Id == one.Id).Exited);
        Assert.False(sessions.Single(s => s.Id == two.Id).Exited);
    }
}
