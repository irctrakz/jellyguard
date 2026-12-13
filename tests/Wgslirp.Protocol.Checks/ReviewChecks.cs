using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wgslirp.Protocol;

internal static class ReviewChecks
{
    public static async Task RunAsync(IReadOnlyDictionary<string, JsonElement> scenarios, HelperTarget target)
    {
        var fixedPort = scenarios["start_fixed_port"].GetProperty("steps");
        var defaultPort = scenarios["start_default_port"].GetProperty("steps");
        var hello = Reply(fixedPort, "hello");
        var reconciliation = scenarios["timeout_reconcile_applied"].GetProperty("steps");
        await CheckReconciliationAsync(reconciliation, fixedPort, target);
        await CheckDuplicateAssignmentsAsync(reconciliation, fixedPort, target);
        await CheckStdoutReadFaultAsync(reconciliation, target);
        await CheckMutationRevisionAsync(reconciliation, target);
        await CheckReadinessAsync(fixedPort, defaultPort, target);
        await CheckAllocationAsync(hello, target);
        await CheckSynchronousIoAsync(target);
        Console.WriteLine("Passed reconciliation admission, duplicate peer assignments, stdout read fault, mutation revision, readiness consistency, bounded preparation and synchronous I/O regressions.");
    }

    private static Task CheckReconciliationAsync(JsonElement transcript, JsonElement fixedPort, HelperTarget target) =>
        ExpectReconciliationFailureAsync(transcript, target,
            Reply(fixedPort, "status", occurrence: 1).GetProperty("result").GetProperty("peers"),
            "removed peer still present");

    private static async Task CheckDuplicateAssignmentsAsync(
        JsonElement transcript, JsonElement fixedPort, HelperTarget target)
    {
        var template = Reply(fixedPort, "status", occurrence: 1).GetProperty("result").GetProperty("peers")[0];
        var firstKey = Convert.ToBase64String(Enumerable.Repeat((byte)8, 32).ToArray());
        var secondKey = Convert.ToBase64String(Enumerable.Repeat((byte)16, 32).ToArray());
        JsonNode Peer(string key, string address)
        {
            var peer = JsonNode.Parse(template.GetRawText())!;
            peer["public_key"] = key;
            peer["address"] = address;
            return peer;
        }

        // The removed peer is absent in both cases. Only the unrelated assignments conflict.
        await ExpectReconciliationFailureAsync(transcript, target,
            JsonSerializer.SerializeToElement(new JsonArray(Peer(firstKey, "10.77.0.3"), Peer(firstKey, "10.77.0.4"))),
            "duplicate unrelated public key");
        await ExpectReconciliationFailureAsync(transcript, target,
            JsonSerializer.SerializeToElement(new JsonArray(Peer(firstKey, "10.77.0.3"), Peer(secondKey, "10.77.0.3"))),
            "duplicate unrelated address");
    }

    private static async Task ExpectReconciliationFailureAsync(
        JsonElement transcript, HelperTarget target, JsonElement peers, string scenario)
    {
        var queuedStatus = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fake = new ScriptedHelper((request, pipe) =>
        {
            switch (request.GetProperty("id").GetInt32())
            {
                case 1: pipe.Reply(Reply(transcript, "hello")); break;
                case 2: pipe.Reply(Reply(transcript, "start")); break;
                case 3: break; // Hold the mutation reply until status has queued behind it.
                case 4: queuedStatus.SetResult(); break;
                default: throw new InvalidOperationException("A queued request escaped failed reconciliation.");
            }
        });
        var client = new HelperClient(fake.Input, fake.Output, target,
            new HelperTimeouts { PeerMutation = TimeSpan.FromMilliseconds(50) });
        await client.NegotiateAsync();
        await client.SendAsync("start", Params(transcript, "start"));

        var mutation = client.SendAsync("peer_remove", Params(transcript, "peer_remove"));
        await queuedStatus.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var next = client.SendAsync("status");
        Check(!next.IsCompleted && fake.Requests == 4, scenario + ": queued caller waits behind reconciliation");

        fake.Reply(Reply(transcript, "peer_remove"));
        var snapshot = Response(Reply(transcript, "status"), 4);
        snapshot["result"]!["peers"] = JsonNode.Parse(peers.GetRawText());
        fake.Reply(JsonSerializer.SerializeToElement(snapshot));
        await ExpectAsync("reconciliation_failed", mutation);
        await ExpectAsync("session_unusable", next);
        Check(fake.Requests == 4, scenario + ": failed reconciliation closed admission before the queued write");
    }

