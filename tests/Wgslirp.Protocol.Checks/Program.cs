using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wgslirp.Protocol;

internal static class Program
{
    public static Task Main(string[] args)
    {
        // Keep child startup independent of JIT-compiling the full acceptance runner.
        if (args is ["--fake-helper", var mode]) return RuntimeChecks.FakeAsync(mode);
        return RunAsync(args);
    }

    private static async Task RunAsync(string[] args)
    {
        static void Check(bool condition, string name)
        {
            if (!condition)
            {
                throw new InvalidOperationException($"Check failed: {name}");
            }
        }

        static async Task ExpectFailureAsync(string code, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (HelperProtocolException error) when (error.Code == code)
            {
                return;
            }

            throw new InvalidOperationException($"Expected failure: {code}");
        }

        static JsonElement Json(string text)
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }

        static byte[] Payload(JsonElement value) => Encoding.UTF8.GetBytes(value.GetRawText());

        static JsonElement Fixture(string name) =>
            Json(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name + ".json")));

        static void CheckReply(HelperReply actual, JsonElement expected, string scenario)
        {
            Check(actual.Revision == expected.GetProperty("revision").GetUInt64(), scenario + ": revision");
            if (expected.GetProperty("ok").GetBoolean())
            {
                Check(actual.ErrorCode is null && actual.Result is { } result &&
                      JsonElement.DeepEquals(result, expected.GetProperty("result")), scenario + ": result");
            }
            else
            {
                var error = expected.GetProperty("error");
                Check(actual.Result is null && actual.ErrorCode == error.GetProperty("code").GetString(), scenario + ": error");
                Check(actual.Reason == (error.TryGetProperty("reason", out var reason) ? reason.GetString() : null),
                    scenario + ": reason");
            }
        }

        if (args is ["--fake-helper", var mode])
        {
            await RuntimeChecks.FakeAsync(mode);
            return;
        }

        var target = new HelperTarget("linux", "amd64");
        var frames = Fixture("frames");
        foreach (var test in frames.EnumerateArray())
        {
            var id = test.GetProperty("id").GetString()!;
            using var wire = new MemoryStream();
            foreach (var part in test.GetProperty("parts").EnumerateArray())
            {
                var bytes = part.TryGetProperty("text", out var partText)
                    ? Encoding.UTF8.GetBytes(partText.GetString()!)
                    : Convert.FromHexString(part.GetProperty("hex").GetString()!);
                var repeats = part.TryGetProperty("repeat", out var count) ? count.GetInt32() : 1;
                for (var i = 0; i < repeats; i++)
                {
                    wire.Write(bytes);
                }
            }

            wire.Position = 0;
            var reader = new FrameReader(wire);
            switch (test.GetProperty("expect").GetString())
            {
                case "accepted":
                    Check(await reader.ReadAsync() is { ValueKind: JsonValueKind.Object }, id);
                    Check(await reader.ReadAsync() is null, id + ": EOF");
                    break;
                case "clean_eof":
                    Check(await reader.ReadAsync() is null, id);
                    break;
                case var error:
                    await ExpectFailureAsync(error!, () => reader.ReadAsync());
                    break;
            }
        }

        var shapes = Fixture("message-shapes");
        foreach (var test in shapes.EnumerateArray())
        {
            Check(ProtocolSchema.IsValid(test.GetProperty("message")) == test.GetProperty("valid").GetBoolean(),
                test.GetProperty("id").GetString()!);
        }

        var sessions = Fixture("sessions");
        var scenarios = sessions.EnumerateArray().ToDictionary(test => test.GetProperty("id").GetString()!);
        foreach (var (scenario, test) in scenarios)
        {
            var pending = new Queue<(ulong Id, string? Op)>();
            string? instance = null;
            foreach (var step in test.GetProperty("steps").EnumerateArray())
            {
                if (step.TryGetProperty("send", out var send) &&
                    send.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetUInt64(out var requestId))
                {
                    pending.Enqueue((requestId, send.TryGetProperty("op", out var op) && op.ValueKind == JsonValueKind.String
                        ? op.GetString() : null));
                }

                if (!step.TryGetProperty("receive", out var response))
                {
                    continue;
                }

                var wire = new FrameReader(new MemoryStream(Encoding.UTF8.GetBytes(response.GetRawText() + "\n")));
                Check(await wire.ReadAsync() is { } decoded && ProtocolSchema.IsValid(decoded), scenario + ": wire response");
                if (!response.TryGetProperty("id", out var responseId))
                {
                    continue;
                }

                var expected = pending.Dequeue();
                Check(expected.Id == responseId.GetUInt64() && expected.Op == response.GetProperty("op").GetString(),
                    scenario + ": response order");
                string actualInstance = response.GetProperty("instance_id").GetString()!;
                instance ??= actualInstance;
                Check(instance == actualInstance, scenario + ": instance");
            }
        }

        var replay = new[]
        {
            "start_status_stop", "start_default_port", "start_fixed_port", "start_failed_permission_denied",
            "remove_absent_peer", "semantic_config_conflict", "peer_revision_and_address_conflicts",
            "timeout_reconcile_applied", "timeout_reconcile_not_applied", "timeout_reconcile_stale_revision",
            "timeout_reconcile_peer_already_absent",
        };
        var fixtureTimeouts = new HelperTimeouts { PeerMutation = TimeSpan.FromMilliseconds(50) };
        foreach (string scenario in replay)
        {
            var exchanges = new List<(JsonElement Request, List<JsonElement> Responses)>();
            foreach (var step in scenarios[scenario].GetProperty("steps").EnumerateArray())
            {
                if (step.TryGetProperty("send", out var request))
                {
                    exchanges.Add((request, new List<JsonElement>()));
                }
                else if (step.TryGetProperty("receive", out var response))
                {
                    exchanges[^1].Responses.Add(response);
                }
            }

            int issued = 0;
            using var fake = new ScriptedHelper((request, pipe) =>
            {
                var expected = exchanges[issued++];
                if (issued == 1)
                {
                    Check(JsonElement.DeepEquals(request, Json("""{"id":1,"op":"hello","params":{"versions":[1]}}""")),
                        scenario + ": hello");
                }
                else
                {
                    Check(JsonElement.DeepEquals(request, expected.Request), scenario + ": request");
                }

                foreach (var response in expected.Responses)
                {
                    pipe.Reply(response);
                }
            });
            var client = new HelperClient(fake.Input, fake.Output, target, fixtureTimeouts);
            await client.NegotiateAsync();
            for (int i = 1; i < exchanges.Count; i++)
            {
                var entry = exchanges[i];
                var exchange = await client.SendAsync(entry.Request.GetProperty("op").GetString()!,
                    Payload(entry.Request.GetProperty("params")));
                if (entry.Responses.Count == 0)
                {
                    var reconciled = exchanges[++i].Responses;
                    Check(reconciled.Count == 2 && exchange.StatusAfterDeadline is not null, scenario + ": reconciliation");
                    CheckReply(exchange.Reply, reconciled[0], scenario);
                    CheckReply(exchange.StatusAfterDeadline!, reconciled[1], scenario);
                    var decision = scenarios[scenario].GetProperty("steps").EnumerateArray()
                        .Single(step => step.TryGetProperty("decision", out _)).GetProperty("decision");
                    Check(exchange.DesiredStateHolds == decision.GetProperty("desired_state_holds").GetBoolean(),
                        scenario + ": desired state evaluated before releasing admission");
                }
                else
                {
                    CheckReply(exchange.Reply, entry.Responses.Single(), scenario);
                }
            }

            Check(issued == exchanges.Count, scenario + ": total requests");
        }

        var success = scenarios["start_status_stop"].GetProperty("steps");
        var helloReply = success[1].GetProperty("receive");
        var config = success.EnumerateArray().Select(step => step.TryGetProperty("send", out var request) ? request : default)
            .First(request => request.ValueKind == JsonValueKind.Object && request.GetProperty("op").GetString() == "start")
            .GetProperty("params");
        var startReply = success.EnumerateArray().Select(step => step.TryGetProperty("receive", out var response) ? response : default)
            .First(response => response.ValueKind == JsonValueKind.Object && response.GetProperty("op").GetString() == "start");
        foreach ((string property, string replacement, string code) in new[]
        {
            ("version", "2", "invalid_response"),
            ("os", "\"windows\"", "incompatible_helper"),
            ("arch", "\"arm64\"", "incompatible_helper"),
            ("capabilities", "[]", "invalid_response"),
        })
        {
            JsonNode response = JsonNode.Parse(helloReply.GetRawText())!;
            response["result"]![property] = JsonNode.Parse(replacement);
            var invalidHello = Json(response.ToJsonString());
            using var fake = new ScriptedHelper((_, pipe) => pipe.Reply(invalidHello));
            var client = new HelperClient(fake.Input, fake.Output, target);
            await ExpectFailureAsync(code, () => client.NegotiateAsync());
            await ExpectFailureAsync("session_unusable", () => client.SendAsync("start", Payload(config)));
            Check(fake.Requests == 1, property + ": no configuration written");
        }

        JsonNode withoutPeers = JsonNode.Parse(helloReply.GetRawText())!;
        withoutPeers["result"]!["capabilities"] = JsonNode.Parse("""["restricted_tcp","future_capability"]""");
        using (var fake = new ScriptedHelper((_, pipe) => pipe.Reply(Json(withoutPeers.ToJsonString()))))
        {
            var client = new HelperClient(fake.Input, fake.Output, target);
            var hello = await client.NegotiateAsync();
            Check(hello.Capabilities.Contains("future_capability"), "unknown capability accepted");
            await ExpectFailureAsync("unsupported_capability", () => client.SendAsync("peer_remove", "{}"u8.ToArray()));
            Check(fake.Requests == 1, "missing capability rejected before write");
        }

        using (var fake = new ScriptedHelper((_, pipe) =>
               pipe.Reply(scenarios["incompatible_version"].GetProperty("steps")[1].GetProperty("receive"))))
        {
            var client = new HelperClient(fake.Input, fake.Output, target);
            await ExpectFailureAsync("unsupported_version", () => client.NegotiateAsync());
            await ExpectFailureAsync("session_unusable", () => client.SendAsync("start", Payload(config)));
            Check(fake.Requests == 1, "version rejection blocks configuration");
        }

        foreach (string mismatch in new[] { "id", "op", "instance_id" })
        {
            JsonNode reply = JsonNode.Parse(startReply.GetRawText())!;
            reply["id"] = 2;
            reply[mismatch] = mismatch switch
            {
                "id" => JsonValue.Create(3),
                "op" => JsonValue.Create("start"),
                _ => JsonValue.Create(new string('a', 32)),
            };
            using var fake = new ScriptedHelper((request, pipe) =>
                pipe.Reply(request.GetProperty("id").GetUInt64() == 1 ? helloReply : Json(reply.ToJsonString())));
            var client = new HelperClient(fake.Input, fake.Output, target);
            await client.NegotiateAsync();
            string requestedOp = mismatch == "op" ? "validate" : "start";
            await ExpectFailureAsync("uncorrelated_response", () => client.SendAsync(requestedOp, Payload(config)));
            await ExpectFailureAsync("session_unusable", () => client.SendAsync("status"));
        }

        var partialWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var fake = new ScriptedHelper((request, pipe) =>
               {
                   if (request.GetProperty("op").GetString() == "hello")
                   {
                       pipe.Reply(helloReply);
                   }
                   else
                   {
                       pipe.ReplyBytes("{\"id\":");
                       partialWritten.SetResult();
                   }
               }))
        {
            var client = new HelperClient(fake.Input, fake.Output, target);
            await client.NegotiateAsync();
            using var cancellation = new CancellationTokenSource();
            var pending = client.SendAsync("status", cancellationToken: cancellation.Token);
            await partialWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(fake.Requests == 2, "partial response was in flight");
            cancellation.Cancel();
            try
            {
                await pending;
                Check(false, "response read was canceled");
            }
            catch (OperationCanceledException)
            {
                // The partial response cannot be resumed as a different request.
            }

            await ExpectFailureAsync("session_unusable", () => client.SendAsync("status"));
            Check(fake.Requests == 2, "cancellation sealed the session");
        }

        using (var fake = new ScriptedHelper((_, pipe) => pipe.Reply(helloReply)))
        {
            var client = new HelperClient(fake.Input, fake.Output, target);
            try
            {
                await client.SendAsync("start", Payload(config));
                Check(false, "pre-handshake start rejected");
            }
            catch (InvalidOperationException error) when (error.Message.StartsWith("Negotiate", StringComparison.Ordinal))
            {
                Check(fake.Requests == 0, "pre-handshake start sent no bytes");
            }

            await client.NegotiateAsync();
            await ExpectFailureAsync("frame_too_large", () => client.SendAsync("start", Encoding.UTF8.GetBytes(
                "{\"private_key\":\"" + new string('a', FrameReader.MaxPayloadBytes - 20) + "\"}")));
            Check(fake.Requests == 1, "oversize request wrote no bytes");
        }

        var timedOut = scenarios["reconciliation_status_timeout"].GetProperty("steps");
        using (var fake = new ScriptedHelper((request, pipe) =>
               {
                   switch (request.GetProperty("id").GetInt32())
                   {
                       case 1: pipe.Reply(helloReply); break;
                       case 2: pipe.Reply(timedOut[3].GetProperty("receive")); break;
                       case 3: Check(JsonElement.DeepEquals(request, timedOut[4].GetProperty("send")), "timed-out mutation"); break;
                       case 4: Check(JsonElement.DeepEquals(request, timedOut[6].GetProperty("send")), "queued status"); break;
                       default: Check(false, "no requests after failed reconciliation"); break;
                   }
               }))
        {
            var client = new HelperClient(fake.Input, fake.Output, target,
                fixtureTimeouts with { Reconciliation = TimeSpan.FromMilliseconds(100) });
            await client.NegotiateAsync();
            await client.SendAsync("start", Payload(config));
            await ExpectFailureAsync("response_timeout",
                () => client.SendAsync("peer_remove", Payload(timedOut[4].GetProperty("send").GetProperty("params"))));
            await ExpectFailureAsync("session_unusable", () => client.SendAsync("status"));
            Check(fake.Requests == 4, "one reconciliation request after deadline");
        }

        var truncated = scenarios["partial_response_interrupted_by_eof"].GetProperty("steps")[4].GetProperty("stdout_failed").GetString()!;
        using (var fake = new ScriptedHelper((request, pipe) =>
               {
                   if (request.GetProperty("id").GetInt32() == 1)
                   {
                       pipe.Reply(helloReply);
                   }
                   else
                   {
                       pipe.ReplyBytes(truncated);
                       pipe.End();
                   }
               }))
        {
            var client = new HelperClient(fake.Input, fake.Output, target);
            await client.NegotiateAsync();
            await ExpectFailureAsync("invalid_frame", () => client.SendAsync("status"));
            await ExpectFailureAsync("session_unusable", () => client.SendAsync("status"));
        }

        foreach (bool matchingInstance in new[] { true, false })
        {
            var diagnostic = JsonSerializer.SerializeToElement(new
            {
                type = "session_error",
                instance_id = matchingInstance ? helloReply.GetProperty("instance_id").GetString()! : new string('a', 32),
                code = "runtime_state_uncertain",
            });
            using var fake = new ScriptedHelper((request, pipe) =>
                pipe.Reply(request.GetProperty("id").GetInt32() == 1 ? helloReply : diagnostic));
            var client = new HelperClient(fake.Input, fake.Output, target);
            await client.NegotiateAsync();
            await ExpectFailureAsync(matchingInstance ? "runtime_state_uncertain" : "uncorrelated_response",
                () => client.SendAsync("status"));
            await ExpectFailureAsync("session_unusable", () => client.SendAsync("status"));
        }

        using (var blocked = new StalledInput())
        using (var output = new MemoryStream())
        {
            var client = new HelperClient(blocked, output, target,
                new HelperTimeouts { Write = TimeSpan.FromMilliseconds(50) });
            await ExpectFailureAsync("write_timeout", () => client.NegotiateAsync());
            await ExpectFailureAsync("session_unusable", () => client.NegotiateAsync());
            Check(blocked.Attempts == 1, "timed-out write sealed the session");
            blocked.Complete();
        }

        await ReviewChecks.RunAsync(scenarios, target);
        await RuntimeChecks.RunAsync(Payload(config));
        await PolicyChecks.RunAsync(config);
        await ProvisioningChecks.RunAsync(config);

        Console.WriteLine($"Passed {frames.GetArrayLength()} frame fixtures, {shapes.GetArrayLength()} schema fixtures, " +
                          $"{scenarios.Count} transcript checks, {replay.Length} client replays, and client failure checks.");

        if (args.Length >= 2 && args[0] is "--helper" or "--candidate-helper")
        {
            var executable = args[1];
            Check(args.Length == 2 || (args.Length == 4 && args[2] == "--wireguard-client"), "unknown arguments");
            await RuntimeChecks.LiveAsync(executable, Payload(config), args[0] == "--candidate-helper");
            await PolicyChecks.LiveAsync(executable, config);
            if (args.Length == 4) await ProvisioningChecks.LiveAsync(executable, args[3], config);
            using var process = Process.Start(new ProcessStartInfo(Path.GetFullPath(executable))
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }) ?? throw new InvalidOperationException("Could not start the helper smoke fixture.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                var client = new HelperClient(process.StandardInput.BaseStream, process.StandardOutput.BaseStream,
                    Wgslirp.Runtime.HelperDiscovery.CurrentTarget());
                var hello = await client.NegotiateAsync(deadline.Token);
                Check(hello.BinaryVersion == "v0.1.0", "published helper version");
                Check((await client.SendAsync("validate", Payload(config), deadline.Token)).Reply.ErrorCode is null, "live validate");
                var start = await client.SendAsync("start", Payload(config), deadline.Token);
                Check(start.Reply.ErrorCode is null && start.Reply.Revision == 1, "live start");
                var status = await client.SendAsync("status", cancellationToken: deadline.Token);
                Check(status.Reply.Result!.Value.GetProperty("state").GetString() == "running", "live status");
                Check((await client.SendAsync("stop", cancellationToken: deadline.Token)).Reply.ErrorCode is null, "live stop");
                await process.WaitForExitAsync(deadline.Token);
                Check(process.ExitCode == 0, "live exit");
                Check(!(await stderr).Contains(config.GetProperty("private_key").GetString()!, StringComparison.Ordinal),
                    "no private fixture key in stderr");
                Console.WriteLine($"Published Go helper {hello.BinaryVersion} passed hello, validate, start, status and stop.");
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }
        }
        else
        {
            Check(args.Length == 0, "unknown arguments");
        }
    }
}

internal sealed class StalledInput : MemoryStream
{
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Attempts { get; private set; }
    public void Complete() => _completion.SetResult();
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Attempts++;
        return new ValueTask(_completion.Task);
    }
}
