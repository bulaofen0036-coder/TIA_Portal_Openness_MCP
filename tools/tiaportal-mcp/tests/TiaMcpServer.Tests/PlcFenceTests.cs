using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TiaMcpServer.ModelContextProtocol;

namespace TiaMcpServer.Tests
{
    /// <summary>
    /// Optional plc-fence check for ImportBlocksFromDocuments, against a mock fence. No network, no TIA Portal.
    ///
    /// The import is a callback that only counts its calls. Every stop case checks that it was never called:
    /// a guard that reports "stopped" but imports anyway looks exactly like a working one in the output.
    /// Reverse sentinels: the allowed and approved paths must still import exactly once.
    /// </summary>
    internal static class PlcFenceTests
    {
        private const string FutureExpiry = "2099-01-01T00:00:00Z";

        internal static void Run(Action<bool, string> check, Action<string, string> skip)
        {
            RunSettings(check);
            RunDisabledPathInSource(check, skip);
            RunAllow(check);
            RunApproved(check);
            RunStopCases(check);
            RunChangedInputs(check);
            RunTimeouts(check);
            RunLockIsReleasedWhileWaiting(check);
            RunHttpService(check);
        }

        // ---------- settings / disabled ----------

        private static void RunSettings(Action<bool, string> check)
        {
            var saved = Environment.GetEnvironmentVariable("TIA_MCP_PLC_FENCE");
            try
            {
                Environment.SetEnvironmentVariable("TIA_MCP_PLC_FENCE", null);
                PlcFenceSettings.EnableFromCli(false);
                check(!PlcFenceSettings.Enabled, "plc-fence is off by default");
                Environment.SetEnvironmentVariable("TIA_MCP_PLC_FENCE", "0");
                check(!PlcFenceSettings.Enabled, "TIA_MCP_PLC_FENCE=0 keeps it off");
                Environment.SetEnvironmentVariable("TIA_MCP_PLC_FENCE", "1");
                check(PlcFenceSettings.Enabled, "TIA_MCP_PLC_FENCE=1 turns it on");
            }
            finally
            {
                Environment.SetEnvironmentVariable("TIA_MCP_PLC_FENCE", saved);
            }

            check(PlcFenceSettings.IsLocalUrl("http://127.0.0.1:8765"), "127.0.0.1 is a local fence URL");
            check(PlcFenceSettings.IsLocalUrl("http://localhost:8765"), "localhost is a local fence URL");
            check(PlcFenceSettings.IsLocalUrl("http://[::1]:8765"), "::1 is a local fence URL");
            check(!PlcFenceSettings.IsLocalUrl("http://192.168.1.5:8765"), "a LAN address is refused (the token must stay on this computer)");
            check(!PlcFenceSettings.IsLocalUrl("http://127.0.0.1.example.com"), "a look-alike host name is refused");
            check(!PlcFenceSettings.IsLocalUrl("ftp://127.0.0.1"), "only http(s) is accepted");
        }

        /// <summary>
        /// The tool itself needs Siemens.Engineering, so it can't run here. Pin its shape instead: with the
        /// setting off, the fence service is never created and the import runs on the old path.
        /// </summary>
        private static void RunDisabledPathInSource(Action<bool, string> check, Action<string, string> skip)
        {
            var path = FindSource(Path.Combine("src", "TiaMcpServer", "ModelContextProtocol", "McpServer.Documents.cs"));
            if (path == null)
            {
                skip("plc-fence disabled path in ImportBlocksFromDocuments", "engine source not found");
                return;
            }
            var src = File.ReadAllText(path);
            int gate = src.IndexOf("if (PlcFenceSettings.Enabled)", StringComparison.Ordinal);
            int create = src.IndexOf("PlcFenceHttpService.FromSettings()", StringComparison.Ordinal);
            int elseImport = src.IndexOf("imported = await Task.Run(() => Portal.ImportBlocksFromDocuments(", StringComparison.Ordinal);
            check(gate > 0, "ImportBlocksFromDocuments checks PlcFenceSettings.Enabled");
            check(create > gate && src.IndexOf("PlcFenceHttpService.FromSettings()", create + 1, StringComparison.Ordinal) < 0,
                "the fence service is created in one place only, inside the Enabled branch");
            check(elseImport > create, "the disabled path imports directly, as before");
        }

