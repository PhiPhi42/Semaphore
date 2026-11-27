using System.Net.Sockets;
using System.Text;
using Semaphore.Core;
using Semaphore.Core.Host;
using Semaphore.Core.Pty;
using Semaphore.Core.Terminal;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Host;

/// <summary>Pseudo-terminal simulé dont l'enfant ne lit plus son entrée : toute écriture bloque jusqu'à l'arrêt.</summary>
internal sealed class StuckPty : IPseudoTerminal
{
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _release = new(false);

    public StuckPty()
    {
        Output = new GatedStream(_release, writes: false);
        Input = new GatedStream(_release, writes: true);
    }

    public int Pid => 4242;
    public Stream Output { get; }
    public Stream Input { get; }
    public bool HasExited => _exit.Task.IsCompleted;
    public Task<int> WaitForExitAsync() => _exit.Task;

    public void Resize(int cols, int rows)
    {
    }

    public void Kill()
    {
        _exit.TrySetResult(137);
        _release.Set();
    }

    public void Dispose() => Kill();

    private sealed class GatedStream(ManualResetEventSlim release, bool writes) : Stream
    {
        public override bool CanRead => !writes;
        public override bool CanWrite => writes;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            release.Wait();
            return 0;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            release.Wait();
            throw new IOException("terminal fermé");
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>Cas limites de l'hôte : relances concurrentes, client lent, écriture bloquée, attache remplacée, requêtes démesurées, dossiers non sûrs.</summary>
public class HostRobustnessTests
{
    private static bool IsAlive(IPseudoTerminal pty) => !pty.HasExited;

    private static (HostHarness Harness, List<IPseudoTerminal> Created) HarnessCounting()
    {
        var created = new List<IPseudoTerminal>();
        var harness = new HostHarness(configure: o => o with
        {
            PtyFactory = info =>
            {
                var pty = PseudoTerminal.Start(info);
                lock (created) created.Add(pty);
                return pty;
            }
        });
        return (harness, created);
    }

    private static int AliveCount(List<IPseudoTerminal> created)
    {
        lock (created) return created.Count(IsAlive);
    }

    [Fact]
    public void Deux_relances_concurrentes_ne_laissent_qu_un_seul_enfant_vivant()
    {
        var (harness, created) = HarnessCounting();
        using var _h = harness;
        var target = harness.Backend.Create(harness.Spec("relance"));
        var id = harness.Backend.List().Single().Id;

        var first = Task.Run(() => harness.Backend.Restart(id));
        var second = Task.Run(() => harness.Backend.Restart(id));
        WaitAll(first, second);

        TextCollector.Eventually(() => AliveCount(created) == 1, "un seul enfant vivant après deux relances");
        var session = harness.Backend.List().Single();
        Assert.False(session.Exited);
        Assert.Equal(target, session.Target);
        lock (created) Assert.Equal(3, created.Count); // l'original et une création par relance
        lock (created) Assert.Equal(session.Pid, created.Single(IsAlive).Pid);
    }

    [Fact]
    public void Une_relance_concurrente_d_une_fermeture_ne_laisse_aucun_enfant()
    {
        var (harness, created) = HarnessCounting();
        using var _h = harness;
        var target = harness.Backend.Create(harness.Spec("ferme"));
        var id = harness.Backend.List().Single().Id;

        var restart = Task.Run(() =>
        {
            try
            {
                harness.Backend.Restart(id);
            }
            catch (SemException)
            {
                // fermée entre-temps : attendu
            }
        });
        var close = Task.Run(() => harness.Backend.Close(target));
        WaitAll(restart, close);

        Assert.Empty(harness.Backend.List());
        TextCollector.Eventually(() => AliveCount(created) == 0, "plus aucun enfant vivant");
    }

