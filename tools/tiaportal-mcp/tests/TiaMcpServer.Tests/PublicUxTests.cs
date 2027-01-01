using System;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Reflection;
using TiaMcpServer.ModelContextProtocol;
using TiaMcpServer.Siemens;

namespace TiaMcpServer.Tests
{
    internal static class PublicUxTests
    {
        private sealed class Row
        {
            public Row(string tag) { Language = new { Culture = CultureInfo.GetCultureInfo(tag) }; }
            public object Language { get; }
            public string Text { get; set; } = "old";
        }

        private enum Event { Down, Up, Tapped }
        private sealed class Handlers
        {
            public int Creates;
            public object? Existing;
            public object? Find(Event e) => Existing;
            public object Create(Event e) { Creates++; return Existing = new object(); }
        }

        private static bool Rejects<T>(Action action, string hint) where T : Exception
        {
            try { action(); }
            catch (T e) { return e.Message.Contains(hint); }
            return false;
        }

        public static void Run(Action<bool, string> check)
        {
            var rows = new[] { new Row("en-US"), new Row("en-AU") };
            int writes = 0;
            bool Write(object target, string value) { writes++; ((Row)target).Text = value; return true; }
            HmiAccess.WriteText(rows, "en-au", "new", Write);
            check(writes == 1 && rows[0].Text == "old" && rows[1].Text == "new", "write the requested language only");
            check(Rejects<InvalidOperationException>(() => HmiAccess.WriteText(rows, "de-DE", "bad", Write), "de-DE"), "missing language");
            check(Rejects<ArgumentException>(() => HmiAccess.WriteText(rows, " ", "bad", Write), "culture"), "blank language");
            check(Rejects<InvalidOperationException>(() => HmiAccess.WriteText(new[] {rows[0], rows[0]}, "en-US", "bad", Write), "Ambiguous"), "duplicate language");
            check(writes == 1 && rows[0].Text == "old", "no fallback write for an explicit language");
            check(Rejects<InvalidOperationException>(() => HmiAccess.WriteText(rows, "en-AU", "not stored", (r,v) => true), "readback"), "setter reporting success must be verified");
            check(Rejects<InvalidOperationException>(() => HmiAccess.WriteText(rows, "en-AU", "new", (r,v) => false), "failed"), "setter failure");
            check(HmiAccess.TextTarget(rows, null) == rows[0], "no language supplied: keep first when zh-CN unavailable");
            var zh = new Row("zh-CN");
            check(HmiAccess.TextTarget(new[] {rows[0], zh}, null) == zh, "no language supplied: prefer zh-CN");

            var handlers = new Handlers();
            object Lookup(string name) => HmiAccess.ButtonEvent(handlers, name, null, out _, out _);
            object? Create(MethodInfo m, object h, object[] args) => m.Invoke(h, args);
            check(Rejects<MissingMemberException>(() => Lookup("Down"), "not found") && handlers.Creates == 0, "description never creates");
            check(Rejects<ArgumentException>(() => Lookup("Pressed"), "Tapped"), "invalid event lists choices");
            check(Rejects<ArgumentException>(() => HmiAccess.ButtonEvent(handlers, "1", Create, out _, out _), "Up") && handlers.Creates == 0, "reject numeric event");
            var createdHandler = HmiAccess.ButtonEvent(handlers, "down", Create, out var created, out var value);
            check(created && (Event)value == Event.Down && handlers.Creates == 1, "explicit ensure creates");
            check(Lookup("Down") == createdHandler && handlers.Creates == 1, "description finds existing event");
            check(HmiAccess.ButtonEvent(handlers, "Down", Create, out created, out _) == createdHandler && !created && handlers.Creates == 1, "ensure is idempotent");

            var root = new { Button = new { Name = "OK", Script = (string?)null }, EventHandlers = handlers };
            check((string?)HmiAccess.ReadPath(root, "Button.Name") == "OK", "valid dotted path");
            check(HmiAccess.ReadPath(root, "Button.Script") == null, "resolved null leaf");
            check(Rejects<MissingMemberException>(() => HmiAccess.ReadPath(root, "Button.Script.X"), "parent"), "null parent");
            check(Rejects<MissingMemberException>(() => HmiAccess.ReadPath(root, "Button.Z"), "Z"), "unknown member");
            check(Rejects<ArgumentException>(() => HmiAccess.ReadPath(root, "EventHandlers[0].EventType"), "Indexing"), "unsupported indexing");
            check(Rejects<ArgumentException>(() => HmiAccess.ReadPath(root, "Button..Name"), "Empty"), "empty segment");

            var names = new[] { "CreatePlcWatchTable", "DeletePlcWatchTable", "GetPlcWatchTables", "ExportPlcWatchTable" };
            string Best(string query) {
                var search = new ToolSearch(query);
                return names.OrderByDescending(n => search.Score(n, "")).First();
            }
            check(Best("监控表") == "GetPlcWatchTables" && Best("watch table") == "GetPlcWatchTables", "prefer inspection");
            check(Best("删除监控表") == "DeletePlcWatchTable" && Best("导出监控表") == "ExportPlcWatchTable", "explicit action");
            check(Best("createplcwatchtable") == "CreatePlcWatchTable", "case-insensitive exact name");
            check(names.All(n => new ToolSearch("xyzzy").Score(n, "") == 0), "no false match");
            check(names.All(n => new ToolSearch("").Score(n, "") == 1), "empty query keeps roster");
            check(Guard.RequireCrossReferenceKind("bLoCk") == "Block", "cross references: block");
            check(Guard.RequireCrossReferenceKind(" Type ") == "Type", "cross references: type");
            foreach (var kind in new string?[] { "Member", "Instance", "Blok", "", "  ", null })
                check(Rejects<PortalException>(() => Guard.RequireCrossReferenceKind(kind), "Block|Type"),
                    $"cross references reject '{kind}' instead of selecting an entire block");
            CheckRoster(check);
        }