        // ---------- allowed / approved ----------

        private static void RunAllow(Action<bool, string> check)
        {
            using (var dir = new TempDocs())
            {
                dir.Write("FB_Pump.s7dcl", "FUNCTION_BLOCK FB_Pump");
                dir.Write("FB_Pump.s7res", "texts");
                dir.Write("Notes.txt", "not imported");
                var fence = new MockFence { Check = _ => Answer("allow", "test setup") };
                var call = NewCall(fence, dir.Path, out var imports);
                var outcome = Run(call);

                check(!outcome.Stopped && imports.Count == 1, "allow: the import runs exactly once");
                check(fence.UseCalls == 0, "allow: no approval to spend, so no /use call");
                var req = fence.LastCheck!;
                check(req["version"]?.GetValue<string>() == "1", "request carries version 1");
                check(req["caller"]?.GetValue<string>() == "TiaMcpServer", "request names the caller");
                check(req["operation"]?.GetValue<string>() == "import", "operation is import");
                check(req["tool_name"]?.GetValue<string>() == "ImportBlocksFromDocuments", "tool_name is the real tool");
                check(req["target_plc"]?["project"]?.GetValue<string>() == "Line3_test" && req["target_plc"]?["cpu"]?.GetValue<string>() == "PLC_1",
                    "target_plc is project + CPU");
                var files = req["files"] as JsonArray;
                check(files != null && files.Count == 2
                      && files[0]?["path"]?.GetValue<string>() == "FB_Pump.s7dcl"
                      && files[1]?["path"]?.GetValue<string>() == "FB_Pump.s7res"
                      && files[0]?["sha256"]?.GetValue<string>().Length == 64,
                    "files are the .s7dcl and its .s7res, with SHA-256, nothing else from the folder");
                check((req["blocks"] as JsonArray)?.Count == 1, "one block per .s7dcl");
                check(req["safety_blocks"]?.GetValue<string>() == "unknown", "safety blocks are sent as unknown (the documents are not parsed)");
                check(req["live_download"]?.GetValue<bool>() == false, "an import is not a live download");
            }
        }

        private static void RunApproved(Action<bool, string> check)
        {
            using (var dir = new TempDocs())
            {
                dir.Write("FB_Pump.s7dcl", "FUNCTION_BLOCK FB_Pump");
                int polls = 0;
                var fence = new MockFence
                {
                    Check = _ => Ask(),
                    Status = (_, wait) => { polls++; check(wait >= 1 && wait <= 25, "long poll asks for 1..25 s"); return Status(polls < 3 ? "pending" : "allow"); },
                    Use = _ => Answer("allow", "ok"),
                };
                var call = NewCall(fence, dir.Path, out var imports);
                string? askedUrl = null;
                call.OnAsk = (url, why) => { askedUrl = url; return Task.CompletedTask; };
                var outcome = Run(call);

                check(!outcome.Stopped && imports.Count == 1, "approved: the import runs exactly once");
                check(askedUrl == "http://127.0.0.1:8765/", "the approval URL is passed on so a person can find it");
                check(fence.UseCalls == 1, "approved: the approval is spent once, right before the import");
                check(fence.UseCallsBeforeImport == 1, "/use happens before the import, not after");
                check(fence.LastUse?["files"]?.ToJsonString() == fence.LastCheck?["files"]?.ToJsonString(),
                    "/use sends the same files as /check");
                check(outcome.Meta["decision"]?.GetValue<string>() == "approved" && outcome.Meta["requestId"]?.GetValue<string>() == "req-0123456789abcdef",
                    "meta records the approval and its request id");
            }
        }