    [Fact]
    public void Un_client_qui_ne_lit_plus_est_deconnecte_sans_gener_la_session_ni_les_autres_clients()
    {
        // Seuil de 256 Ko : assez bas pour couper le client qui ne lit plus, assez haut pour ne pas couper le second client (attaché en pleine inondation, sous ConPTY).
        using var harness = new HostHarness(configure: o => o with { MaxQueuedBytes = 256 * 1024, SendTimeout = TimeSpan.FromSeconds(60) });
        var target = harness.Backend.Create(harness.Spec("inonde"));
        var id = harness.Backend.List().Single().Id;
        using var slow = harness.Client.Open(autoStart: false);
        slow.Send(new HostRequest { Op = HostOps.Attach, Target = target });
        Assert.True(slow.ReadResponse().Ok); // puis il ne lit plus rien

        harness.Backend.WriteLine(id, "flood 16000"); // ~1,6 Mo de sortie : bien au-delà du seuil (256 Ko) et des tampons de la socket
        TextCollector.Eventually(() => !harness.Client.Call(new HostRequest { Op = HostOps.List }).Sessions!.Single().Attached, "client lent détaché");

        // La session et les autres clients n'ont rien vu : un autre terminal s'attache et dialogue normalement.
        using var other = harness.Client.Open(autoStart: false);
        other.Send(new HostRequest { Op = HostOps.Attach, Target = target });
        Assert.True(other.ReadResponse().Ok);
        var output = TextCollector.FromChannel(other);
        harness.Backend.WriteLine(id, "apres");
        output.WaitFor("GOT:apres");
        Assert.False(harness.Backend.List().Single().Exited);

        // Le client lent, s'il lit enfin, apprend pourquoi il a été coupé.
        slow.ReceiveTimeout = TimeSpan.FromSeconds(30);
        var told = false;
        while (!told && slow.ReadFrame() is { } frame)
            told = frame.Type == FrameType.Event && HostChannel.ParseEvent(frame).Kind == HostEvent.Slow;
        Assert.True(told);
    }

    [Fact]
    public void Une_ecriture_bloquee_dans_une_session_repond_par_une_erreur_sans_figer_l_hote()
    {
        using var harness = new HostHarness(configure: o => o with { PtyFactory = _ => new StuckPty(), InputDeadline = TimeSpan.FromMilliseconds(300) });
        var target = harness.Backend.Create(harness.Spec("bloquee"));

        var failure = Assert.Throws<SemException>(() => harness.Backend.WriteLine(target, "bonjour"));
        var raw = Assert.Throws<SemException>(() => harness.Backend.Write(target, "x"u8));

        Assert.Contains("bloquée", failure.Message);
        Assert.Contains("bloquée", raw.Message);
        Assert.Single(harness.Backend.List()); // l'hôte répond toujours
        harness.Backend.Close(target); // et la fermeture libère l'écriture bloquée
    }

    [Fact]
    public void Une_attache_remplacee_ne_peut_plus_ecrire_dans_la_session()
    {
        using var harness = new HostHarness();
        var target = harness.Backend.Create(harness.Spec("remplacee"));
        using var old = harness.Client.Open(autoStart: false);
        old.Send(new HostRequest { Op = HostOps.Attach, Target = target });
        Assert.True(old.ReadResponse().Ok);
        var oldOutput = TextCollector.FromChannel(old);
        using var current = harness.Client.Open(autoStart: false);
        current.Send(new HostRequest { Op = HostOps.Attach, Target = target });
        Assert.True(current.ReadResponse().Ok);
        var currentOutput = TextCollector.FromChannel(current);
        oldOutput.WaitForEvent(HostEvent.Replaced);

        old.SendInput("intrus\r"u8);
        Thread.Sleep(300); // laisse l'hôte traiter (ou ignorer) la trame
        current.SendInput("legitime\r"u8);

        currentOutput.WaitFor("GOT:legitime");
        Assert.DoesNotContain("GOT:intrus", currentOutput.Text);
    }

    [Fact]
    public void Une_requete_demesuree_coupe_la_connexion_sans_atteindre_l_hote()
    {
        using var harness = new HostHarness();
        using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            socket.Connect(new UnixDomainSocketEndPoint(harness.SocketPath));
            var header = new byte[] { 0, 0x20, 0, 0, (byte)FrameType.Request }; // 2 Mo annoncés, plafond des requêtes : 1 Mo
            socket.Send(header);
            socket.ReceiveTimeout = (int)TextCollector.DefaultTimeout.TotalMilliseconds;
            Assert.Equal(0, socket.Receive(new byte[16])); // l'hôte a fermé
        }

        Assert.True(harness.Client.Call(new HostRequest { Op = HostOps.Ping }).Ok);
    }

    [Fact]
    public void La_lecture_d_une_trame_respecte_le_plafond_donne_et_se_fait_par_blocs()
    {
        var big = new byte[300_000];
        new Random(7).NextBytes(big);
        using var stream = new MemoryStream();
        HostProtocol.WriteFrame(stream, FrameType.Output, big);
        stream.Position = 0;

        Assert.Throws<HostProtocolException>(() => HostProtocol.ReadFrame(stream, maxPayload: 1000));
        stream.Position = 0;
        Assert.Equal(big, HostProtocol.ReadFrame(stream)!.Value.Payload);

        // Longueur annoncée sans les octets : erreur de protocole, sans allocation de la taille annoncée.
        var truncated = new byte[] { 0, 0x0F, 0, 0, (byte)FrameType.Request, 1, 2, 3 };
        Assert.Throws<HostProtocolException>(() => HostProtocol.ReadFrame(new MemoryStream(truncated)));
    }

