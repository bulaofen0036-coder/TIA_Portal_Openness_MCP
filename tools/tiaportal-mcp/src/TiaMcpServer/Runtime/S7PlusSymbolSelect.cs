using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace TiaMcpServer.Runtime
{
    // ReadPlcSymbolsS7Plus 的「读哪些」和「值怎么交出去」。不依赖 S7CommPlus 驱动，
    // 离线用例直接编这个文件（驱动那半在 S7PlusSymbolReader.cs，要真 CPU 才验得了）。
    internal static class S7PlusSymbolSelect
    {
        internal const int DefaultMaxItems = 200;
        internal const int HardMaxItems = 2000;

        internal sealed class Selection
        {
            public List<string> Selected = new List<string>();
            /// <summary>按名字要了、浏览结果里没有的；Suggestions 给同尾名的候选。</summary>
            public List<string> NotFound = new List<string>();
            public Dictionary<string, List<string>> Suggestions = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            /// <summary>点名点到数组 / 结构体（浏览里只有它的叶子）→ 名字 → 展开出的成员数。</summary>
            public Dictionary<string, int> Expanded = new Dictionary<string, int>(StringComparer.Ordinal);
            public int PrefixMatches;
            /// <summary>匹配数超过 maxItems，只取了前 maxItems 个（浏览顺序）。</summary>
            public bool Truncated;
            public int MaxItems;
        }

        /// <summary>
        /// TIA 写法 <c>"DB".Member</c> 与浏览名 <c>DB.Member</c> 对齐：去掉双引号、两端空白。
        /// </summary>
        internal static string Normalize(string name)
            => (name ?? "").Replace("\"", "").Trim();

        internal static int ClampMax(int maxItems)
            => maxItems <= 0 ? DefaultMaxItems : Math.Min(maxItems, HardMaxItems);

        public const int DefaultTimeoutMs = 5000;
        public const int HardMaxTimeoutMs = 60000;

        /// <summary>
        /// 单次请求超时。以前不设上限：timeoutMs=int.MaxValue 时 CPU 不回话，这次调用连同 Gate 锁一起挂死（审查 S7Plus）。
        /// </summary>
        internal static int ClampTimeout(int timeoutMs)
            => timeoutMs <= 0 ? DefaultTimeoutMs : Math.Min(timeoutMs, HardMaxTimeoutMs);

        /// <summary>
        /// 没读成的那一项为什么没读成。驱动把「响应里没有这一项」的错误码初始化成 0xFFFFFFFFFFFFFFFF，
        /// 跟引擎原来拿来标「驱动不认的类型」的 ulong.MaxValue 撞车 —— CPU 漏回的项被误报成 type not supported（审查 S7Plus）。
        /// 现在「不认的类型」单独带 unsupported 标记，ulong.MaxValue 只表示 CPU 没回。
        /// </summary>
        internal static string ReadErrorText(bool unsupported, ulong readError, string? errorText)
        {
            if (unsupported) return "type not supported by the S7CommPlus driver - not read";
            if (!string.IsNullOrEmpty(errorText)) return errorText!;
            if (readError == ulong.MaxValue) return "CPU did not return this item (no value and no error code in the response) - not read";
            return readError.ToString();
        }

        /// <param name="browsed">驱动 Browse 出来的全部符号名，浏览顺序（= PLC 声明顺序）。</param>
        /// <param name="names">按名字点的符号（精确匹配；精确找不到时，大小写不敏感且唯一才算命中）。</param>
        /// <param name="prefix">前缀：读所有以它开头的符号（大小写不敏感），如 <c>MyDB.</c>。</param>
        internal static Selection Select(IReadOnlyList<string> browsed, IEnumerable<string> names, string prefix, int maxItems)
        {
            var sel = new Selection { MaxItems = ClampMax(maxItems) };
            var exact = new HashSet<string>(browsed, StringComparer.Ordinal);
            var byLower = browsed.GroupBy(b => b, StringComparer.OrdinalIgnoreCase)
                                 .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            var picked = new HashSet<string>(StringComparer.Ordinal);
            var ordered = new List<string>();

            foreach (var raw in names ?? Enumerable.Empty<string>())
            {
                var n = Normalize(raw);
                if (n.Length == 0) continue;
                string? hit = null;
                if (exact.Contains(n)) hit = n;
                else if (byLower.TryGetValue(n, out var ci) && ci.Count == 1) hit = ci[0];
                if (hit == null)
                {
                    // 点到的是数组 / 结构体：浏览结果里只有叶子（SrcIP[1]、Conn.ID…），按它的成员展开。
                    var members = browsed.Where(b => b.Length > n.Length
                                                     && b.StartsWith(n, StringComparison.OrdinalIgnoreCase)
                                                     && (b[n.Length] == '[' || b[n.Length] == '.')).ToList();
                    if (members.Count > 0)
                    {
                        sel.Expanded[n] = members.Count;
                        foreach (var m in members) if (picked.Add(m)) ordered.Add(m);
                        continue;
                    }
                    if (!sel.NotFound.Contains(n))
                    {
                        sel.NotFound.Add(n);
                        sel.Suggestions[n] = SuggestFor(browsed, n);
                    }
                    continue;
                }
                if (picked.Add(hit)) ordered.Add(hit);
            }

            var p = Normalize(prefix);
            if (p.Length > 0)
            {
                foreach (var b in browsed)
                {
                    if (!b.StartsWith(p, StringComparison.OrdinalIgnoreCase)) continue;
                    sel.PrefixMatches++;
                    if (picked.Add(b)) ordered.Add(b);
                }
            }

            if (ordered.Count > sel.MaxItems)
            {
                sel.Truncated = true;
                ordered = ordered.Take(sel.MaxItems).ToList();
            }
            sel.Selected = ordered;
            return sel;
        }

        // 候选：最后一段名字相同的符号（「HeartBeat」写对了、DB 名写错了是最常见的错）。
        private static List<string> SuggestFor(IReadOnlyList<string> browsed, string wanted)
        {
            int dot = wanted.LastIndexOf('.');
            string tail = dot >= 0 ? wanted.Substring(dot) : "." + wanted;
            return browsed.Where(b => b.EndsWith(tail, StringComparison.OrdinalIgnoreCase)
                                      || b.Equals(wanted.TrimStart('.'), StringComparison.OrdinalIgnoreCase))
                          .Take(5).ToList();
        }

        /// <summary>驱动标签类名 → 数据类型名：PlcTagDInt → DInt。</summary>
        internal static string TypeNameOf(Type tagType)
        {
            var n = tagType?.Name ?? "";
            return n.StartsWith("PlcTag", StringComparison.Ordinal) && n.Length > 6 ? n.Substring(6) : n;
        }

        /// <summary>驱动标签的 Value（bool/数值/字符/字符串/时间/数组）→ JSON。认不得的类型给字符串，不丢。</summary>
        internal static JsonNode? ToJson(object? value)
        {
            switch (value)
            {
                case null: return null;
                case bool b: return JsonValue.Create(b);
                case string s: return JsonValue.Create(s);
                case char c: return JsonValue.Create(c.ToString());
                case DateTime dt: return JsonValue.Create(dt.ToString("o", CultureInfo.InvariantCulture));
                case TimeSpan ts: return JsonValue.Create(ts.ToString("c", CultureInfo.InvariantCulture));
                case sbyte or byte or short or ushort or int or uint or long:
                    return JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                case ulong ul: return JsonValue.Create(ul);
                case float f: return float.IsNaN(f) || float.IsInfinity(f) ? JsonValue.Create(f.ToString(CultureInfo.InvariantCulture)) : JsonValue.Create(f);
                case double d: return double.IsNaN(d) || double.IsInfinity(d) ? JsonValue.Create(d.ToString(CultureInfo.InvariantCulture)) : JsonValue.Create(d);
                case IEnumerable e:
                    var arr = new JsonArray();
                    foreach (var x in e) arr.Add(ToJson(x));
                    return arr;
                default: return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
            }
        }

        /// <summary>S5TIME：驱动的 PlcTagS5Time 没有 Value，只有时基（0=10ms 1=100ms 2=1s 3=10s）和 0..999 的值。</summary>
        internal static TimeSpan S5TimeOf(ushort timeBase, ushort timeValue)
            => TimeSpan.FromMilliseconds(timeValue * S5BaseMs[timeBase & 3]);

        private static readonly int[] S5BaseMs = { 10, 100, 1000, 10000 };

        /// <summary>DTL：驱动的 DateTime 只到秒，纳秒另存在 ValueNanosecond —— 拼回去，别把 .789 抹成 .0000000。</summary>
        internal static string DtlText(DateTime seconds, uint nanosecond)
            => seconds.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + "." + nanosecond.ToString("D9", CultureInfo.InvariantCulture);

        /// <summary>驱动的 Quality 字节（OPC 风格）：高两位 11 = Good、01 = Uncertain、00 = Bad。</summary>
        internal static string QualityText(short quality)
        {
            switch (quality & 0xC0)
            {
                case 0xC0: return "Good";
                case 0x40: return "Uncertain";
                default: return quality == 0x20 ? "WaitingForInitialData" : "Bad";
            }
        }
    }
}