        // ---------- stop cases ----------

        private static void RunStopCases(Action<bool, string> check)
        {
            Expect(check, "block", f => f.Check = _ => Answer("block", "Real PLCs are read-only."), "Real PLCs are read-only.");
            Expect(check, "denied by a person", f => { f.Check = _ => Ask(); f.Status = (_, __) => Status("block", "Denied on the approval page."); }, "Denied");
            Expect(check, "expired", f => { f.Check = _ => Ask(); f.Status = (_, __) => Status("expired"); }, "expired");
            Expect(check, "/use refused (already used)", f => { f.Check = _ => Ask(); f.Status = (_, __) => Status("allow"); f.Use = _ => Answer("block", "Approval already used."); }, "already used");

            Expect(check, "fence not reachable at /check", f => f.Check = _ => throw new PlcFenceException("connection failed"), "could not be reached");
            Expect(check, "fence not reachable while waiting", f => { f.Check = _ => Ask(); f.Status = (_, __) => throw new PlcFenceException("connection failed"); }, "could not be reached");
            Expect(check, "fence not reachable at /use", f => { f.Check = _ => Ask(); f.Status = (_, __) => Status("allow"); f.Use = _ => throw new HttpRequestException("reset"); }, "could not be confirmed");

            Expect(check, "unknown API version", f => f.Check = _ => new JsonObject { ["version"] = "2", ["decision"] = "allow", ["reason"] = "" }, "unknown API version");
            Expect(check, "decision that is not allow/block/ask", f => f.Check = _ => Answer("maybe", ""), "not allow, block or ask");
            Expect(check, "empty answer", f => f.Check = _ => new JsonObject(), "unknown API version");
            Expect(check, "ask without request id", f => f.Check = _ => new JsonObject { ["version"] = "1", ["decision"] = "ask", ["reason"] = "", ["expires_at"] = FutureExpiry }, "no request id");
            Expect(check, "ask without expiry", f => f.Check = _ => new JsonObject { ["version"] = "1", ["decision"] = "ask", ["reason"] = "", ["request_id"] = "req-0123456789abcdef" }, "no request id or expiry");
            Expect(check, "unknown status", f => { f.Check = _ => Ask(); f.Status = (_, __) => Status("later"); }, "not pending, allow, block or expired");
            Expect(check, "/use with unknown decision", f => { f.Check = _ => Ask(); f.Status = (_, __) => Status("allow"); f.Use = _ => Answer("sure", ""); }, "not accepted");

            Expect(check, "no project / not a PLC", f => f.Check = _ => Answer("allow", ""), "could not tell which project",
                   target: () => null);
            Expect(check, "target read throws", f => f.Check = _ => Answer("allow", ""), "could not read the target",
                   target: () => throw new InvalidOperationException("COM gone"));
            Expect(check, "invalid regexName", f => f.Check = _ => Answer("allow", ""), "could not read the import files",
                   regex: "([");

            var early = PlcFenceOutcome<int>.FromError("TIA_MCP_PLC_FENCE_TOKEN_FILE is not set.");
            check(early.Stopped && early.Message.StartsWith("Stopped by plc-fence: ", StringComparison.Ordinal)
                  && early.Message.EndsWith("Nothing was imported.", StringComparison.Ordinal),
                "settings that can't be used stop with the same message shape");
        }

