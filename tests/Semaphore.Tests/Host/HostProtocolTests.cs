using System.Text;
using System.Text.Json;
using Semaphore.Core.Host;
using Semaphore.Core.Pty;

namespace Semaphore.Tests.Host;

public class HostProtocolTests
{
    private static byte[] Written(FrameType type, byte[] payload)
    {
        using var stream = new MemoryStream();
        HostProtocol.WriteFrame(stream, type, payload);
        return stream.ToArray();
    }

    [Fact]
    public void Une_trame_porte_sa_longueur_en_grand_boutiste_puis_son_type_puis_sa_charge()
    {
        var bytes = Written(FrameType.Output, [1, 2, 3]);

        Assert.Equal(new byte[] { 0, 0, 0, 3, 0x10, 1, 2, 3 }, bytes);
    }

    [Fact]
    public void Une_trame_ecrite_est_relue_a_l_identique_y_compris_vide_et_binaire()
    {
        using var stream = new MemoryStream();
        var binary = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        HostProtocol.WriteFrame(stream, FrameType.Input, binary);
        HostProtocol.WriteFrame(stream, FrameType.Event, []);
        stream.Position = 0;

        var first = HostProtocol.ReadFrame(stream);
        var second = HostProtocol.ReadFrame(stream);

        Assert.Equal(FrameType.Input, first!.Value.Type);
        Assert.Equal(binary, first.Value.Payload);
        Assert.Equal(FrameType.Event, second!.Value.Type);
        Assert.Empty(second.Value.Payload);
        Assert.Null(HostProtocol.ReadFrame(stream)); // fin propre entre deux trames
    }

    [Fact]
    public void Une_trame_tronquee_est_une_erreur_de_protocole()
    {
        var bytes = Written(FrameType.Response, [1, 2, 3, 4]);

        Assert.Throws<HostProtocolException>(() => HostProtocol.ReadFrame(new MemoryStream(bytes[..3]))); // en-tête incomplet
        Assert.Throws<HostProtocolException>(() => HostProtocol.ReadFrame(new MemoryStream(bytes[..7]))); // charge incomplète
    }

    [Fact]
    public void Une_longueur_excessive_ou_un_type_inconnu_sont_refuses_sans_allouer()
    {
        var huge = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 1 };
        var unknown = new byte[] { 0, 0, 0, 0, 0x7F };

        Assert.Throws<HostProtocolException>(() => HostProtocol.ReadFrame(new MemoryStream(huge)));
        Assert.Throws<HostProtocolException>(() => HostProtocol.ReadFrame(new MemoryStream(unknown)));
        Assert.Throws<HostProtocolException>(() =>
            HostProtocol.WriteFrame(new MemoryStream(), FrameType.Output, new byte[HostProtocol.MaxPayload + 1]));
    }

    [Fact]
    public void Les_messages_json_sont_en_camel_case_sans_champs_vides_et_portent_la_version()
    {
        var json = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(
            new HostRequest { Op = HostOps.WriteLine, Target = "sem:1", Text = "bonjour", ClearInput = true }, HostJson.Default.HostRequest));

        Assert.Equal("{\"v\":1,\"op\":\"writeLine\",\"target\":\"sem:1\",\"text\":\"bonjour\",\"clearInput\":true}", json);
    }

    [Fact]
    public void Une_requete_et_une_reponse_font_l_aller_retour_json()
    {
        var request = new HostRequest
        {
            Op = HostOps.Create, Group = "sem", Title = "Jeu", Cwd = "/tmp", Command = ["claude", "--resume", "a b"],
            Env = new() { ["PATH"] = "/bin" }, Position = 0, Cols = 120, Rows = 40
        };
        var response = new HostResponse
        {
            Ok = true,
            Sessions = [new HostSessionInfo { Id = "s1", Target = "sem:1", Pid = 42, Exited = true, ExitCode = 3, Metadata = new() { ["Role"] = "dashboard" } }]
        };

        var request2 = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(request, HostJson.Default.HostRequest), HostJson.Default.HostRequest)!;
        var response2 = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(response, HostJson.Default.HostResponse), HostJson.Default.HostResponse)!;

        Assert.Equal(["claude", "--resume", "a b"], request2.Command);
        Assert.Equal(0, request2.Position);
        Assert.Equal("/bin", request2.Env!["PATH"]);
        Assert.Equal(HostProtocol.Version, response2.V);
        var info = Assert.Single(response2.Sessions!);
        Assert.Equal((42, true, 3), (info.Pid, info.Exited, info.ExitCode));
        Assert.Equal("dashboard", info.Metadata["Role"]);
    }

    [Fact]
    public void Le_chemin_de_socket_trop_long_est_replace_dans_un_dossier_temporaire_court()
    {
        var shortPaths = HostPaths.For(Path.Combine(Path.GetTempPath(), "sem-court"));
        var longDir = Path.Combine(Path.GetTempPath(), new string('d', 120));
        var longPaths = HostPaths.For(longDir);

        Assert.Equal(Path.Combine(shortPaths.Root, "host.sock"), shortPaths.SocketPath);
        // Sous Unix : $XDG_RUNTIME_DIR s'il existe, sinon /tmp/sem-<uid>/ (jamais un nom prévisible et partagé) ; sous Windows : dossier temporaire de l'utilisateur.
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var expectedFolder = OperatingSystem.IsWindows() ? Path.GetTempPath()
            : !string.IsNullOrEmpty(runtime) && Directory.Exists(runtime) ? runtime : "/tmp/sem-";
        Assert.StartsWith(expectedFolder, longPaths.SocketPath);
        Assert.True(Encoding.UTF8.GetByteCount(longPaths.SocketPath) < 100);
        Assert.Equal(longPaths.SocketPath, HostPaths.For(longDir).SocketPath); // stable
        Assert.Equal(Path.Combine(longPaths.Root, "host.log"), longPaths.LogFile);
    }

    [Theory]
    [InlineData("simple", "simple")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("", "\"\"")]
    [InlineData("dit \"oui\"", "\"dit \\\"oui\\\"\"")]
    [InlineData("C:\\dossier avec espace\\", "\"C:\\dossier avec espace\\\\\"")]
    [InlineData("C:\\sans\\espace", "C:\\sans\\espace")]
    public void Les_arguments_sont_proteges_pour_la_ligne_de_commande_windows(string argument, string expected) =>
        Assert.Equal(expected, WindowsCommandLine.Quote(argument));

    [Fact]
    public void Un_script_cmd_passe_par_l_interpreteur_et_un_exe_est_lance_directement()
    {
        var (exeApp, exeLine) = WindowsCommandLine.Build("C:\\Program Files\\claude.exe", ["claude", "--resume", "x y"], "C:\\Windows\\System32\\cmd.exe");
        var (cmdApp, cmdLine) = WindowsCommandLine.Build("C:\\npm\\claude.cmd", ["claude", "x y"], "C:\\Windows\\System32\\cmd.exe");

        Assert.Equal("C:\\Program Files\\claude.exe", exeApp);
        Assert.Equal("claude --resume \"x y\"", exeLine);
        Assert.Equal("C:\\Windows\\System32\\cmd.exe", cmdApp);
        Assert.Equal("C:\\Windows\\System32\\cmd.exe /d /s /c \"C:\\npm\\claude.cmd \"x y\"\"", cmdLine);
    }

    [Fact]
    public void Le_bloc_d_environnement_est_trie_et_double_nul_termine()
    {
        var block = WindowsCommandLine.EnvironmentBlock(new Dictionary<string, string> { ["b"] = "2", ["A"] = "1" });

        Assert.Equal("A=1\0b=2\0\0", block);
    }
}
