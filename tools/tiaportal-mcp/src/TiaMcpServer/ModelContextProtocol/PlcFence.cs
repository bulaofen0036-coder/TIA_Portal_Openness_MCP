using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TiaMcpServer.ModelContextProtocol
{
    /// <summary>
    /// Optional plc-fence check for program changes (https://github.com/RGFard/plc-fence, docs/check-api.md).
    ///
    /// Off by default. Turned on with <c>--plc-fence</c> or <c>TIA_MCP_PLC_FENCE=1</c>. When it is off, nothing
    /// in this file runs: no fence service, no network call, no file hashing. When it is on, it runs after
    /// the existing safeguards (read-only mode, the tool's own checks) and it can only stop a change, never
    /// allow one that would otherwise be refused.
    ///
    /// This first version covers ImportBlocksFromDocuments only.
    ///
    /// Zero dependencies (no Siemens, no MCP SDK) so the offline suite can run every stop case against a mock.
    /// </summary>
    public static class PlcFenceSettings
    {
        public const string DefaultUrl = "http://127.0.0.1:8765";
        public const int DefaultMaxWaitSeconds = 900;

        private static bool _cliOn;

        /// <summary>Applies the CLI --plc-fence flag. Call before building the host.</summary>
        public static void EnableFromCli(bool on) { if (on) _cliOn = true; }

        public static bool Enabled => _cliOn || IsTrueText(Environment.GetEnvironmentVariable("TIA_MCP_PLC_FENCE"));

        /// <summary>TIA_MCP_PLC_FENCE_URL, default http://127.0.0.1:8765. Must be on this computer.</summary>
        public static string Url
        {
            get
            {
                var v = Environment.GetEnvironmentVariable("TIA_MCP_PLC_FENCE_URL");
                return string.IsNullOrWhiteSpace(v) ? DefaultUrl : v!.Trim().TrimEnd('/');
            }
        }

        /// <summary>TIA_MCP_PLC_FENCE_TOKEN_FILE: the fence's .fence_secrets/check_token. Required when enabled.</summary>
        public static string? TokenFile
        {
            get
            {
                var v = Environment.GetEnvironmentVariable("TIA_MCP_PLC_FENCE_TOKEN_FILE");
                return string.IsNullOrWhiteSpace(v) ? null : v!.Trim();
            }
        }

        /// <summary>TIA_MCP_PLC_FENCE_MAX_WAIT_SECONDS (1..3600, default 900): longest wait for a person.</summary>
        public static TimeSpan MaxWait
        {
            get
            {
                var v = Environment.GetEnvironmentVariable("TIA_MCP_PLC_FENCE_MAX_WAIT_SECONDS");
                if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s >= 1)
                    return TimeSpan.FromSeconds(Math.Min(s, 3600));
                return TimeSpan.FromSeconds(DefaultMaxWaitSeconds);
            }
        }

        /// <summary>Only loopback addresses: the check token must not leave this computer.</summary>
        public static bool IsLocalUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
            if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return false;
            var host = u.Host.Trim('[', ']');
            return host == "127.0.0.1" || host == "::1" || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsTrueText(string? s)
        {
            s = s?.Trim();
            return string.Equals(s, "1", StringComparison.Ordinal)
                || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "yes", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The three calls of the plc-fence check API v1. Any exception (timeout, connection refused,
    /// non-200, unreadable JSON) is treated by the guard as a stop.
    /// </summary>
    public interface IPlcFenceService
    {
        Task<JsonObject> CheckAsync(JsonObject request, CancellationToken cancellationToken);
        Task<JsonObject> StatusAsync(string requestId, int waitSeconds, CancellationToken cancellationToken);
        Task<JsonObject> UseAsync(string requestId, JsonObject request, CancellationToken cancellationToken);
    }

    /// <summary>A failure talking to the fence. Its message is shown to the caller.</summary>
    public sealed class PlcFenceException : Exception
    {
        public PlcFenceException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>Where an import would write. Read once before the check and again right before the import.</summary>
    public sealed class PlcFenceTarget
    {
        public PlcFenceTarget(string project, string projectPath, string cpu, string softwarePath, string groupPath, string resolvedGroup)
        {
            Project = project ?? "";
            ProjectPath = projectPath ?? "";
            Cpu = cpu ?? "";
            SoftwarePath = softwarePath ?? "";
            GroupPath = groupPath ?? "";
            ResolvedGroup = resolvedGroup ?? "";
        }

        public string Project { get; }
        public string ProjectPath { get; }
        public string Cpu { get; }
        public string SoftwarePath { get; }
        public string GroupPath { get; }
        /// <summary>Name of the block group the import will use; empty = the root "Program blocks".</summary>
        public string ResolvedGroup { get; }

        public string Describe()
            => $"{Project}/{Cpu}, group '{(ResolvedGroup.Length == 0 ? "(root)" : ResolvedGroup)}'";

        public bool SameAs(PlcFenceTarget? other)
            => other != null
               && string.Equals(Project, other.Project, StringComparison.Ordinal)
               && string.Equals(ProjectPath, other.ProjectPath, StringComparison.OrdinalIgnoreCase)
               && string.Equals(Cpu, other.Cpu, StringComparison.Ordinal)
               && string.Equals(SoftwarePath, other.SoftwarePath, StringComparison.Ordinal)
               && string.Equals(GroupPath, other.GroupPath, StringComparison.Ordinal)
               && string.Equals(ResolvedGroup, other.ResolvedGroup, StringComparison.Ordinal);
    }

    public sealed class PlcFenceFile
    {
        public PlcFenceFile(string path, string sha256) { Path = path; Sha256 = sha256; }
        public string Path { get; }
        public string Sha256 { get; }
    }

    /// <summary>The files ImportBlocksFromDocuments will read, with their SHA-256.</summary>
    public static class PlcFenceDocumentFiles
    {
        /// <summary>
        /// Same selection as the import: top-level *.s7dcl whose name (without extension) matches
        /// <paramref name="regexName"/>, plus the .s7res files that belong to each (Name.s7res and Name.*.s7res).
        /// Paths are file names relative to <paramref name="importPath"/>, sorted.
        /// A missing directory gives an empty list; the import then reports it as before.
        /// </summary>
        public static List<PlcFenceFile> Collect(string importPath, string regexName)
        {
            var result = new List<PlcFenceFile>();
            if (string.IsNullOrWhiteSpace(importPath) || !Directory.Exists(importPath)) return result;

            var rx = string.IsNullOrWhiteSpace(regexName) ? null : new Regex(regexName);
            var names = new List<string>();
            foreach (var f in Directory.GetFiles(importPath, "*.s7dcl", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(f);
                if (rx != null && !rx.IsMatch(name)) continue;
                names.Add(name);
                result.Add(Hash(f));
            }

            var resFiles = Directory.GetFiles(importPath, "*.s7res", SearchOption.TopDirectoryOnly);
            foreach (var r in resFiles)
            {
                var file = Path.GetFileName(r);
                if (names.Any(n => string.Equals(file, n + ".s7res", StringComparison.OrdinalIgnoreCase)
                                || file.StartsWith(n + ".", StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(Hash(r));
                }
            }

            result.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            return result;
        }

        /// <summary>Block names as the import would try them (one per .s7dcl).</summary>
        public static List<string> BlockNames(IEnumerable<PlcFenceFile> files)
            => files.Where(f => f.Path.EndsWith(".s7dcl", StringComparison.OrdinalIgnoreCase))
                    .Select(f => Path.GetFileNameWithoutExtension(f.Path))
                    .ToList();

        public static bool Same(IReadOnlyList<PlcFenceFile> a, IReadOnlyList<PlcFenceFile> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i].Path, b[i].Path, StringComparison.Ordinal)) return false;
                if (!string.Equals(a[i].Sha256, b[i].Sha256, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        internal static JsonArray ToJson(IEnumerable<PlcFenceFile> files)
            => new JsonArray(files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["sha256"] = f.Sha256 }).ToArray());

        private static PlcFenceFile Hash(string fullPath)
        {
            using (var sha = SHA256.Create())
            using (var s = File.OpenRead(fullPath))
            {
                var bytes = sha.ComputeHash(s);
                var sb = new StringBuilder(64);
                foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return new PlcFenceFile(Path.GetFileName(fullPath), sb.ToString());
            }
        }
    }

    /// <summary>One guarded import: what to check, how to read the target and files, and the import itself.</summary>
    public sealed class PlcFenceImportCall<T>
    {
        public IPlcFenceService Fence { get; set; } = null!;
        public string ToolName { get; set; } = "";
        public string ImportPath { get; set; } = "";
        public string RegexName { get; set; } = "";
        /// <summary>Reads the target from TIA Portal. Called with the Portal lock held. null = can't tell.</summary>
        public Func<PlcFenceTarget?> ReadTarget { get; set; } = null!;
        /// <summary>The import. Called at most once, only after every check passed.</summary>
        public Func<Task<T>> Import { get; set; } = null!;
        /// <summary>Told when a person has to approve (approval URL, reason). Optional.</summary>
        public Func<string, string, Task>? OnAsk { get; set; }
        public TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(PlcFenceSettings.DefaultMaxWaitSeconds);
        /// <summary>Clock and pause, replaceable in tests.</summary>
        public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
        public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (t, ct) => Task.Delay(t, ct);
    }

    public sealed class PlcFenceOutcome<T>
    {
        public bool Stopped { get; private set; }
        public string Reason { get; private set; } = "";
        public T Value { get; private set; } = default!;
        /// <summary>What to add to the tool's meta: decision, rule, request id, reason.</summary>
        public JsonObject Meta { get; private set; } = new JsonObject();

        /// <summary>A stop that happened before the guard could run (settings not usable).</summary>
        public static PlcFenceOutcome<T> FromError(string reason) => Stop(reason, new JsonObject());

        internal static PlcFenceOutcome<T> Stop(string reason, JsonObject meta)
        {
            meta["stopped"] = true;
            meta["reason"] = reason;
            return new PlcFenceOutcome<T> { Stopped = true, Reason = reason, Meta = meta };
        }

        internal static PlcFenceOutcome<T> Done(T value, JsonObject meta)
        {
            meta["stopped"] = false;
            return new PlcFenceOutcome<T> { Value = value, Meta = meta };
        }

        /// <summary>The text the tool returns when it stopped.</summary>
        public string Message => $"Stopped by plc-fence: {Reason} Nothing was imported.";
    }

    /// <summary>
    /// check → (wait outside the Portal lock) → recheck target and files → use → import.
    /// Any answer that is not a clear yes stops before <see cref="PlcFenceImportCall{T}.Import"/> is called.
    /// </summary>
    public static class PlcFenceImportGuard
    {
        public const string Caller = "TiaMcpServer";
        private const string Version = "1";
        private const int LongPollSeconds = 25;
        private static readonly TimeSpan MinPollGap = TimeSpan.FromSeconds(1);

        public static async Task<PlcFenceOutcome<T>> RunAsync<T>(PlcFenceImportCall<T> call, CancellationToken cancellationToken)
        {
            if (call == null) throw new ArgumentNullException(nameof(call));
            var meta = new JsonObject();

            // 1. What would be changed, read with the lock held.
            PlcFenceTarget? target;
            List<PlcFenceFile> files;
            try
            {
                target = call.ReadTarget();
            }
            catch (Exception ex)
            {
                return PlcFenceOutcome<T>.Stop($"could not read the target project / PLC ({ex.Message}).", meta);
            }
            if (target == null || target.Project.Length == 0 || target.Cpu.Length == 0)
            {
                return PlcFenceOutcome<T>.Stop("could not tell which project and PLC the import would change "
                    + "(is a project open, and does softwarePath point to a PLC?).", meta);
            }
            try
            {
                files = PlcFenceDocumentFiles.Collect(call.ImportPath, call.RegexName);
            }
            catch (Exception ex)
            {
                return PlcFenceOutcome<T>.Stop($"could not read the import files ({ex.Message}).", meta);
            }
            meta["target"] = target.Describe();
            meta["files"] = files.Count;

            // 2. Ask the fence.
            var request = BuildCheckRequest(call.ToolName, target, files, call.ImportPath);
            JsonObject answer;
            try
            {
                answer = await call.Fence.CheckAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                return PlcFenceOutcome<T>.Stop($"the fence could not be reached or gave no valid answer ({ex.Message}).", meta);
            }

            if (Text(answer, "version") != Version)
                return PlcFenceOutcome<T>.Stop("the fence answered with an unknown API version.", meta);
            var decision = Text(answer, "decision");
            var reason = Short(Text(answer, "reason"));
            meta["decision"] = decision;
            if (Text(answer, "rule") is string rule) meta["rule"] = rule;

            string? requestId = null;
            if (decision == "allow")
            {
                // allowed by rule, nothing to wait for
            }
            else if (decision == "block")
            {
                return PlcFenceOutcome<T>.Stop(reason ?? "blocked by the rules.", meta);
            }
            else if (decision == "ask")
            {
                requestId = Text(answer, "request_id");
                var url = Text(answer, "approval_url") ?? "";
                if (string.IsNullOrEmpty(requestId) || !TryTime(Text(answer, "expires_at"), out var expiresAt))
                    return PlcFenceOutcome<T>.Stop("the fence asked for approval but sent no request id or expiry.", meta);
                meta["requestId"] = requestId;
                meta["approvalUrl"] = url;

                // 3. Wait for the person WITHOUT the Portal lock, so other clients can still read the project.
                string? waitStop = await PortalGate.RunOutsideAsync(
                    () => WaitForApprovalAsync(call, requestId!, url, reason ?? "", expiresAt, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                if (waitStop != null)
                    return PlcFenceOutcome<T>.Stop(waitStop, meta);
                meta["decision"] = "approved";
            }
            else
            {
                return PlcFenceOutcome<T>.Stop("the fence gave an answer that is not allow, block or ask.", meta);
            }

            // 4. Lock held again: is it still the same project, PLC and group, and the same files?
            PlcFenceTarget? nowTarget;
            List<PlcFenceFile> nowFiles;
            try
            {
                nowTarget = call.ReadTarget();
                nowFiles = PlcFenceDocumentFiles.Collect(call.ImportPath, call.RegexName);
            }
            catch (Exception ex)
            {
                return PlcFenceOutcome<T>.Stop($"could not recheck the target or files before importing ({ex.Message}).", meta);
            }
            if (!target.SameAs(nowTarget))
            {
                return PlcFenceOutcome<T>.Stop("the target changed after the check (was "
                    + target.Describe() + ", now " + (nowTarget?.Describe() ?? "unknown") + ").", meta);
            }
            if (!PlcFenceDocumentFiles.Same(files, nowFiles))
            {
                return PlcFenceOutcome<T>.Stop("the import files changed after the check. Run the import again to get a new approval.", meta);
            }

            // 5. Spend the approval (single use, same hashes), right before the change.
            if (requestId != null)
            {
                JsonObject used;
                try
                {
                    var useBody = new JsonObject { ["version"] = Version, ["files"] = PlcFenceDocumentFiles.ToJson(nowFiles) };
                    used = await call.Fence.UseAsync(requestId, useBody, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    return PlcFenceOutcome<T>.Stop($"the approval could not be confirmed ({ex.Message}).", meta);
                }
                if (Text(used, "version") != Version)
                    return PlcFenceOutcome<T>.Stop("the fence answered with an unknown API version.", meta);
                if (Text(used, "decision") != "allow")
                    return PlcFenceOutcome<T>.Stop(Short(Text(used, "reason")) ?? "the approval was not accepted.", meta);
            }

            // 6. Every check passed.
            var value = await call.Import().ConfigureAwait(false);
            return PlcFenceOutcome<T>.Done(value, meta);
        }

        /// <summary>null = approved; otherwise the stop reason. Runs without the Portal lock.</summary>
        private static async Task<string?> WaitForApprovalAsync<T>(PlcFenceImportCall<T> call, string requestId,
            string url, string reason, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            if (call.OnAsk != null)
            {
                try { await call.OnAsk(url, reason).ConfigureAwait(false); } catch { /* a lost notice must not approve or stop anything */ }
            }

            var deadline = call.Now() + call.MaxWait;
            if (expiresAt < deadline) deadline = expiresAt;

            while (true)
            {
                var remaining = deadline - call.Now();
                if (remaining <= TimeSpan.Zero)
                    return "no approval before the time limit. Nothing was approved.";

                int wait = (int)Math.Max(1, Math.Min(LongPollSeconds, Math.Ceiling(remaining.TotalSeconds)));
                var started = call.Now();
                JsonObject status;
                try
                {
                    status = await call.Fence.StatusAsync(requestId, wait, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    return $"the fence could not be reached while waiting for approval ({ex.Message}).";
                }

                if (Text(status, "version") != Version)
                    return "the fence answered with an unknown API version.";
                switch (Text(status, "status"))
                {
                    case "allow":
                        return null;
                    case "block":
                        return Short(Text(status, "reason")) ?? "a person denied the change.";
                    case "expired":
                        return "the approval request expired.";
                    case "pending":
                        break;
                    default:
                        return "the fence gave a status that is not pending, allow, block or expired.";
                }

                // A fence that answers "pending" at once must not turn this into a busy loop.
                if (call.Now() - started < MinPollGap)
                    await call.Delay(MinPollGap, cancellationToken).ConfigureAwait(false);
            }
        }

        internal static JsonObject BuildCheckRequest(string toolName, PlcFenceTarget target, IReadOnlyList<PlcFenceFile> files, string importPath)
        {
            var blocks = PlcFenceDocumentFiles.BlockNames(files);
            var group = target.ResolvedGroup.Length == 0 ? "(root)" : target.ResolvedGroup;
            var summary = $"{toolName}: {blocks.Count} block document(s) from '{SafeDirName(importPath)}' into {target.Project}/{target.Cpu}, group {group}.";
            if (summary.Length > 500) summary = summary.Substring(0, 500);
            return new JsonObject
            {
                ["version"] = Version,
                ["caller"] = Caller,
                ["tool_name"] = toolName,
                ["operation"] = "import",
                ["target_plc"] = new JsonObject { ["project"] = target.Project, ["cpu"] = target.Cpu },
                ["blocks"] = new JsonArray(blocks.Select(b => (JsonNode)b).ToArray()),
                ["files"] = PlcFenceDocumentFiles.ToJson(files),
                // The documents are not parsed here, so whether they hold F-blocks is not known.
                ["safety_blocks"] = "unknown",
                // An import changes the offline project only; nothing is downloaded.
                ["live_download"] = false,
                ["summary"] = summary,
            };
        }

        private static string SafeDirName(string path)
        {
            try { return new DirectoryInfo(path.TrimEnd('\\', '/')).Name; } catch { return ""; }
        }

        private static string? Text(JsonObject? o, string key)
        {
            try { return o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null; }
            catch { return null; }
        }

        private static string? Short(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s!.Trim();
            return s.Length > 300 ? s.Substring(0, 300) : s;
        }

        private static bool TryTime(string? s, out DateTimeOffset t)
            => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t);
    }
}