        private static void RunChangedInputs(Action<bool, string> check)
        {
            // Each case changes something while the person is approving; the check before the import must catch it.
            ChangedWhileWaiting(check, ".s7dcl edited", d => d.Write("FB_Pump.s7dcl", "FUNCTION_BLOCK FB_Pump // edited"), "files changed");
            ChangedWhileWaiting(check, ".s7res edited", d => d.Write("FB_Pump.s7res", "other texts"), "files changed");
            ChangedWhileWaiting(check, "new .s7dcl added", d => d.Write("FB_Extra.s7dcl", "FUNCTION_BLOCK FB_Extra"), "files changed");
            ChangedWhileWaiting(check, ".s7res removed", d => File.Delete(System.IO.Path.Combine(d.Path, "FB_Pump.s7res")), "files changed");
            ChangedWhileWaiting(check, "unrelated file added (reverse sentinel)", d => d.Write("readme.txt", "x"), null);

            ChangedTarget(check, "another project opened", new PlcFenceTarget("Line4_live", @"C:\p\Line4.ap21", "PLC_1", "PLC_1", "Pumps", "Pumps"));
            ChangedTarget(check, "another PLC", new PlcFenceTarget("Line3_test", @"C:\p\Line3.ap21", "PLC_2", "PLC_1", "Pumps", "Pumps"));
            ChangedTarget(check, "group gone (would fall back to root)", new PlcFenceTarget("Line3_test", @"C:\p\Line3.ap21", "PLC_1", "PLC_1", "Pumps", ""));
            ChangedTarget(check, "project closed", null);
        }

        private static void RunTimeouts(Action<bool, string> check)
        {
            // A person who never answers: the local time limit stops it, with a fake clock so the test is instant.
            using (var dir = new TempDocs())
            {
                dir.Write("FB_Pump.s7dcl", "x");
                var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
                var fence = new MockFence { Check = _ => Ask(FutureExpiry), Status = (_, wait) => { now = now.AddSeconds(wait); return Status("pending"); } };
                var call = NewCall(fence, dir.Path, out var imports);
                call.Now = () => now;
                call.MaxWait = TimeSpan.FromSeconds(60);
                var outcome = Run(call);
                check(outcome.Stopped && outcome.Reason.Contains("time limit") && imports.Count == 0, "timeout: stopped, import never invoked");
                check(fence.UseCalls == 0, "timeout: nothing is spent");
                check(fence.StatusCalls >= 3 && fence.StatusCalls <= 4, "timeout: waits in long polls, not a busy loop");
            }

            // The fence's own expiry is shorter than the local limit: it wins.
            using (var dir = new TempDocs())
            {
                dir.Write("FB_Pump.s7dcl", "x");
                var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
                var fence = new MockFence { Check = _ => Ask("2027-01-01T12:00:30Z"), Status = (_, wait) => { now = now.AddSeconds(wait); return Status("pending"); } };
                var call = NewCall(fence, dir.Path, out var imports);
                call.Now = () => now;
                call.MaxWait = TimeSpan.FromHours(1);
                var outcome = Run(call);
                check(outcome.Stopped && imports.Count == 0 && fence.StatusCalls == 2, "the fence's expires_at ends the wait");
            }

            // A fence that answers "pending" at once is not polled in a tight loop.
            using (var dir = new TempDocs())
            {
                dir.Write("FB_Pump.s7dcl", "x");
                var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
                int delays = 0;
                var fence = new MockFence { Check = _ => Ask(FutureExpiry) };
                // Safety valve so a broken pacing fails the check instead of hanging the suite.
                fence.Status = (_, __) => fence.StatusCalls > 50 ? throw new PlcFenceException("busy loop") : Status("pending");
                var call = NewCall(fence, dir.Path, out var imports);
                call.Now = () => now;
                call.Delay = (t, ct) => { delays++; now = now + t; return Task.CompletedTask; };
                call.MaxWait = TimeSpan.FromSeconds(5);
                var outcome = Run(call);
                check(outcome.Stopped && imports.Count == 0 && delays >= 4 && fence.StatusCalls <= 6, "an instant 'pending' is paced at about one poll a second");
            }
        }

