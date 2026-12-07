using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TiaMcpServer.Runtime;

namespace TiaMcpServer.Tests
{
    /// <summary>
    /// ReadPlcSymbolsS7Plus（S7CommPlus 按符号只读，2026-10-11）。
    /// 驱动那半要真 CPU（1513 V4.0 已真机验过），这里守三件不出声的事：
    /// 选错符号（名字写法 / 数组结构体 / 截断）、值交出去变形、以及「只读」被人悄悄改掉。
    /// </summary>
    internal static class S7PlusSymbolReadTests
    {
        private static readonly string[] Browsed =
        {
            "MyDB.Conn.ID", "MyDB.Conn.LocalPort", "MyDB.HeartBeat", "MyDB.SrcIP[1]", "MyDB.SrcIP[2]",
            "MyDB.SrcIP[3]", "MyDB.SrcIP[4]", "MyDB.SrcIPx", "OtherDB.HeartBeat", "Mixed.Case", "mixed.case",
        };

        internal static void Run(Action<bool, string> check)
        {
            RunSelection(check);
            RunValues(check);
            RunReadOnlySource(check);
        }

        /// <summary>2026-10-18 审查：缺项不再报成 type not supported、超时有上限、驱动不认的类型单独标记。</summary>
        internal static void RunAudit1018(Action<bool, string> check)
        {
            var missing = S7PlusSymbolSelect.ReadErrorText(false, ulong.MaxValue, null);
            check(missing.Contains("did not return") && !missing.Contains("not supported"),
                "CPU 没回这一项（驱动把错误码初始化成 0xFFFF...）→ 说「CPU 没回」，不再误报 type not supported");
            check(S7PlusSymbolSelect.ReadErrorText(true, ulong.MaxValue, null).Contains("not supported"), "反向：驱动真不认的类型仍报 type not supported");
            check(S7PlusSymbolSelect.ReadErrorText(false, 0x8104, null) == 0x8104.ToString(), "普通错误码原样");
            check(S7PlusSymbolSelect.ReadErrorText(false, 0, "value could not be decoded: X").StartsWith("value could not be decoded"), "单项解码失败的说明优先");
            check(S7PlusSymbolSelect.ClampTimeout(int.MaxValue) == S7PlusSymbolSelect.HardMaxTimeoutMs && S7PlusSymbolSelect.ClampTimeout(0) == 5000
                  && S7PlusSymbolSelect.ClampTimeout(3000) == 3000, "超时：默认 5000、上限 60000、范围内原样");

            var src = File.ReadAllText(FindReaderSource());
            check(src.Contains("Unsupported = true") && src.Contains("ClampTimeout(timeoutMs)"), "读取器：不认的类型带 Unsupported 标记、超时走上限");
            check(src.Contains("new PlcTagWString(") && src.Contains("ushort.MaxValue"), "读取器：WSTRING 读时最大长度放开（驱动默认 254，超了 setter 抛、整批丢）");
            check(Regex.IsMatch(src, @"catch \(Exception ex\)\s*\{[^}]*retrying one by one"), "读取器：整批 ReadTags 抛了改逐个重读，不让一项拖垮整批");
        }