    private static async Task CheckStdoutReadFaultAsync(JsonElement transcript, HelperTarget target)
    {
        using var fake = new ScriptedHelper((request, pipe) =>
        {
            switch (request.GetProperty("id").GetInt32())
            {
                case 1: pipe.Reply(Reply(transcript, "hello")); break;
                case 2: pipe.Reply(Reply(transcript, "start")); break;
            }
        });
        using var output = new FaultingStdout(fake.Output, () => fake.Requests >= 3);
        var client = new HelperClient(fake.Input, output, target);
        await client.NegotiateAsync();
        await client.SendAsync("start", Params(transcript, "start"));
        await ExpectAsync("pipe_failure", client.SendAsync("peer_remove", Params(transcript, "peer_remove")));
        await ExpectAsync("session_unusable", client.SendAsync("status"));
        Check(fake.Requests == 3, "stdout read fault sealed admission without sending reconciliation status");
    }

    private static async Task CheckMutationRevisionAsync(JsonElement transcript, HelperTarget target)
    {
        var mutation = Response(Reply(transcript, "peer_remove"), 3);
        var status = Response(Reply(transcript, "status"), 4);
        mutation["revision"] = 1;
        status["revision"] = 1;
        var staleMutation = JsonSerializer.SerializeToElement(mutation);
        var staleStatus = JsonSerializer.SerializeToElement(status);

        foreach (bool reconcile in new[] { false, true })
        {
            using var fake = new ScriptedHelper((request, pipe) =>
            {
                switch (request.GetProperty("id").GetInt32())
                {
                    case 1: pipe.Reply(Reply(transcript, "hello")); break;
                    case 2: pipe.Reply(Reply(transcript, "start")); break;
                    case 3 when !reconcile: pipe.Reply(staleMutation); break;
                    case 4 when reconcile:
                        Check(request.GetProperty("op").GetString() == "status", "reconciliation request is status");
                        pipe.Reply(staleMutation);
                        pipe.Reply(staleStatus);
                        break;
                }
            });
            var client = new HelperClient(fake.Input, fake.Output, target, new HelperTimeouts
            {
                PeerMutation = reconcile ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromSeconds(5),
            });
            await client.NegotiateAsync();
            await client.SendAsync("start", Params(transcript, "start"));
            await ExpectAsync("inconsistent_revision", client.SendAsync("peer_remove", Params(transcript, "peer_remove")));
            await ExpectAsync("session_unusable", client.SendAsync("status"));
            Check(fake.Requests == (reconcile ? 4 : 3), "stale mutation success sealed admission");
        }
    }

    private static async Task CheckReadinessAsync(JsonElement fixedPort, JsonElement defaultPort, HelperTarget target)
    {
        foreach (var fixture in new[] { fixedPort, defaultPort })
        {
            var wrongStart = Response(Reply(fixture, "start"), 2);
            wrongStart["result"]!["listen_port"] = 51823;
            using var fake = new ScriptedHelper((request, pipe) =>
                pipe.Reply(request.GetProperty("id").GetInt32() == 1
                    ? Reply(fixture, "hello") : JsonSerializer.SerializeToElement(wrongStart)));
            var client = new HelperClient(fake.Input, fake.Output, target);
            await client.NegotiateAsync();
            await ExpectAsync("inconsistent_readiness", client.SendAsync("start", Params(fixture, "start")));
            await ExpectAsync("session_unusable", client.SendAsync("status"));
            Check(fake.Requests == 2, "port mismatch closed admission");
        }

        foreach (string property in new[] { "listen_port", "server_public_key" })
        {
            var wrongStatus = Response(Reply(fixedPort, "status", occurrence: 1), 3);
            wrongStatus["result"]![property] = property == "listen_port"
                ? JsonValue.Create(51823)
                : JsonValue.Create(wrongStatus["result"]!["peers"]![0]!["public_key"]!.GetValue<string>());
            using var fake = new ScriptedHelper((request, pipe) =>
            {
                pipe.Reply(request.GetProperty("id").GetInt32() switch
                {
                    1 => Reply(fixedPort, "hello"),
                    2 => JsonSerializer.SerializeToElement(Response(Reply(fixedPort, "start"), 2)),
                    _ => JsonSerializer.SerializeToElement(wrongStatus),
                });
            });
            var client = new HelperClient(fake.Input, fake.Output, target);
            await client.NegotiateAsync();
            await client.SendAsync("start", Params(fixedPort, "start"));
            await ExpectAsync("inconsistent_status", client.SendAsync("status"));
            await ExpectAsync("session_unusable", client.SendAsync("status"));
            Check(fake.Requests == 3, property + " mismatch closed admission");
        }
    }

