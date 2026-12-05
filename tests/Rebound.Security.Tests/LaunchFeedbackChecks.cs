using Rebound.Core.IPC;
using System.Text;

internal static class LaunchFeedbackChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        LegacyLaunchRequest.TryCreate("control.exe", "/name Microsoft.System 中文 português", out var request);
        var id = Guid.NewGuid();
        string wire = LegacyLaunchProtocol.EncodeRequest(id, request!);
        check(LegacyLaunchProtocol.TryParseRequest(wire, out var parsedId, out var parsed) && parsedId == id && parsed == request,
            "correlated launch request preserves Unicode arguments");
        check(LegacyLaunchProtocol.TryParseRequest("LAUNCH:winver.exe", out parsedId, out _) && parsedId is null,
            "new launcher retains old client compatibility");
        foreach (var malformed in new[]
        {
            "LAUNCH2:bad:AA==:", $"LAUNCH2:{Guid.Empty:N}:AA==:",
            $"LAUNCH2:{id:N}:invalid!:", $"LAUNCH2:{id:N}:/w==:",
            $"LAUNCH2:{id:N}:{Convert.ToBase64String(Encoding.UTF8.GetBytes("cmd.exe"))}:", wire + ":extra"
        })
            check(!LegacyLaunchProtocol.TryParseRequest(malformed, out _, out _), "reject malformed or unauthorized correlated request");
        var response = new LegacyLaunchResult(id, 740);
        check(LegacyLaunchProtocol.TryParseResponse(LegacyLaunchProtocol.EncodeResponse(response), out var decoded) && decoded == response && decoded.RequiresElevation,
            "elevation failure response contains only request ID and error code");
        foreach (var malformed in new[] { $"LAUNCH_RESULT:{id:N}:-1", $"LAUNCH_RESULT:{id:N}:740:cmd.exe", "LAUNCH_RESULT:bad:740" })
            check(!LegacyLaunchProtocol.TryParseResponse(malformed, out _), "reject malformed launch response");

        var retries = new LegacyLaunchRetryStore();
        retries.Remember(new(id, 5), request!);
        check(!retries.TryTake(id, out _), "non-elevation failure cannot create an elevated retry");
        retries.Remember(response, new("cmd.exe", string.Empty));
        check(!retries.TryTake(id, out _), "retry store independently rejects unauthorized targets");
        retries.Remember(response, request!);
        check(!retries.TryTake(Guid.NewGuid(), out _) && retries.TryTake(id, out var retry) && retry == request && !retries.TryTake(id, out _),
            "retry requires original request ID and can be consumed only once");
        var expired = new LegacyLaunchRetryStore(TimeSpan.Zero);
        expired.Remember(response, request!);
        check(!expired.TryTake(id, out _), "expired notification cannot launch a process");
        retries.Remember(response, request!);
        for (int i = 0; i < 32; i++) retries.Remember(new(Guid.NewGuid(), 740), request!);
        check(!retries.TryTake(id, out _), "retry store evicts oldest entry at its fixed capacity");

        string name = $"Rebound.Feedback.Tests.{Guid.NewGuid():N}";
        using var host = new PipeHost(name, AccessLevel.CurrentProcess);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<(PipeConnection Connection, Guid Id)>();
        host.MessageReceived += (sender, e) =>
        {
            if (!LegacyLaunchProtocol.TryParseRequest(e.Message, out var requestId, out _)) return;
            lock (requests)
            {
                requests.Add(((PipeConnection)sender!, requestId!.Value));
                firstArrived.TrySetResult();
                if (requests.Count == 2) arrived.TrySetResult();
            }
        };
        Task loop = host.StartAsync();
        try
        {
            using var broker = new LegacyLaunchBrokerClient(name);
            Task<LegacyLaunchResult> first = broker.LaunchAsync(request!);
            await firstArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<LegacyLaunchResult> second = broker.LaunchAsync(request!);
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            (PipeConnection Connection, Guid Id)[] received;
            lock (requests) received = [.. requests];
            received[0].Connection.WriteMessage(LegacyLaunchProtocol.EncodeResponse(new(Guid.NewGuid(), 0)));
            received[0].Connection.WriteMessage("LAUNCH_RESULT:invalid:0");
            received[1].Connection.WriteMessage(LegacyLaunchProtocol.EncodeResponse(new(received[1].Id, 740)));
            var completed = await second.WaitAsync(TimeSpan.FromSeconds(5));
            check(!first.IsCompleted && completed.RequestId == received[1].Id && completed.RequiresElevation,
                "out-of-order and unknown replies cannot complete another pending launch");
            received[0].Connection.WriteMessage(LegacyLaunchProtocol.EncodeResponse(new(received[1].Id, 0)));
            received[0].Connection.WriteMessage(LegacyLaunchProtocol.EncodeResponse(new(received[0].Id, 5)));
            check((await first.WaitAsync(TimeSpan.FromSeconds(5))).ErrorCode == 5,
                "replayed reply cannot override the original launch result");
        }
        finally
        {
            host.StopHost();
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