        private static string FindReaderSource()
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                var p = Path.Combine(d.FullName, "src", "TiaMcpServer", "Runtime", "S7PlusSymbolReader.cs");
                if (File.Exists(p)) return p;
            }
            throw new FileNotFoundException("S7PlusSymbolReader.cs");
        }

        private static void RunSelection(Action<bool, string> check)
        {
            var s = S7PlusSymbolSelect.Select(Browsed, new[] { "\"MyDB\".HeartBeat" }, "", 0);
            check(s.Selected.SequenceEqual(new[] { "MyDB.HeartBeat" }), "TIA 引号写法 \"DB\".Member 对上浏览名 DB.Member");

            s = S7PlusSymbolSelect.Select(Browsed, new[] { "mydb.heartbeat" }, "", 0);
            check(s.Selected.SequenceEqual(new[] { "MyDB.HeartBeat" }), "精确找不到时，大小写不敏感且唯一 → 命中");

            s = S7PlusSymbolSelect.Select(Browsed, new[] { "MIXED.CASE" }, "", 0);
            check(s.Selected.Count == 0 && s.NotFound.Contains("MIXED.CASE"),
                "大小写不敏感命中两个（Mixed.Case / mixed.case）→ 不猜，报找不到");

            s = S7PlusSymbolSelect.Select(Browsed, new[] { "MyDB.SrcIP" }, "", 0);
            check(s.Selected.SequenceEqual(new[] { "MyDB.SrcIP[1]", "MyDB.SrcIP[2]", "MyDB.SrcIP[3]", "MyDB.SrcIP[4]" })
                  && s.Expanded.TryGetValue("MyDB.SrcIP", out var n) && n == 4 && s.NotFound.Count == 0,
                "点名点到数组 → 展开成 [1]..[4]（真机上 SrcIP 原来报找不到）");
            check(!s.Selected.Contains("MyDB.SrcIPx"), "展开只认 '[' 或 '.' 分界，同前缀的兄弟 SrcIPx 不许混进来");

            s = S7PlusSymbolSelect.Select(Browsed, new[] { "MyDB.Conn" }, "", 0);
            check(s.Selected.SequenceEqual(new[] { "MyDB.Conn.ID", "MyDB.Conn.LocalPort" }), "点名点到结构体 → 展开成员");

            s = S7PlusSymbolSelect.Select(Browsed, new[] { "WrongDB.HeartBeat" }, "", 0);
            check(s.NotFound.SequenceEqual(new[] { "WrongDB.HeartBeat" })
                  && s.Suggestions["WrongDB.HeartBeat"].Contains("MyDB.HeartBeat")
                  && s.Suggestions["WrongDB.HeartBeat"].Contains("OtherDB.HeartBeat"),
                "DB 名写错 → 报找不到，并给同尾名候选");

            s = S7PlusSymbolSelect.Select(Browsed, new[] { "MyDB.HeartBeat" }, "mydb.", 0);
            check(s.Selected.First() == "MyDB.HeartBeat" && s.Selected.Count(x => x == "MyDB.HeartBeat") == 1
                  && s.PrefixMatches == 8 && s.Selected.Count == 8,
                "点名 + 前缀合并：点名的排前面、不重复；前缀大小写不敏感");

            s = S7PlusSymbolSelect.Select(Browsed, Array.Empty<string>(), "MyDB.", 3);
            check(s.Truncated && s.Selected.Count == 3 && s.MaxItems == 3 && s.Selected[0] == "MyDB.Conn.ID",
                "超过 maxItems → 按浏览顺序截断并标 Truncated");

            check(S7PlusSymbolSelect.ClampMax(0) == S7PlusSymbolSelect.DefaultMaxItems
                  && S7PlusSymbolSelect.ClampMax(999999) == S7PlusSymbolSelect.HardMaxItems,
                "maxItems ≤0 用默认 200，上限钳到 2000");

            s = S7PlusSymbolSelect.Select(Browsed, new[] { "", "  " }, "  ", 0);
            check(s.Selected.Count == 0 && s.NotFound.Count == 0, "空名字 / 空前缀不匹配任何东西，也不算找不到");
        }

        private static void RunValues(Action<bool, string> check)
        {
            check(S7PlusSymbolSelect.ToJson(7523)?.GetValue<long>() == 7523, "DInt → 数字");
            check(S7PlusSymbolSelect.ToJson(true)?.GetValue<bool>() == true, "Bool → true/false");
            check(S7PlusSymbolSelect.ToJson((byte)19)?.GetValue<long>() == 19, "Byte → 数字");
            check(S7PlusSymbolSelect.ToJson(4294967295u)?.GetValue<long>() == 4294967295L, "UDInt 满量程不溢出");
            check(S7PlusSymbolSelect.ToJson(ulong.MaxValue)?.GetValue<ulong>() == ulong.MaxValue, "ULInt 满量程不溢出");
            check(S7PlusSymbolSelect.ToJson("SC01")?.GetValue<string>() == "SC01", "String → 字符串");
            check(S7PlusSymbolSelect.ToJson('A')?.GetValue<string>() == "A", "Char → 单字符字符串");
            var arr = S7PlusSymbolSelect.ToJson(new byte[] { 83, 67 }) as JsonArray;
            check(arr != null && arr.Count == 2 && arr[0]!.GetValue<long>() == 83,
                "byte[] → 数字数组（不是 base64 串）");
            check(S7PlusSymbolSelect.ToJson(float.NaN)?.GetValue<string>() == "NaN", "Real NaN → 字符串，不让 JSON 序列化炸");
            check(S7PlusSymbolSelect.ToJson(null) == null, "null → null");
            check(S7PlusSymbolSelect.S5TimeOf(0, 999) == TimeSpan.FromMilliseconds(9990)
                  && S7PlusSymbolSelect.S5TimeOf(3, 999) == TimeSpan.FromSeconds(9990)
                  && S7PlusSymbolSelect.S5TimeOf(1, 0) == TimeSpan.Zero,
                "S5TIME：时基 10ms/100ms/1s/10s × 值");
            check(S7PlusSymbolSelect.DtlText(new DateTime(2026, 10, 12, 12, 34, 56), 789_000_000) == "2026-10-12T12:34:56.789000000"
                  && S7PlusSymbolSelect.DtlText(new DateTime(2026, 1, 2, 3, 4, 5), 7) == "2026-01-02T03:04:05.000000007",
                "DTL：秒 + 纳秒拼回，毫秒不丢");

            check(S7PlusSymbolSelect.QualityText(0xC0) == "Good" && S7PlusSymbolSelect.QualityText(0xD8) == "Good",
                "质量高两位 11 → Good（含 LOCAL_OVERRIDE 0xD8）");
            check(S7PlusSymbolSelect.QualityText(0x20) == "WaitingForInitialData",
                "0x20 = 驱动的初值（读请求整体失败时标签停在这）→ 不许说成 Good");
            check(S7PlusSymbolSelect.QualityText(0x00) == "Bad" && S7PlusSymbolSelect.QualityText(0x40) == "Uncertain",
                "Bad / Uncertain");
            check(S7PlusSymbolSelect.TypeNameOf(typeof(FakePlcTagDInt)) == "FakePlcTagDInt"
                  && S7PlusSymbolSelect.TypeNameOf(typeof(PlcTagDInt)) == "DInt",
                "类型名：PlcTagDInt → DInt，别的类名原样");
        }

        // 只读的机器闸：S7PlusSymbolReader.cs 里不许出现驱动的任何写入口。
        private static readonly Regex WriteCall = new Regex(
            @"\b(WriteTags|WriteValues|SetVariable|SetMultiVariables|SetPlcOperatingState|GetWriteValue|DeleteObject)\s*\(",
            RegexOptions.Compiled);

        internal static bool HasWriteCall(string source)
            => WriteCall.IsMatch(Regex.Replace(source, @"//[^\n]*", ""));   // 注释里提到不算

        private static void RunReadOnlySource(Action<bool, string> check)
        {
            // 必错哨兵：闸自己要能咬人，否则「没扫到写接口」可能只是正则坏了。
            check(HasWriteCall("var r = conn.WriteTags(tags);"), "哨兵：WriteTags 调用必须被判出来");
            check(HasWriteCall("conn.WriteValues (list, vals, out e);"), "哨兵：WriteValues（带空格）必须被判出来");
            check(!HasWriteCall("// 这里只许调 Connect / Browse / ReadTags，不许 WriteTags(...)"), "反向哨兵：注释里提到不算");

            string? src = null;
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                var p = Path.Combine(d.FullName, "src", "TiaMcpServer", "Runtime", "S7PlusSymbolReader.cs");
                if (File.Exists(p)) { src = File.ReadAllText(p); break; }
            }
            check(src != null, "能找到 S7PlusSymbolReader.cs 源码（找不到，只读闸本身就是假的）");
            if (src == null) return;
            check(!HasWriteCall(src), "S7PlusSymbolReader.cs 不调用驱动的任何写接口（要写另开工具）");
            check(src.Contains("conn.ReadTags(") && src.Contains("conn.Browse(") && src.Contains("conn.Connect("),
                "S7PlusSymbolReader.cs 确实走 Connect → Browse → ReadTags（闸查的是对的文件）");
            check(src.Contains("Console.SetOut(TextWriter.Synchronized(captured))") && src.Contains("Console.SetOut(originalOut)"),
                "驱动调用期间把 Console.Out 转走、finally 里还原（驱动的打印漏进 stdout 会写坏 MCP 协议）");
            check(!Regex.IsMatch(src, @"Log\.\w+\([^;]*password", RegexOptions.IgnoreCase), "密码不进日志");

            // 驱动里没有 Value 属性的标签类（如 PlcTagS5Time 只有 TimeBase/TimeValue），反射取 Value 得 null，
            // 质量却是 Good —— 成了「成功的空结果」（2026-10-12 审查）。每一个都必须在读取器里单独取值。
            string? tagSrc = null;
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                var p = Path.Combine(d.FullName, "vendor", "S7CommPlusDriver", "src", "S7CommPlusDriver", "ClientApi", "PlcTag.cs");
                if (File.Exists(p)) { tagSrc = File.ReadAllText(p); break; }
            }
            check(tagSrc != null, "能找到驱动的 PlcTag.cs（找不到，下面这道闸就是假的）");
            if (tagSrc == null) return;
            var noValue = TagClassesWithoutValue(tagSrc);
            check(TagClassesWithoutValue("public class PlcTagFoo : PlcTag { public ushort TimeBase { get; set; } }").SequenceEqual(new[] { "PlcTagFoo" })
                  && TagClassesWithoutValue("public class PlcTagBar : PlcTag { public int Value { get; set; } }").Count == 0,
                "哨兵：没 Value 的标签类能判出来，有 Value 的不误判");
            check(noValue.Contains("PlcTagS5Time"), "驱动的 PlcTagS5Time 确实没有 Value（闸查的是对的东西）");
            foreach (var c in noValue)
                check(Regex.IsMatch(src, @"\b" + c + @"\b"), c + " 没有 Value 属性，读取器必须单独取值（否则读出 null 还报 Good）");
            check(src.Contains("ValueNanosecond"), "DTL 的纳秒另存在 ValueNanosecond，读取器必须带上（否则毫秒被抹成 0）");
        }

        /// <summary>驱动源码里继承 PlcTag、却没有 public Value 属性的类名。</summary>
        internal static List<string> TagClassesWithoutValue(string source)
            => Regex.Matches(source, @"public class (PlcTag\w+) : PlcTag\b(.*?)(?=public class PlcTag\w+ : PlcTag\b|\z)", RegexOptions.Singleline)
                    .Cast<Match>()
                    .Where(m => !Regex.IsMatch(m.Groups[2].Value, @"public\s+[\w\[\]<>\.]+\s+Value\s*\{"))
                    .Select(m => m.Groups[1].Value)
                    .ToList();

        private sealed class FakePlcTagDInt { }
        private sealed class PlcTagDInt { }
    }
}
