using System.Text;
using System.Text.RegularExpressions;
using Semaphore.Core.Host;
using Semaphore.Core.Terminal;

namespace Semaphore.Tests.Host;

/// <summary>Collecte en tâche de fond le texte d'une sortie de terminal et les événements, pour attendre une réponse de l'enfant.</summary>
internal sealed class TextCollector
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30); // runners lents : la plupart des attentes durent quelques ms

    private readonly StringBuilder _text = new();
    private readonly List<HostEvent> _events = [];
    private readonly object _lock = new();

    internal static TextCollector FromStream(Stream output)
    {
        var collector = new TextCollector();
        collector.Start(() =>
        {
            var buffer = new byte[4096];
            while (true)
            {
                var read = output.Read(buffer, 0, buffer.Length);
                if (read <= 0) return;
                collector.Append(buffer.AsSpan(0, read));
            }
        });
        return collector;
    }

    /// <summary>Lit les trames d'un canal attaché : sorties en texte, événements mis de côté.</summary>
    internal static TextCollector FromChannel(HostChannel channel)
    {
        var collector = new TextCollector();
        collector.Start(() =>
        {
            try
            {
                while (channel.ReadFrame() is { } frame)
                {
                    if (frame.Type == FrameType.Output) collector.Append(frame.Payload);
                    else if (frame.Type == FrameType.Event) lock (collector._lock) collector._events.Add(HostChannel.ParseEvent(frame));
                }
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ObjectDisposedException or HostProtocolException)
            {
                // canal fermé
            }
        });
        return collector;
    }

    private void Start(Action read) => new Thread(() =>
    {
        try
        {
            read();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // flux fermé : fin de la collecte
        }
    }) { IsBackground = true }.Start();

    private void Append(ReadOnlySpan<byte> bytes)
    {
        lock (_lock) _text.Append(Encoding.UTF8.GetString(bytes));
    }

    /// <summary>Texte reçu, sans séquences d'échappement (ConPTY en insère beaucoup) ni retours chariot.</summary>
    internal string Text
    {
        get
        {
            lock (_lock) return Regex.Replace(_text.ToString(), "\u001b\\[[0-9;?]*[ -/]*[@-~]|\u001b\\][^\u0007\u001b]*(\u0007|\u001b\\\\)", "").Replace("\r", "");
        }
    }

    /// <summary>Texte reçu tel quel, séquences d'échappement rendues visibles (pour le diagnostic d'un échec, notamment sous ConPTY).</summary>
    private string Diagnostic
    {
        get
        {
            lock (_lock) return _text.ToString().Replace("\u001b", "<ESC>").Replace("\r", "<CR>").Replace("\n", "<LF>");
        }
    }

    internal void WaitFor(string expected, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DefaultTimeout);
        while (!Text.Contains(expected, StringComparison.Ordinal))
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"« {expected} » n'est pas apparu à temps. Reçu : {Text} | brut : {Diagnostic}");
            Thread.Sleep(20);
        }
    }

    internal HostEvent WaitForEvent(string kind, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DefaultTimeout);
        while (true)
        {
            lock (_lock)
                if (_events.FirstOrDefault(e => e.Kind == kind) is { } found) return found;
            if (DateTime.UtcNow > deadline) Assert.Fail($"Événement « {kind} » non reçu. Reçu : {Text} | brut : {Diagnostic}");
            Thread.Sleep(20);
        }
    }

    internal static void Eventually(Func<bool> condition, string description, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DefaultTimeout);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Condition non atteinte à temps : {description}");
            Thread.Sleep(20);
        }
    }
}

/// <summary>Faux programme console (<c>Semaphore.TestChild</c>) lancé par <c>dotnet</c>.</summary>
internal static class TestChild
{
    internal static string Dll => Path.Combine(AppContext.BaseDirectory, "Semaphore.TestChild.dll");

    internal static string Dotnet
    {
        get
        {
            if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } fromSdk && File.Exists(fromSdk)) return fromSdk;
            if (Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return self;
            return "dotnet";
        }
    }

    internal static List<string> Command(params string[] arguments) => [Dotnet, Dll, .. arguments];

    /// <summary>Dossier temporaire court (le chemin d'une socket Unix est limité à ~104 octets).</summary>
    internal static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sem" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }
}

/// <summary>Hôte réel (pseudo-terminaux compris) dans le processus de test, sur une socket temporaire, avec son client.</summary>
internal sealed class HostHarness : IDisposable
{
    internal HostHarness(TimeSpan? idle = null, Func<HostOptions, HostOptions>? configure = null)
    {
        Dir = TestChild.NewTempDir();
        SocketPath = Path.Combine(Dir, "h.sock");
        var options = new HostOptions(SocketPath) { IdleTimeout = idle ?? TimeSpan.Zero, Version = "test" };
        Host = new SessionHost(configure?.Invoke(options) ?? options);
        Host.Start();
        Client = new HostClient(SocketPath);
        Backend = new NativeSessionBackend(Client);
    }

    internal string Dir { get; }
    internal string SocketPath { get; }
    internal SessionHost Host { get; }
    internal HostClient Client { get; }
    internal NativeSessionBackend Backend { get; }

    internal HostedSessionSpec Spec(string title = "test", int? position = null, string group = "sem", params string[] arguments) =>
        new(group, title, Dir, TestChild.Command(arguments), position);

    /// <summary>Crée une session sur le faux programme et attend qu'il soit prêt ; renvoie sa cible et ce qu'il a affiché.</summary>
    internal (string Target, HostedSession Session, TextCollector Output, HostChannel Channel) CreateAttached(string title = "test", int? position = null)
    {
        var target = Backend.Create(Spec(title, position));
        var channel = Client.Open(autoStart: false);
        channel.Send(new HostRequest { Op = HostOps.Attach, Target = target, Cols = 100, Rows = 30 });
        Assert.True(channel.ReadResponse().Ok);
        var output = TextCollector.FromChannel(channel);
        var session = Backend.List().Single(s => s.Target == target);
        return (target, session, output, channel);
    }

    /// <summary>Attend l'arrêt de l'hôte (inactivité ou demande).</summary>
    internal void WaitStopped()
    {
        if (!Host.Stopped.Wait(TextCollector.DefaultTimeout)) Assert.Fail("L'hôte ne s'est pas arrêté à temps.");
    }

    public void Dispose() => Host.Dispose();
}
