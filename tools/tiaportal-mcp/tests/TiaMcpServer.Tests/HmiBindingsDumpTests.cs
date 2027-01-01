using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using TiaMcpServer.ModelContextProtocol;

namespace TiaMcpServer.Tests
{
    /// <summary>
    /// Offline cases for DumpUnifiedHmiScreenBindings (PR #80 review follow-up).
    ///
    /// The extraction lives in the zero-dependency HmiBindingsDump class, so these cases feed
    /// synthetic object graphs that mimic the V20 Unified API shape:
    ///  1. MultilingualTextItem carries no direct Culture — the tag is at Language.Culture —
    ///     and every language must come back as { "zh-CN": "...", "en-US": "..." };
    ///  2. a throwing getter, a collection over 200 items and an object past depth 4 must show up
    ///     in failed/truncated with their JSON path and reason instead of vanishing;
    ///  3. the default page is 50 items with hasMore/nextOffset, limit=0 still means all, and the
    ///     outputPath mode (outputAll) emits the complete filtered list.
    ///  4. (2026-12-29 review) Openness's ScriptDynamization throws "not supported for event
    ///     script action" for DynamizationType/PropertyName: those two fields are listed in
    ///     notApplicable and do not make the dump incomplete, while a real getter exception on the
    ///     same fields or the same message on another type stays in failed; depth truncation still
    ///     marks the result incomplete.
    ///  5. (2026-12-29 review) an output-file write failure (outputPath points at an existing
    ///     directory) must leave meta.success=false with meta.error, while a normal export sets
    ///     success=true only after the file was written completely.
    /// </summary>
    internal static class HmiBindingsDumpTests
    {
        // ---- synthetic V20-shaped objects -------------------------------------------------

        private sealed class FakeLanguage
        {
            public FakeLanguage(string tag) { Culture = CultureInfo.GetCultureInfo(tag); }
            public CultureInfo Culture { get; }
        }

        private sealed class FakeTextItem
        {
            public FakeTextItem(string tag, string? text) { Language = new FakeLanguage(tag); Text = text; }
            // Deliberately NO direct Culture property: that is what V20's MultilingualTextItem looks like.
            public FakeLanguage Language { get; }
            public string? Text { get; set; }
        }

        private sealed class FakeMultilingualText
        {
            public FakeMultilingualText(params FakeTextItem[] items) { Items = items; }
            public IEnumerable<FakeTextItem> Items { get; }
        }

        private sealed class FakeRawMultilingualText
        {
            public FakeRawMultilingualText(params object[] items) { Items = items; }
            public IEnumerable<object> Items { get; }
        }

        private class FakeButton
        {
            public string Name { get; set; } = "按钮";
            public object? Text { get; set; }
            public virtual bool Visible { get; set; } = true;
            public object? InputBehavior { get; set; }
            public List<FakeEventHandler>? EventHandlers { get; set; }
        }

        private sealed class FakeBrokenVisibleButton : FakeButton
        {
            public override bool Visible => throw new InvalidOperationException("Visible getter failed");
        }

        private sealed class FakeField
        {
            public string Name { get; set; } = "字段";
        }

        private sealed class FakePlainTextButton
        {
            public string Name { get; set; } = "纯文本";
            public string Text { get; set; } = "";
        }

        private sealed class FakeLabel
        {
            public object? Text { get; set; }
        }

        private sealed class FakeNestedBroken
        {
            public string Name { get; set; } = "Nested";
            public string Value => throw new InvalidOperationException("nested getter failed");
        }

        // Mirrors the V20/V21 ScriptDynamization shape: the script body is readable, but
        // DynamizationType/PropertyName throw Openness's "not supported for event script action".
        private sealed class ScriptDynamization
        {
            private readonly bool _realFailure;
            public ScriptDynamization(bool realFailure = false) { _realFailure = realFailure; }
            public bool Async { get; set; } = true;
            public string ScriptCode { get; set; } = "\r\nHMIRuntime.Tags.SysFct.SetTagValue(\"工艺数据_INT{3}\", 5);\r\n";
            public string? DynamizationType => throw new InvalidOperationException(_realFailure
                ? "getter failed: device not ready"
                : "Error when calling method 'get_DynamizationType' of type 'Siemens.Engineering.HmiUnified.UI.Dynamization.Script.ScriptDynamization'.\r\n\r\nDynamicType field is not supported for event script action");
            public string? PropertyName => throw new InvalidOperationException(_realFailure
                ? "getter failed: device not ready"
                : "Error when calling method 'get_PropertyName' of type 'Siemens.Engineering.HmiUnified.UI.Dynamization.Script.ScriptDynamization'.\r\n\r\nProperty Name field is not supported for event script action");
        }