        private static void RunLockIsReleasedWhileWaiting(Action<bool, string> check)
        {
            using (var dir = new TempDocs())
            {
                dir.Write("FB_Pump.s7dcl", "x");
                bool otherClientGotLock = false, heldAtImport = false;
                var heldAtRead = new List<bool>();
                var fence = new MockFence
                {
                    Check = _ => Ask(),
                    Status = (_, __) =>
                    {
                        // Another client's tool call, while a person is approving.
                        otherClientGotLock = PortalGate.Gate.Wait(0);
                        if (otherClientGotLock) PortalGate.Gate.Release();
                        return Status("allow");
                    },
                    Use = _ => Answer("allow", ""),
                };

                async Task<PlcFenceOutcome<int>> AsGatedTool()
                {
                    var holder = await PortalGate.EnterAsync(CancellationToken.None);
                    try
                    {
                        var call = NewCall(fence, dir.Path, out _);
                        var read = call.ReadTarget;
                        call.ReadTarget = () => { heldAtRead.Add(PortalGate.HeldHere); return read(); };
                        call.Import = () => { heldAtImport = PortalGate.HeldHere; return Task.FromResult(1); };
                        return await PlcFenceImportGuard.RunAsync(call, CancellationToken.None);
                    }
                    finally
                    {
                        PortalGate.Exit(holder);
                    }
                }

                var outcome = AsGatedTool().GetAwaiter().GetResult();
                check(!outcome.Stopped, "gated approved import goes through");
                check(otherClientGotLock, "while waiting for a person, the Portal lock is free for other clients");
                check(heldAtRead.Count == 2 && heldAtRead.All(h => h), "target is read with the lock held, before and after the wait");
                check(heldAtImport, "the import runs with the lock held again");
                check(PortalGate.Gate.CurrentCount == 1, "the lock is released exactly once at the end");
            }

            // Not gated (CLI path, tests): RunOutsideAsync must not touch the lock count.
            int before = PortalGate.Gate.CurrentCount;
            var r = PortalGate.RunOutsideAsync(() => Task.FromResult(7), CancellationToken.None).GetAwaiter().GetResult();
            check(r == 7 && PortalGate.Gate.CurrentCount == before, "outside a gated call, RunOutsideAsync leaves the lock alone");
        }

