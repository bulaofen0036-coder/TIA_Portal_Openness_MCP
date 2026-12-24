using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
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
            check(deep.Truncated.Any(t => t.Path == deepPath && t.Property == "Child" && t.Reason.Contains("depth limit 4")),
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