        private sealed class FakeEventHandler
        {
            public string EventType { get; set; } = "Down";
            public ScriptDynamization? Script { get; set; }
        }

        private sealed class FakeDynamizationLike
        {
            public string? DynamizationType => throw new InvalidOperationException("DynamicType field is not supported for event script action");
            public string? PropertyName => throw new InvalidOperationException("Property Name field is not supported for event script action");
        }

        private sealed class FakeBag
        {
            public List<int> Numbers { get; set; } = new List<int>();
        }

        private sealed class FakeBag2
        {
            public IEnumerable<object> Items { get; set; } = new object[0];
        }

        private sealed class FakeNode
        {
            public FakeNode? Child { get; set; }
            public string Leaf { get; set; } = "leaf";
        }

        private sealed class ThrowingEnumerable : IEnumerable<object>
        {
            public IEnumerator<object> GetEnumerator()
            {
                yield return "a";
                yield return "b";
                throw new InvalidOperationException("enum broke");
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class FakeScreen
        {
            public string Name { get; set; } = "工艺流程";
            public int Width { get; set; } = 1280;
            public int Height { get; set; } = 720;
            public List<object> ScreenItems { get; set; } = new List<object>();
        }

        // ---- entry -----------------------------------------------------------------------

        public static void Run(Action<bool, string> check)
        {
            RunMultilingualTextCases(check);
            RunDiagnosticsCases(check);
            RunPagingCases(check);
            RunEventScriptFieldCases(check);
            RunExportCases(check);
        }

        // ---- 1. language map -------------------------------------------------------------

        private static void RunMultilingualTextCases(Action<bool, string> check)
        {
            var screen = new FakeScreen();
            screen.ScreenItems.Add(new FakeButton
            {
                Name = "启动按钮",
                Text = new FakeMultilingualText(
                    new FakeTextItem("en-US", "<b>Start</b>"),
                    new FakeTextItem("zh-CN", "启动\u00a0按钮"))
            });
            var doc = Dump(screen);
            var item = doc["items"]![0]!;
            check(item["name"]?.GetValue<string>() == "启动按钮", "multilingual: the item itself is dumped");

            var text = item["Text"];
            check(text is JsonObject, "V20 Language.Culture: Text is a per-language map, not one string");
            var map = text as JsonObject;
            check(map != null && map.Count == 2 && map.ContainsKey("zh-CN") && map.ContainsKey("en-US"),
                "all languages are returned even when en-US is first (actual: " + (map?.ToJsonString() ?? "null") + ")");
            check(map != null && map["zh-CN"]?.GetValue<string>() == "启动 按钮" && map["en-US"]?.GetValue<string>() == "Start",
                "each language carries its own cleaned text (tags stripped, nbsp normalized)");

            // The same mapping must apply to MultilingualText nested inside a behaviour object.
            var nested = new FakeScreen();
            nested.ScreenItems.Add(new FakeButton
            {
                Name = "嵌套文本",
                InputBehavior = new FakeLabel
                {
                    Text = new FakeMultilingualText(new FakeTextItem("de-DE", "Anlauf"), new FakeTextItem("zh-CN", "启动"))
                }
            });
            var nestedText = Dump(nested)["items"]![0]!["InputBehavior"]!["Text"] as JsonObject;
            check(nestedText != null && nestedText["de-DE"]?.GetValue<string>() == "Anlauf" && nestedText["zh-CN"]?.GetValue<string>() == "启动",
                "a nested MultilingualText is mapped per language too");

            // Reverse sentinel: a plain string stays a string.
            var plain = new FakeScreen();
            plain.ScreenItems.Add(new FakePlainTextButton { Name = "纯文本", Text = "普通文本" });
            var plainText = Dump(plain)["items"]![0]!["Text"];
            check(plainText is JsonValue && plainText.GetValue<string>() == "普通文本", "[sentinel] a plain string Text stays a string");

            // Fallback for older/synthetic rows that still expose Culture directly.
            var legacy = new FakeScreen();
            legacy.ScreenItems.Add(new FakeButton
            {
                Name = "旧式行",
                Text = new FakeRawMultilingualText(
                    new { Culture = "zh-CN", Text = "旧式文本" },
                    new { Culture = "en-US", Text = "Legacy" })
            });
            var legacyMap = Dump(legacy)["items"]![0]!["Text"] as JsonObject;
            check(legacyMap != null && legacyMap["zh-CN"]?.GetValue<string>() == "旧式文本" && legacyMap["en-US"]?.GetValue<string>() == "Legacy",
                "row.Culture remains a fallback when Language.Culture is absent");
        }

        // ---- 2. failed / truncated diagnostics -------------------------------------------

        private static void RunDiagnosticsCases(Action<bool, string> check)
        {
            // Clean screen: reverse sentinel, nothing may be reported.
            var clean = new FakeScreen();
            clean.ScreenItems.Add(new FakeButton
            {
                Name = "好按钮",
                Text = new FakeMultilingualText(new FakeTextItem("zh-CN", "好"))
            });
            var cleanResult = HmiBindingsDump.Build(clean, "HMI_RT_2", "工艺流程", "", 0, HmiBindingsDump.DefaultLimit, false);
            check(cleanResult.Complete && cleanResult.Failed.Count == 0 && cleanResult.Truncated.Count == 0
                && cleanResult.Document["failed"]!.AsArray().Count == 0 && cleanResult.Document["truncated"]!.AsArray().Count == 0,
                "[sentinel] a clean screen reports no failures and no truncations");

            // (a) a scalar property whose getter throws
            var screen = new FakeScreen();
            screen.ScreenItems.Add(new FakeBrokenVisibleButton { Name = "坏属性按钮" });
            var broken = HmiBindingsDump.Build(screen, "HMI_RT_2", "工艺流程", "", 0, HmiBindingsDump.DefaultLimit, false);
            var brokenItem = broken.Document["items"]![0]!;
            check(brokenItem["name"]?.GetValue<string>() == "坏属性按钮" && brokenItem["type"]?.GetValue<string>() == "FakeBrokenVisibleButton",
                "a throwing getter does not drop the item");
            var failed = broken.Document["failed"]!.AsArray();
            check(failed.Count == 1 && broken.Failed.Count == 1
                && broken.Failed[0].Path == "items[0].Visible" && broken.Failed[0].Property == "Visible"
                && broken.Failed[0].Reason.Contains("InvalidOperationException") && broken.Failed[0].Reason.Contains("Visible getter failed"),
                "the failing property is listed in failed with path, property and reason (actual: " + failed.ToJsonString() + ")");
            check(brokenItem["Visible"]?.GetValue<string>() == "<read error: InvalidOperationException>",
                "the failing scalar keeps its inline placeholder");
            check(!broken.Complete && broken.Document["failedCount"]!.GetValue<int>() == 1,
                "a read failure marks the result incomplete");

            // (b) a throwing getter inside a nested object walked by ToJson
            var nestedScreen = new FakeScreen();
            nestedScreen.ScreenItems.Add(new FakeButton { Name = "嵌套坏属性", InputBehavior = new FakeNestedBroken() });
            var nested = HmiBindingsDump.Build(nestedScreen, "HMI_RT_2", "工艺流程", "", 0, HmiBindingsDump.DefaultLimit, false);
            check(nested.Failed.Any(f => f.Path == "items[0].InputBehavior.Value" && f.Property == "Value" && f.Reason.Contains("nested getter failed")),
                "a throwing getter inside a nested object is reported with its full path");
            check(nested.Document["items"]![0]!["InputBehavior"]!["Name"]?.GetValue<string>() == "Nested",
                "the readable siblings of a broken nested property are still returned");

            // (c) a collection longer than 200 items is capped AND reported
            var bigScreen = new FakeScreen();
            bigScreen.ScreenItems.Add(new FakeButton { Name = "大集合", InputBehavior = new FakeBag { Numbers = Enumerable.Range(0, 215).ToList() } });
            var big = HmiBindingsDump.Build(bigScreen, "HMI_RT_2", "工艺流程", "", 0, HmiBindingsDump.DefaultLimit, false);
            var numbers = big.Document["items"]![0]!["InputBehavior"]!["Numbers"]!.AsArray();
            check(numbers.Count == 200, "a collection longer than 200 items is capped at 200");
            check(big.Truncated.Any(t => t.Path == "items[0].InputBehavior.Numbers" && t.Property == "Numbers"
                    && t.Reason.Contains("215") && t.Reason.Contains("200") && t.Total == 215 && t.Returned == 200),
                "the truncated collection is listed in truncated with path, counts and reason");
            check(big.Document["truncated"]!.AsArray().Count == 1 && big.Document["truncated"]![0]!["total"]?.GetValue<int>() == 215
                && big.Document["truncated"]![0]!["returned"]?.GetValue<int>() == 200,
                "truncated[] is serialized into the document with total/returned");
            check(!big.Complete && big.Truncated.Count == 1 && big.Failed.Count == 0,
                "a truncation marks the result incomplete");

            // (d) an object at the depth limit is turned into text AND reported
            var node4 = new FakeNode { Leaf = "leaf4" };
            var node3 = new FakeNode { Child = node4, Leaf = "leaf3" };
            var node2 = new FakeNode { Child = node3, Leaf = "leaf2" };
            var node1 = new FakeNode { Child = node2, Leaf = "leaf1" };
            var node0 = new FakeNode { Child = node1, Leaf = "leaf0" };
            var deepScreen = new FakeScreen();
            deepScreen.ScreenItems.Add(new FakeButton { Name = "深层对象", InputBehavior = node0 });
            var deep = HmiBindingsDump.Build(deepScreen, "HMI_RT_2", "工艺流程", "", 0, HmiBindingsDump.DefaultLimit, false);
            const string deepPath = "items[0].InputBehavior.Child.Child.Child.Child";
            check(deep.Truncated.Any(t => t.Path == deepPath && t.Property == "Child" && t.Reason.Contains("depth limit 4")) && deep.Failed.Count == 0 && !deep.Complete,
                "an object below depth 4 is listed in truncated with its path and the depth reason");
            var deepValue = deep.Document["items"]![0]!["InputBehavior"]!["Child"]!["Child"]!["Child"]!["Child"];
            check(deepValue is JsonValue && deepValue.GetValue<string>().Contains("FakeNode"),
                "the value at the depth limit is returned as text");

            // (e) an enumeration that breaks midway keeps what was read and reports the break
            var enumScreen = new FakeScreen();
            enumScreen.ScreenItems.Add(new FakeButton { Name = "枚举中断", InputBehavior = new FakeBag2 { Items = new ThrowingEnumerable() } });
            var brokenEnum = HmiBindingsDump.Build(enumScreen, "HMI_RT_2", "工艺流程", "", 0, HmiBindingsDump.DefaultLimit, false);
            check(brokenEnum.Failed.Any(f => f.Path == "items[0].InputBehavior.Items" && f.Property == "Items"
                    && f.Reason.Contains("enumeration stopped after 2 item(s)") && f.Reason.Contains("enum broke")),
                "an enumeration that throws midway is listed in failed with how many items were read");
            check(brokenEnum.Document["items"]![0]!["InputBehavior"]!["Items"]!.AsArray().Count == 2,
                "items read before the enumeration broke are kept");
        }

        // ---- 4. event-script inapplicable fields vs real failures -------------------------

        private static void RunEventScriptFieldCases(Action<bool, string> check)
        {
            var screen = new FakeScreen();
            screen.ScreenItems.Add(new FakeButton
            {
                Name = "启动按钮",
                EventHandlers = new List<FakeEventHandler>
                {
                    new FakeEventHandler { EventType = "Down", Script = new ScriptDynamization() }
                }
            });
            var result = HmiBindingsDump.Build(screen, "HMI_RT_2", "最小画面", "", 0, HmiBindingsDump.DefaultLimit, false);
            var script = result.Document["items"]![0]!["EventHandlers"]![0]!["Script"] as JsonObject;

            check(result.Complete && result.Failed.Count == 0 && result.Truncated.Count == 0,
                "[sentinel] a screen whose only issue is the two inapplicable event-script fields is still complete");
            check(result.NotApplicable.Count == 2
                && result.NotApplicable.All(n => (n.Property == "DynamizationType" || n.Property == "PropertyName")
                    && n.Path.StartsWith("items[0].EventHandlers[0].Script.", StringComparison.Ordinal))
                && result.NotApplicable.Any(n => n.Path.EndsWith(".DynamizationType", StringComparison.Ordinal))
                && result.NotApplicable.Any(n => n.Path.EndsWith(".PropertyName", StringComparison.Ordinal)),
                "the two inapplicable ScriptDynamization fields are listed separately with their paths (actual: "
                + string.Join(", ", result.NotApplicable.Select(n => n.Property)) + ")");
            check(result.Document["notApplicable"]!.AsArray().Count == 2 && result.Document["notApplicableCount"]!.GetValue<int>() == 2
                && result.Document["failed"]!.AsArray().Count == 0 && result.Document["failedCount"]!.GetValue<int>() == 0
                && result.Document["truncated"]!.AsArray().Count == 0,
                "notApplicable/notApplicableCount are serialized while failed and truncated stay empty");
            check(script != null && script["ScriptCode"]?.GetValue<string>().Contains("SetTagValue") == true
                && script["Async"]?.GetValue<bool>() == true
                && !script.ContainsKey("DynamizationType") && !script.ContainsKey("PropertyName"),
                "the event script body is still returned; only the two inapplicable fields are left out");
            check(result.NotApplicable.All(n => n.Reason.Contains("not applicable") && n.Reason.Contains("event script action")),
                "notApplicable entries explain themselves instead of disappearing silently");

            // Genuine failure #1: same type and fields, but a real read exception (different message).
            var realScreen = new FakeScreen();
            realScreen.ScreenItems.Add(new FakeButton
            {
                Name = "真实失败按钮",
                EventHandlers = new List<FakeEventHandler>
                {
                    new FakeEventHandler { EventType = "Down", Script = new ScriptDynamization(realFailure: true) }
                }
            });
            var real = HmiBindingsDump.Build(realScreen, "HMI_RT_2", "最小画面", "", 0, HmiBindingsDump.DefaultLimit, false);
            check(!real.Complete && real.Failed.Count == 2 && real.NotApplicable.Count == 0
                && real.Failed.All(f => f.Reason.Contains("getter failed: device not ready"))
                && real.Document["failedCount"]!.GetValue<int>() == 2 && real.Document["notApplicableCount"]!.GetValue<int>() == 0,
                "a real getter exception on the same fields stays in failed (not notApplicable) and keeps complete=false");
            check(real.Document["items"]![0]!["EventHandlers"]![0]!["Script"]!["ScriptCode"]?.GetValue<string>().Contains("SetTagValue") == true,
                "the readable script body is still returned next to a real read failure");

            // Genuine failure #2: same message, but the object is not a ScriptDynamization -> not confirmed.
            var otherScreen = new FakeScreen();
            otherScreen.ScreenItems.Add(new FakeButton { Name = "别的对象", InputBehavior = new FakeDynamizationLike() });
            var other = HmiBindingsDump.Build(otherScreen, "HMI_RT_2", "最小画面", "", 0, HmiBindingsDump.DefaultLimit, false);
            check(!other.Complete && other.Failed.Count == 2 && other.NotApplicable.Count == 0
                && other.Failed.All(f => f.Property == "DynamizationType" || f.Property == "PropertyName"),
                "the exemption needs runtime type ScriptDynamization; another type with the same message is still a failure");

            // Genuine gap: depth truncation is untouched by the exemption and still makes it incomplete.
            var deepScreen = new FakeScreen();
            var deepNode = new FakeNode { Child = new FakeNode { Child = new FakeNode { Child = new FakeNode { Child = new FakeNode() } } } };
            deepScreen.ScreenItems.Add(new FakeButton { Name = "深层对象仍在", InputBehavior = deepNode });
            var deep = HmiBindingsDump.Build(deepScreen, "HMI_RT_2", "最小画面", "", 0, HmiBindingsDump.DefaultLimit, false);
            check(deep.Truncated.Count == 1 && deep.Failed.Count == 0 && deep.NotApplicable.Count == 0 && !deep.Complete
                && deep.Document["truncatedCount"]!.GetValue<int>() == 1,
                "depth truncation is still listed in truncated and still marks the result incomplete");
        }

        // ---- 5. output file: final success flag and failure path -------------------------

        private static void RunExportCases(Action<bool, string> check)
        {
            var screen = new FakeScreen { Name = "最小画面" };
            screen.ScreenItems.Add(new FakeButton
            {
                Name = "按钮",
                Text = new FakeMultilingualText(new FakeTextItem("zh-CN", "启动"))
            });
            var result = HmiBindingsDump.Build(screen, "HMI_RT_2", "最小画面", "", 0, HmiBindingsDump.DefaultLimit, true);
            check(result.Complete, "[sentinel] the export fixture itself is a complete dump");

            var tmp = Path.Combine(Path.GetTempPath(), "hmi-bindings-dump-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                // Normal export: success is set only after File.WriteAllText returned normally.
                var okPath = Path.Combine(tmp, "bindings.json");
                var okMeta = new JsonObject { ["success"] = false };
                var ok = HmiBindingsDump.WriteOutputFile(result.Document, okPath, okMeta, result.Complete);
                check(ok.Ok && ok.FullPath == Path.GetFullPath(okPath) && ok.Bytes > 0 && File.Exists(okPath),
                    "normal export writes the JSON file and reports its full path and byte count");
                check(okMeta["success"]!.GetValue<bool>() == true
                    && okMeta["outputPath"]!.GetValue<string>() == Path.GetFullPath(okPath)
                    && okMeta["bytes"]!.GetValue<int>() == ok.Bytes,
                    "meta.success becomes true only after the export completed, together with outputPath/bytes");
                var written = JsonNode.Parse(File.ReadAllText(okPath)) as JsonObject;
                check(written != null && written["returnedItems"]!.GetValue<int>() == 1
                    && written["items"]![0]!["name"]!.GetValue<string>() == "按钮"
                    && written["hasMore"]!.GetValue<bool>() == false,
                    "the exported file carries the complete bindings document");

                // The reported bug: outputPath points at an existing directory (write throws).
                var dirMeta = new JsonObject { ["success"] = false };
                var failed = HmiBindingsDump.WriteOutputFile(result.Document, tmp, dirMeta, result.Complete);
                check(!failed.Ok && failed.Error != null && failed.Error.Contains("Exception"),
                    "exporting to an existing directory reports failure with the exception text");
                check(dirMeta["success"]!.GetValue<bool>() == false,
                    "a failed export leaves meta.success=false even though the dump itself is complete (was true before the fix)");
                check(dirMeta["error"] != null && dirMeta["error"]!.GetValue<string>().Contains("Exception")
                    && !dirMeta.ContainsKey("outputPath") && !dirMeta.ContainsKey("bytes"),
                    "a failed export records meta.error and does not claim outputPath/bytes");

                // Incomplete data written successfully must still not report success.
                var incMeta = new JsonObject();
                var inc = HmiBindingsDump.WriteOutputFile(result.Document, Path.Combine(tmp, "incomplete.json"), incMeta, false);
                check(inc.Ok && incMeta["success"]!.GetValue<bool>() == false,
                    "a successful write of an incomplete dump still reports success=false");
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        // ---- 3. paging -------------------------------------------------------------------

        private static void RunPagingCases(Action<bool, string> check)
        {
            check(HmiBindingsDump.DefaultLimit == 50, "the default limit is 50 (it used to be 0 = everything)");

            var screen = new FakeScreen { Name = "263项画面" };
            for (int i = 0; i < 263; i++) screen.ScreenItems.Add(new FakeButton { Name = "按钮_" + i });

            var p1 = HmiBindingsDump.Build(screen, "HMI_RT_2", "263项画面", "", 0, HmiBindingsDump.DefaultLimit, false);
            check(p1.TotalItems == 263 && p1.FilteredItems == 263 && p1.ReturnedItems == 50,
                "the default page of a 263-item screen returns 50 items");
            check(p1.HasMore && p1.NextOffset == 50
                && p1.Document["hasMore"]!.GetValue<bool>() && p1.Document["nextOffset"]!.GetValue<int>() == 50,
                "the default page reports hasMore=true and nextOffset=50");
            check(p1.Document["items"]!.AsArray().Count == 50 && p1.Document["returnedItems"]!.GetValue<int>() == 50
                && p1.Document["offset"]!.GetValue<int>() == 0 && p1.Document["totalItems"]!.GetValue<int>() == 263,
                "the document carries 50 items, offset=0, returnedItems=50 and totalItems=263");

            var p2 = HmiBindingsDump.Build(screen, "HMI_RT_2", "263项画面", "", 50, HmiBindingsDump.DefaultLimit, false);
            check(p2.Offset == 50 && p2.ReturnedItems == 50 && p2.NextOffset == 100 && p2.HasMore
                && p2.Document["items"]![0]!["name"]?.GetValue<string>() == "按钮_50",
                "the second page starts at offset 50 and points to 100");

            var last = HmiBindingsDump.Build(screen, "HMI_RT_2", "263项画面", "", 250, HmiBindingsDump.DefaultLimit, false);
            check(last.ReturnedItems == 13 && !last.HasMore && last.NextOffset == null
                && last.Document["hasMore"]!.GetValue<bool>() == false
                && last.Document.ContainsKey("nextOffset") && last.Document["nextOffset"] == null,
                "the last page returns 13 items, hasMore=false and nextOffset=null");

            var all = HmiBindingsDump.Build(screen, "HMI_RT_2", "263项画面", "", 0, 0, false);
            check(all.ReturnedItems == 263 && all.Document["items"]!.AsArray().Count == 263 && !all.HasMore && all.NextOffset == null,
                "limit=0 still means all remaining items");

            var beyond = HmiBindingsDump.Build(screen, "HMI_RT_2", "263项画面", "", 500, HmiBindingsDump.DefaultLimit, false);
            check(beyond.Offset == 263 && beyond.ReturnedItems == 0 && !beyond.HasMore && beyond.NextOffset == null
                && beyond.Document["items"]!.AsArray().Count == 0,
                "an offset past the end returns an empty last page");

            // What outputPath does: outputAll=true ignores offset/limit and emits the complete filtered list.
            var fileMode = HmiBindingsDump.Build(screen, "HMI_RT_2", "263项画面", "", 100, HmiBindingsDump.DefaultLimit, true);
            check(fileMode.Offset == 0 && fileMode.ReturnedItems == 263 && fileMode.Document["items"]!.AsArray().Count == 263
                && fileMode.Document["returnedItems"]!.GetValue<int>() == 263,
                "outputAll (outputPath) ignores offset/limit and emits all 263 items");
            check(!fileMode.HasMore && fileMode.NextOffset == null
                && fileMode.Document["hasMore"]!.GetValue<bool>() == false && fileMode.Document["nextOffset"] == null,
                "the outputPath document says there is nothing more to page");

            // itemTypes still filters before paging.
            var mixed = new FakeScreen { Name = "混合" };
            for (int i = 0; i < 12; i++)
                mixed.ScreenItems.Add(i % 3 == 0 ? (object)new FakeField { Name = "字段_" + i } : new FakeButton { Name = "按钮_" + i });
            var filtered = HmiBindingsDump.Build(mixed, "HMI_RT_2", "混合", "FakeField", 0, 2, false);
            check(filtered.TotalItems == 12 && filtered.FilteredItems == 4 && filtered.ReturnedItems == 2
                && filtered.HasMore && filtered.NextOffset == 2
                && filtered.Document["items"]![0]!["type"]?.GetValue<string>() == "FakeField",
                "itemTypes filters before paging: 4 matches of 12, page of 2, nextOffset=2");
        }

        private static JsonObject Dump(object screen, string itemTypes = "", int offset = 0, int limit = HmiBindingsDump.DefaultLimit)
        {
            return HmiBindingsDump.Build(screen, "HMI_RT_2", "工艺流程", itemTypes, offset, limit, false).Document;
        }
    }
}