    private static async Task CheckAllocationAsync(JsonElement hello, HelperTarget target)
    {
        using var fake = new ScriptedHelper((_, pipe) => pipe.Reply(hello));
        var client = new HelperClient(fake.Input, fake.Output, target);
        await client.NegotiateAsync();
        byte[] oversized = Encoding.UTF8.GetBytes("{\"private_key\":\"" + new string('a', 8 * 1024 * 1024) + "\"}");
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await ExpectAsync("frame_too_large", client.SendAsync("start", oversized));
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Check(allocated < 1024 * 1024, "oversized request rejected before copying or encoding the payload");
        Check(fake.Requests == 1, "oversized request sent no bytes");
    }

    private static async Task CheckSynchronousIoAsync(HelperTarget target)
    {
        foreach (bool blockWrite in new[] { true, false })
        {
            using var blocked = new SynchronouslyBlockedStream();
            using var other = new MemoryStream();
            var client = new HelperClient(
                blockWrite ? blocked : other, blockWrite ? other : blocked, target,
                new HelperTimeouts
                {
                    Write = blockWrite ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(5),
                    DefaultResponse = TimeSpan.FromMilliseconds(200),
                });
            var operation = Task.Run(() => client.NegotiateAsync());
            try
            {
                await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await ExpectAsync(blockWrite ? "write_timeout" : "response_timeout",
                    operation.WaitAsync(TimeSpan.FromSeconds(3)));
                Check(!blocked.Departed.Task.IsCompleted, "deadline returned while stream code was still blocked");
                await ExpectAsync("session_unusable", client.NegotiateAsync());
            }
            finally
            {
                blocked.Release.Set();
                await blocked.Departed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                try
                {
                    await operation.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (HelperProtocolException)
                {
                    // The session's observed failure is checked above.
                }
            }
        }
    }

    private static JsonElement Reply(JsonElement steps, string operation, int occurrence = 0) =>
        Step(steps, "receive", operation, occurrence);

    private static byte[] Params(JsonElement steps, string operation) =>
        Encoding.UTF8.GetBytes(Step(steps, "send", operation, 0).GetProperty("params").GetRawText());

    private static JsonElement Step(JsonElement steps, string direction, string operation, int occurrence) =>
        steps.EnumerateArray().Where(step => step.TryGetProperty(direction, out var frame) &&
                                           frame.TryGetProperty("op", out var op) && op.GetString() == operation)
            .ElementAt(occurrence).GetProperty(direction);

    private static JsonNode Response(JsonElement reply, int id)
    {
        var value = JsonNode.Parse(reply.GetRawText())!;
        value["id"] = id;
        return value;
    }

    private static async Task ExpectAsync(string code, Task operation)
    {
        try
        {
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (HelperProtocolException error) when (error.Code == code)
        {
            return;
        }

        throw new InvalidOperationException($"Expected helper failure {code}.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Check failed: {description}");
        }
    }

    private sealed class FaultingStdout(Stream output, Func<bool> shouldFault) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            shouldFault()
                ? ValueTask.FromException<int>(new TimeoutException("Scripted stdout read fault."))
                : output.ReadAsync(buffer, cancellationToken);
    }

    private sealed class SynchronouslyBlockedStream : MemoryStream
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new();
        public readonly TaskCompletionSource Departed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Block();
            return ValueTask.FromCanceled(cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Block();
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        private void Block()
        {
            Entered.SetResult();
            Release.Wait(TimeSpan.FromSeconds(8));
            Departed.SetResult();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Release.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