    [UnixFact]
    public void Un_dossier_de_socket_non_sur_est_refuse_avant_toute_connexion()
    {
        if (OperatingSystem.IsWindows()) return;
        using var harness = new HostHarness();
        var client = new HostClient(harness.SocketPath, verifySocket: true);

        File.SetUnixFileMode(harness.Dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var wrongMode = Assert.Throws<SemException>(() => client.TryCall(new HostRequest { Op = HostOps.Ping }));
        File.SetUnixFileMode(harness.Dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Assert.Contains("700", wrongMode.Message);
        Assert.True(client.Call(new HostRequest { Op = HostOps.Ping }).Ok); // 0700, à nous, vraie socket : accepté
    }

    [UnixFact]
    public void Un_lien_symbolique_ou_des_droits_larges_sont_refuses_pour_le_dossier_de_repli()
    {
        if (OperatingSystem.IsWindows()) return;
        var real = TestChild.NewTempDir();
        var link = Path.Combine(TestChild.NewTempDir(), "lien");
        File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateSymbolicLink(link, real);

        Assert.Contains("lien symbolique", Assert.Throws<SemException>(() => PrivateDirectory.VerifyDirectory(link)).Message);
        PrivateDirectory.VerifyDirectory(real); // en 0700 et à nous
        File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        Assert.Contains("700", Assert.Throws<SemException>(() => PrivateDirectory.VerifyDirectory(real)).Message);
        // Ensure crée en 0700 un dossier absent, et refuse de « corriger » un dossier partagé quand tighten est faux.
        var created = Path.Combine(TestChild.NewTempDir(), "neuf");
        PrivateDirectory.Ensure(created, tighten: false);
        PrivateDirectory.VerifyDirectory(created);
        Assert.Throws<SemException>(() => PrivateDirectory.Ensure(real, tighten: false));
    }

    [Fact]
    public void L_ecriture_des_preferences_est_atomique_un_lecteur_ne_voit_jamais_un_fichier_tronque()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Combine("cfg"), "prefs.json");
        var store = new PreferencesStore(dir.Combine("cfg"));
        store.Save(new UserPreferences(DensityMode.Compact, BackendKind.Native));

        var writing = true;
        var reader = Task.Run(() =>
        {
            var reads = 0;
            while (Volatile.Read(ref writing) || reads < 50)
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(file)); // un fichier tronqué lèverait JsonException
                    Assert.Equal(System.Text.Json.JsonValueKind.Object, doc.RootElement.ValueKind);
                    reads++;
                }
                catch (IOException)
                {
                    // remplacement en cours sous Windows : on réessaie
                }
            }
        });
        for (var i = 0; i < 200; i++) store.Save(new UserPreferences(i % 2 == 0 ? DensityMode.Roomy : DensityMode.Compact, BackendKind.Native));
        Volatile.Write(ref writing, false);
        WaitAll(reader);

        Assert.Equal(BackendKind.Native, store.Load().Backend);
        Assert.Equal(["prefs.json"], Directory.GetFiles(dir.Combine("cfg")).Select(Path.GetFileName)); // aucun temporaire ne traîne
    }

    [Fact]
    public void Un_script_cmd_refuse_les_arguments_que_cmd_interpreterait()
    {
        const string Cmd = "C:\\npm\\claude.cmd";
        string[] ComSpec = ["claude"];

        Assert.Equal("cmd.exe", WindowsCommandLine.Build(Cmd, [.. ComSpec, "a & b", "x y"], null).Application); // entre guillemets : sûr
        foreach (var unsafeArgument in new[] { "a&b", "a|b", "a>b", "a^b", "100%", "oh!", "dit \"non\"", "(x)" })
            Assert.Throws<SemException>(() => WindowsCommandLine.Build(Cmd, [.. ComSpec, unsafeArgument], null));
        // un .exe n'a pas cette limite
        Assert.Equal("C:\\claude.exe", WindowsCommandLine.Build("C:\\claude.exe", [.. ComSpec, "a&b"], null).Application);
    }

    private static void WaitAll(params Task[] tasks)
    {
        if (!Task.WaitAll(tasks, TextCollector.DefaultTimeout)) Assert.Fail("Les opérations concurrentes ne se sont pas terminées à temps.");
    }
}