        private static void RunHttpService(Action<bool, string> check)
        {
            var handler = new FakeHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath == "/check")
                    return Json(HttpStatusCode.OK, "{\"version\":\"1\",\"decision\":\"allow\",\"reason\":\"ok\"}");
                if (req.RequestUri.AbsolutePath.EndsWith("/use", StringComparison.Ordinal))
                    return Json(HttpStatusCode.Unauthorized, "{\"version\":\"1\",\"decision\":\"block\",\"reason\":\"Missing or wrong check token.\"}");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") };
            });
            using (var svc = new PlcFenceHttpService("http://127.0.0.1:8765/", "secret-token", handler))
            {
                var ok = svc.CheckAsync(new JsonObject { ["version"] = "1" }, CancellationToken.None).GetAwaiter().GetResult();
                check(ok["decision"]?.GetValue<string>() == "allow", "HTTP: a 200 JSON answer is returned");
                check(handler.LastAuth == "Bearer secret-token", "HTTP: the check token goes in the Authorization header");
                check(handler.LastMethod == HttpMethod.Post && handler.LastBody!.Contains("\"version\":\"1\""), "HTTP: /check is a JSON POST");

                var use = Throws(() => svc.UseAsync("req-0123456789abcdef", new JsonObject(), CancellationToken.None));
                check(use != null && use.Message.Contains("401") && use.Message.Contains("wrong check token"), "HTTP: non-200 fails with the fence's reason");
                check(use != null && !use.Message.Contains("secret-token"), "HTTP: the token never appears in an error");

                var bad = Throws(() => svc.StatusAsync("req-0123456789abcdef", 25, CancellationToken.None));
                check(bad != null, "HTTP: an answer that is not JSON fails");
                check(handler.LastUri!.Contains("/check/req-0123456789abcdef?wait=25"), "HTTP: status uses GET /check/{id}?wait=N");
            }

            using (var svc = new PlcFenceHttpService("http://127.0.0.1:8765", "t", new FakeHandler(_ => throw new HttpRequestException("refused"))))
            {
                var e = Throws(() => svc.CheckAsync(new JsonObject(), CancellationToken.None));
                check(e != null && e.Message.Contains("connection failed"), "HTTP: connection refused fails");
            }
        }

        // ---------- helpers ----------

        private static void Expect(Action<bool, string> check, string name, Action<MockFence> setup, string reasonPart,
                                   Func<PlcFenceTarget?>? target = null, string regex = "")
        {
            using (var dir = new TempDocs())
            {
                dir.Write("FB_Pump.s7dcl", "x");
                var fence = new MockFence();
                setup(fence);
                var call = NewCall(fence, dir.Path, out var imports);
                if (target != null) call.ReadTarget = target;
                call.RegexName = regex;
                PlcFenceOutcome<int>? outcome = null;
                Exception? thrown = null;
                try { outcome = Run(call); } catch (Exception ex) { thrown = ex; }
                check(thrown == null, $"stop case '{name}': the guard returns, it does not throw ({thrown?.Message})");
                check(outcome != null && outcome.Stopped, $"stop case '{name}': stopped");
                check(imports.Count == 0, $"stop case '{name}': the import callback was never invoked");
                check(outcome != null && outcome.Reason.IndexOf(reasonPart, StringComparison.OrdinalIgnoreCase) >= 0,
                    $"stop case '{name}': reason mentions '{reasonPart}' (got '{outcome?.Reason}')");
                check(outcome != null && outcome.Message.StartsWith("Stopped by plc-fence: ", StringComparison.Ordinal),
                    $"stop case '{name}': tool text starts with 'Stopped by plc-fence:'");
            }
        }

        private static void ChangedWhileWaiting(Action<bool, string> check, string name, Action<TempDocs> change, string? reasonPart)
        {
            using (var dir = new TempDocs())
            {
                dir.Write("FB_Pump.s7dcl", "FUNCTION_BLOCK FB_Pump");
                dir.Write("FB_Pump.s7res", "texts");
                var fence = new MockFence
                {
                    Check = _ => Ask(),
                    Status = (_, __) => { change(dir); return Status("allow"); },
                    Use = _ => Answer("allow", ""),
                };
                var call = NewCall(fence, dir.Path, out var imports);
                var outcome = Run(call);
                if (reasonPart == null)
                {
                    check(!outcome.Stopped && imports.Count == 1, $"changed input '{name}': still imports once");
                    return;
                }
                check(outcome.Stopped && imports.Count == 0, $"changed input '{name}': stopped, import never invoked");
                check(fence.UseCalls == 0, $"changed input '{name}': the approval is not spent on other content");
                check(outcome.Reason.Contains(reasonPart), $"changed input '{name}': reason says '{reasonPart}'");
            }
        }

        private static void ChangedTarget(Action<bool, string> check, string name, PlcFenceTarget? second)
        {
            using (var dir = new TempDocs())
            {
                dir.Write("FB_Pump.s7dcl", "x");
                var fence = new MockFence { Check = _ => Ask(), Status = (_, __) => Status("allow"), Use = _ => Answer("allow", "") };
                var call = NewCall(fence, dir.Path, out var imports);
                int reads = 0;
                call.ReadTarget = () => ++reads == 1 ? Target() : second;
                var outcome = Run(call);
                check(outcome.Stopped && imports.Count == 0 && outcome.Reason.Contains("target changed"),
                    $"changed target '{name}': stopped, import never invoked");
                check(fence.UseCalls == 0, $"changed target '{name}': the approval is not spent");
            }
        }

        private static PlcFenceTarget Target()
            => new PlcFenceTarget("Line3_test", @"C:\p\Line3.ap21", "PLC_1", "PLC_1", "Pumps", "Pumps");

        private static PlcFenceImportCall<int> NewCall(MockFence fence, string dir, out List<int> imports)
        {
            var list = new List<int>();
            imports = list;
            fence.ImportsSoFar = () => list.Count;
            return new PlcFenceImportCall<int>
            {
                Fence = fence,
                ToolName = "ImportBlocksFromDocuments",
                ImportPath = dir,
                RegexName = "",
                ReadTarget = Target,
                Import = () => { list.Add(1); return Task.FromResult(list.Count); },
                Delay = (t, ct) => Task.CompletedTask,
            };
        }

        private static PlcFenceOutcome<int> Run(PlcFenceImportCall<int> call)
            => PlcFenceImportGuard.RunAsync(call, CancellationToken.None).GetAwaiter().GetResult();

        private static JsonObject Answer(string decision, string reason)
            => new JsonObject { ["version"] = "1", ["decision"] = decision, ["reason"] = reason };

        private static JsonObject Ask(string expires = FutureExpiry)
            => new JsonObject
            {
                ["version"] = "1", ["decision"] = "ask", ["reason"] = "Imports to a test setup need a person.",
                ["request_id"] = "req-0123456789abcdef", ["approval_url"] = "http://127.0.0.1:8765/", ["expires_at"] = expires,
            };

        private static JsonObject Status(string status, string reason = "")
            => new JsonObject { ["version"] = "1", ["request_id"] = "req-0123456789abcdef", ["status"] = status, ["reason"] = reason };

        private static Exception? Throws(Func<Task> f)
        {
            try { f().GetAwaiter().GetResult(); return null; } catch (Exception ex) { return ex; }
        }

        private static HttpResponseMessage Json(HttpStatusCode code, string body)
            => new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private static string? FindSource(string relative)
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null)
            {
                var p = System.IO.Path.Combine(d.FullName, relative);
                if (File.Exists(p)) return p;
                d = d.Parent;
            }
            return null;
        }

        private sealed class MockFence : IPlcFenceService
        {
            public Func<JsonObject, JsonObject> Check = _ => throw new InvalidOperationException("no /check answer set");
            public Func<string, int, JsonObject> Status = (_, __) => throw new InvalidOperationException("no status answer set");
            public Func<JsonObject, JsonObject> Use = _ => throw new InvalidOperationException("no /use answer set");
            public Func<int> ImportsSoFar = () => 0;
            public JsonObject? LastCheck, LastUse;
            public int StatusCalls, UseCalls, UseCallsBeforeImport;

            public Task<JsonObject> CheckAsync(JsonObject request, CancellationToken ct)
            {
                LastCheck = (JsonObject)JsonNode.Parse(request.ToJsonString())!;
                return Task.FromResult(Check(request));
            }

            public Task<JsonObject> StatusAsync(string requestId, int waitSeconds, CancellationToken ct)
            {
                StatusCalls++;
                return Task.FromResult(Status(requestId, waitSeconds));
            }

            public Task<JsonObject> UseAsync(string requestId, JsonObject request, CancellationToken ct)
            {
                UseCalls++;
                if (ImportsSoFar() == 0) UseCallsBeforeImport++;
                LastUse = (JsonObject)JsonNode.Parse(request.ToJsonString())!;
                return Task.FromResult(Use(request));
            }
        }

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;
            public string? LastAuth, LastBody, LastUri;
            public HttpMethod? LastMethod;
            public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) { _answer = answer; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                LastAuth = request.Headers.Authorization?.ToString();
                LastMethod = request.Method;
                LastUri = request.RequestUri?.ToString();
                LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync();
                return _answer(request);
            }
        }

        private sealed class TempDocs : IDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "plcfence-" + Guid.NewGuid().ToString("N"));
            public TempDocs() { Directory.CreateDirectory(Path); }
            public void Write(string name, string text) => File.WriteAllText(System.IO.Path.Combine(Path, name), text, new UTF8Encoding(true));
            public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
        }
    }
}
