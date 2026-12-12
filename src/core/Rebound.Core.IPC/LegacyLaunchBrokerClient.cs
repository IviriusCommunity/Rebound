using System.Collections.Concurrent;

namespace Rebound.Core.IPC;

public sealed class LegacyLaunchBrokerClient : IDisposable
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<LegacyLaunchResult>> _pending = new();
    public PipeClient PipeClient { get; }

    public LegacyLaunchBrokerClient(string pipeName = "REBOUND_LAUNCHER")
    {
        PipeClient = new(pipeName);
        PipeClient.MessageReceived += OnMessage;
        PipeClient.Disconnected += OnDisconnected;
    }

    public async Task<LegacyLaunchResult> LaunchAsync(LegacyLaunchRequest request, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        var completion = new TaskCompletionSource<LegacyLaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.TryAdd(id, completion);
        try
        {
            await PipeClient.ConnectAsync().ConfigureAwait(false);
            await PipeClient.SendAsync(LegacyLaunchProtocol.EncodeRequest(id, request)).ConfigureAwait(false);
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private void OnMessage(object? sender, ClientMessageReceivedEventArgs e)
    {
        if (LegacyLaunchProtocol.TryParseResponse(e.Message, out var result) && _pending.TryRemove(result.RequestId, out var completion))
            completion.TrySetResult(result);
    }

    private void OnDisconnected(object? sender, EventArgs e)
    {
        foreach (var kvp in _pending)
        {
            if (_pending.TryRemove(kvp.Key, out var completion))
                completion.TrySetException(new IOException("Pipe disconnected."));
        }
    }

    public void Dispose()
    {
        PipeClient.MessageReceived -= OnMessage;
        PipeClient.Disconnected -= OnDisconnected;
        PipeClient.Dispose();
        foreach (var completion in _pending.Values) completion.TrySetCanceled();
        _pending.Clear();
    }
}
