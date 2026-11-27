using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Semaphore.Core.Host;
using Semaphore.Core.Terminal;

namespace Semaphore.Tests.Host;

/// <summary>Terminal simulé : entrée alimentée par le test, sortie recueillie, mode brut et redimensionnement observables.</summary>
internal sealed class FakeTerminal : IAttachTerminal
{
    private readonly BlockingCollection<byte[]> _input = [];
    private readonly StringBuilder _output = new();
    private readonly object _lock = new();
    private Action? _onResize;

    internal (int Cols, int Rows) CurrentSize { get; set; } = (100, 30);
    /// <summary>Historique des changements d'écran alternatif (true = entrée, false = sortie).</summary>
    internal List<bool> AlternateScreenChanges { get; } = [];

    public bool AlternateScreen
    {
        get => _alternate;
        set
        {
            if (value == _alternate) return;
            _alternate = value;
            AlternateScreenChanges.Add(value);
        }
    }

    private bool _alternate;
    internal bool RawEntered { get; private set; }
    internal bool RawRestored { get; private set; }

    public (int Cols, int Rows) Size => CurrentSize;

    public IDisposable EnterRawMode()
    {
        RawEntered = true;
        return new Release(() => RawRestored = true);
    }

    public IDisposable WatchResize(Action changed)
    {
        _onResize = changed;
        return new Release(() => _onResize = null);
    }

    public int Read(byte[] buffer, CancellationToken cancellation)
    {
        try
        {
            if (_input.TryTake(out var chunk, 30, cancellation))
            {
                chunk.CopyTo(buffer, 0);
                return chunk.Length;
            }
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        return _input.IsCompleted ? -1 : 0;
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        lock (_lock) _output.Append(Encoding.UTF8.GetString(data));
    }

    internal void Type(string text) => _input.Add(Encoding.UTF8.GetBytes(text));

    internal void Type(params byte[] bytes) => _input.Add(bytes);

    /// <summary>Ferme l'entrée (le terminal « raccroche »).</summary>
    internal void CloseInput() => _input.CompleteAdding();

    internal void ChangeSize(int cols, int rows)
    {
        CurrentSize = (cols, rows);
        // La surveillance n'est posée qu'au début du relais : un changement de taille plus tôt serait perdu (comme dans la vraie vie, sans importance).
        SpinWait.SpinUntil(() => _onResize is not null, TimeSpan.FromSeconds(5));
        _onResize?.Invoke();
    }

    /// <summary>Tout ce qui a été écrit à l'écran, séquences comprises.</summary>
    internal string Output
    {
        get
        {
            lock (_lock) return _output.ToString();
        }
    }

    /// <summary>Texte à l'écran sans séquences d'échappement ni retours chariot.</summary>
    internal string Text => Regex.Replace(Output, "\u001b\\[[0-9;?]*[ -/]*[@-~]|\u001b\\][^\u0007\u001b]*(\u0007|\u001b\\\\)", "").Replace("\r", "");

    internal void WaitForText(string expected, TimeSpan? timeout = null) =>
        TextCollector.Eventually(() => Text.Contains(expected, StringComparison.Ordinal), $"« {expected} » à l'écran (reçu : {Text})", timeout);

    private sealed class Release(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

/// <summary>Canal simulé vers l'hôte : le test pousse des trames, relit les requêtes et les octets envoyés. L'attache reçoit sa réponse d'office.</summary>
internal sealed class FakeChannel : IHostChannel
{
    private readonly BlockingCollection<Frame> _frames = [];
    private readonly object _lock = new();
    private readonly List<HostRequest> _requests = [];
    private readonly List<byte> _inputs = [];

    /// <summary>Réponse à l'attache (refus : mettre <c>Ok</c> à faux).</summary>
    internal HostResponse AttachResponse { get; set; } = new() { Ok = true };

    internal bool Disposed { get; private set; }

    /// <summary>Exception levée à chaque envoi d'entrée (simule une panne du relais).</summary>
    internal Exception? FailInput { get; set; }

    internal IReadOnlyList<HostRequest> Requests
    {
        get
        {
            lock (_lock) return [.. _requests];
        }
    }

    internal byte[] Inputs
    {
        get
        {
            lock (_lock) return [.. _inputs];
        }
    }

    public void Send(HostRequest request)
    {
        lock (_lock) _requests.Add(request);
        if (request.Op != HostOps.Attach) return;
        AttachResponse.Target ??= request.Target;
        PushJson(FrameType.Response, AttachResponse, HostJson.Default.HostResponse);
    }

    public void SendInput(ReadOnlySpan<byte> data)
    {
        if (FailInput is { } failure) throw failure;
        lock (_lock) _inputs.AddRange(data.ToArray());
    }

    public Frame? ReadFrame() => _frames.TryTake(out var frame, Timeout.Infinite) ? frame : null;

    internal void Output(string text) => _frames.Add(new Frame(FrameType.Output, Encoding.UTF8.GetBytes(text)));

    internal void Event(string kind, int? exitCode = null) =>
        PushJson(FrameType.Event, new HostEvent { Kind = kind, ExitCode = exitCode }, HostJson.Default.HostEvent);

    /// <summary>L'hôte coupe la connexion.</summary>
    internal void HostHangsUp() => _frames.CompleteAdding();

    private void PushJson<T>(FrameType type, T message, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        _frames.Add(new Frame(type, JsonSerializer.SerializeToUtf8Bytes(message, info)));

    public void Dispose()
    {
        Disposed = true;
        _frames.CompleteAdding();
    }
}

/// <summary>Attache lancée en tâche de fond : le test dialogue avec le terminal simulé puis attend l'issue.</summary>
internal sealed class RunningAttach
{
    private readonly Task<AttachResult> _task;

    internal RunningAttach(AttachClient client, string target) => _task = Task.Run(() => client.Run(target));

    internal AttachResult Result
    {
        get
        {
            if (!_task.Wait(TextCollector.DefaultTimeout)) Assert.Fail("L'attache ne s'est pas terminée à temps.");
            return _task.Result;
        }
    }

    internal Exception? Error
    {
        get
        {
            if (!((IAsyncResult)_task).AsyncWaitHandle.WaitOne(TextCollector.DefaultTimeout)) Assert.Fail("L'attache ne s'est pas terminée à temps.");
            return _task.Exception?.GetBaseException();
        }
    }
}