        private static void CheckRoster(Action<bool, string> check)
        {
            var path = ToolSafetyTests.FindRepoFile(Path.Combine("manifest", "tools-list.json"));
            check(path != null, "public tool manifest available");
            if (path == null) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var tools = doc.RootElement.GetProperty("tools").EnumerateArray()
                .Select(t => (Name: t.GetProperty("name").GetString()!, Description: t.GetProperty("description").GetString()!))
                .ToArray();
            check(tools.Length == doc.RootElement.GetProperty("toolCount").GetInt32(), "manifest count");
            using var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!, "package-manifest.json")));
            var capabilities = package.RootElement.GetProperty("capabilities");
            var layers = capabilities.GetProperty("mcpToolLayers");
            var actual = doc.RootElement.GetProperty("tools").EnumerateArray().GroupBy(t => t.GetProperty("layer").GetString()!).ToArray();
            check(capabilities.GetProperty("mcpToolCount").GetInt32() == tools.Length && layers.EnumerateObject().Count() == actual.Length,
                "package tool count and layer set match the full roster");
            foreach (var layer in actual)
                check(layers.TryGetProperty(layer.Key, out var count) && count.GetInt32() == layer.Count(),
                    $"package {layer.Key} count must match {layer.Count()} registered tools");
            var kinds = tools.Single(t => t.Name == "DescribeObject").Description;
            check(new[] { "PlcSoftware", "HmiSoftware", "HmiTagTable", "HmiConnection", "HmiScreenItem" }.All(kinds.Contains),
                "#73: DescribeObject advertises the supported PLC and HMI kinds");
            foreach (var file in new[] { "README.md", "README.zh-CN.md", "tools/tiaportal-mcp/skill/SKILL.md" })
            {
                var page = ToolSafetyTests.FindRepoFile(file);
                check(page != null && File.ReadAllText(page).Contains($"**{tools.Length}"), $"current tool count in {file}");
            }
            var cases = new (string Query, string Target)[]
            {
                ("交叉引用", "GetCrossReferences"),
                ("变量表", "GetPlcTagTables"),
                ("监控表", "GetPlcWatchTables"),
                ("按钮事件", "DescribeUnifiedHmiButtonEventScript"),
                ("读取优化DB", "ReadPlcSymbolsS7Plus"),
                ("编译", "CompileSoftware"),
                ("watch table", "GetPlcWatchTables"),
                ("tag table", "GetPlcTagTables"),
                ("button event", "DescribeUnifiedHmiButtonEventScript"),
                ("read optimized DB", "ReadPlcSymbolsS7Plus"),
                ("cross reference", "GetCrossReferences"),
                ("compile", "CompileSoftware"),
                ("GetPlcTagTables", "GetPlcTagTables"),
                ("创建监控表", "CreatePlcWatchTable"),
                ("删除监控表", "DeletePlcWatchTable"),
                ("导出监控表", "ExportPlcWatchTable"),
                ("查看按钮按下事件", "DescribeUnifiedHmiButtonEventScript"),
                ("PLC 编译", "CompileAndDiagnosePlc"),
                ("HMI 编译", "CompileAndDiagnoseHmi"),
            };
            foreach (var test in cases)
            {
                var query = new ToolSearch(test.Query);
                var top = tools.Select(t => (t.Name, Score: query.Score(t.Name, t.Description)))
                    .Where(t => t.Score > 0).OrderByDescending(t => t.Score)
                    .ThenBy(t => t.Name, StringComparer.Ordinal).Take(3);
                check(top.Any(t => t.Name == test.Target), $"FindTools '{test.Query}' top 3 should include {test.Target}");
            }
        }
    }
}
