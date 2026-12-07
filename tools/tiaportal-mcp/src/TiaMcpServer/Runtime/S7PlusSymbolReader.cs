using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using S7CommPlusDriver;
using S7CommPlusDriver.ClientApi;

namespace TiaMcpServer.Runtime
{
    // S7CommPlus（TIA 自己用的协议 + TLS）按符号只读：能读优化块，CPU 侧不用开 PUT/GET、不用关优化访问。
    // 驱动是 vendor\S7CommPlusDriver（LGPL，单独 dll）。
    //
    // 只读是硬约束：这里只许调 Connect / Browse / ReadTags / Disconnect。
    // 离线用例 S7PlusSymbolReadTests 扫本文件源码，出现驱动的写接口就判红 —— 要加写功能另开工具，别改这里。
    //
    // 驱动会 Console.WriteLine 诊断行，而引擎的 MCP 协议走 stdout：直接调会把协议流写坏。
    // 所以每次调用都在 Gate 锁里把 Console.Out 临时换成内存缓冲，调完还原，缓冲进日志和返回的 driverLog。
    // （MCP SDK 的 stdio 传输写的是 Console.OpenStandardOutput() 原始流，不经 Console.Out，换掉不影响协议。）
    //
    // 总时限（2026-11-02）：整次调用放进 BoundedExclusiveRunner，最多 OverallBudgetMs(timeoutMs)；到点强制关连接、
    // 照样返回失败，卡在驱动里的线程不再占着工具闸。原来用静态锁包住整次调用：上一次卡死就永远不放锁，第二次调用跟着等死。
    internal static class S7PlusSymbolReader
    {
        private static readonly BoundedExclusiveRunner Runner = new BoundedExclusiveRunner();

        // 诊断行写 stderr（stdio MCP 只用 stdout）；写失败不影响读值。
        private static class Log
        {
            internal static void Info(string msg) { try { Console.Error.WriteLine("[S7CommPlus] " + msg); } catch { } }
        }

        /// <summary>整次调用（连接 + TLS + 浏览 + 分块读 + 断开）的总时限：每个请求的 timeoutMs × 6 + 15 s，最多 300 s。</summary>
        internal static int OverallBudgetMs(int timeoutMs) => Math.Min(300000, S7PlusSymbolSelect.ClampTimeout(timeoutMs) * 6 + 15000);

        private sealed class ConnHolder
        {
            private volatile S7CommPlusConnection? _conn;
            private volatile bool _aborted;
            /// <summary>已超时放弃并强关连接：后面的请求每个都要等满超时才返回，被放弃的线程看到它就收手。</summary>
            public bool Aborted => _aborted;
            public void Set(S7CommPlusConnection? c) => _conn = c;
            public void Abort() { _aborted = true; try { _conn?.Abort(); } catch (Exception ex) { Log.Info("S7CommPlus force-close threw " + ex.GetType().Name + ": " + ex.Message); } }
        }

        internal sealed class Item
        {
            public string Name = "";
            public string Type = "";
            public object? Value;
            public short Quality;
            public ulong ReadError;
            public bool Unsupported;
            public string? ErrorText;
            public bool Ok => !Unsupported && ErrorText == null && ReadError == 0 && (Quality & 0xC0) == 0xC0;
        }

        internal sealed class Result
        {
            public bool Connected;
            public string? Error;
            public string DeviceIdentity = "";
            public bool? IdentityConfirmed;
            public int BrowsedCount;
            public long ConnectMs, BrowseMs, ReadMs, ElapsedMs;
            public S7PlusSymbolSelect.Selection? Selection;
            public List<Item> Items = new List<Item>();
            public List<string> DriverLog = new List<string>();
        }

        internal static Result Read(string ip, IList<string> names, string prefix, int maxItems,
                                    string password, string expectIdentityContains, int timeoutMs)
        {
            var total = System.Diagnostics.Stopwatch.StartNew();
            var holder = new ConnHolder();
            int budget = OverallBudgetMs(timeoutMs);
            var st = Runner.Run(() => ReadCore(ip, names, prefix, maxItems, password, expectIdentityContains, timeoutMs, holder),
                                budget, holder.Abort, 3000, out var done, out var thrown);
            switch (st)
            {
                case BoundedExclusiveRunner.Status.Completed:
                    return done!;
                case BoundedExclusiveRunner.Status.Busy:
                    return new Result
                    {
                        ElapsedMs = total.ElapsedMilliseconds,
                        Error = $"A previous S7CommPlus call is still stuck inside the driver ({Runner.BusySeconds}s). This call was NOT sent to {ip}. "
                              + "Retry in a minute; if it stays busy, restart the engine to clear it. Nothing was written to any CPU."
                    };
                case BoundedExclusiveRunner.Status.TimedOut:
                    Log.Info($"S7CommPlus [{ip}]: call abandoned after {budget} ms (stuck inside the driver); connection force-closed");
                    return new Result
                    {
                        ElapsedMs = total.ElapsedMilliseconds,
                        Error = $"S7CommPlus call to {ip} did not finish within {budget / 1000}s and was abandoned (stuck inside the driver; timeoutMs applies per request). "
                              + $"The connection was force-closed; nothing was written to the CPU. The request that was in flight may keep the reader busy for up to about {S7PlusSymbolSelect.ClampTimeout(timeoutMs) / 1000}s more, and the CPU may keep the old session briefly - retry after that."
                    };
                default:
                    return new Result { ElapsedMs = total.ElapsedMilliseconds, Error = "S7CommPlus read threw " + thrown?.GetType().Name + ": " + thrown?.Message };
            }
        }

        private static Result ReadCore(string ip, IList<string> names, string prefix, int maxItems,
                                       string password, string expectIdentityContains, int timeoutMs, ConnHolder holder)
        {
            var r = new Result();
            var total = System.Diagnostics.Stopwatch.StartNew();
            {
                var originalOut = Console.Out;
                var captured = new StringWriter();
                Console.SetOut(TextWriter.Synchronized(captured));
                S7CommPlusConnection? conn = null;
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    conn = new S7CommPlusConnection();
                    holder.Set(conn);
                    int res = conn.Connect(ip, password ?? "", "", S7PlusSymbolSelect.ClampTimeout(timeoutMs));
                    r.ConnectMs = sw.ElapsedMilliseconds;
                    if (res != 0)
                    {
                        conn = null; // 驱动在失败分支里已自行断开
                        r.Error = $"S7CommPlus connect/TLS handshake to {ip} failed (res={res}). Check the IP is reachable on port 102, the CPU is S7-1200/1500 with TLS-capable firmware, and supply the CPU access password if protection is set.";
                        return r;
                    }
                    r.Connected = true;
                    r.DeviceIdentity = conn.DeviceIdentity ?? "";

                    if (!string.IsNullOrWhiteSpace(expectIdentityContains))
                    {
                        r.IdentityConfirmed = r.DeviceIdentity.IndexOf(expectIdentityContains, StringComparison.OrdinalIgnoreCase) >= 0;
                        if (r.IdentityConfirmed != true)
                        {
                            r.Error = $"Identity guard tripped: CPU at {ip} reports '{r.DeviceIdentity}', which does not contain '{expectIdentityContains}'. Nothing was read.";
                            return r;
                        }
                    }

                    sw.Restart();
                    res = conn.Browse(out List<VarInfo> vars);
                    r.BrowseMs = sw.ElapsedMilliseconds;
                    if (res != 0 || vars == null)
                    {
                        r.Error = $"S7CommPlus symbol browse failed (res={res}).";
                        return r;
                    }
                    r.BrowsedCount = vars.Count;

                    var byName = new Dictionary<string, VarInfo>(StringComparer.Ordinal);
                    var order = new List<string>(vars.Count);
                    foreach (var v in vars)
                        if (v?.Name != null && !byName.ContainsKey(v.Name)) { byName[v.Name] = v; order.Add(v.Name); }

                    r.Selection = S7PlusSymbolSelect.Select(order, names, prefix, maxItems);
                    if (r.Selection.Selected.Count == 0) return r;

                    // TagFactory 对驱动不认的数据类型返回 null（并打一行 Unknown softdatatype）：这种不发读，单独报出来。
                    var tags = new List<PlcTag>();
                    foreach (var n in r.Selection.Selected)
                    {
                        var tag = PlcTags.TagFactory(n, new ItemAddress(byName[n].AccessSequence), byName[n].Softdatatype);
                        // 驱动的 WSTRING 标签默认最大长度 254，CPU 回来更长的串（WSTRING 最长 16382）时 setter 抛异常；
                        // 这个上限只用于写（这里从不写），读时放到最大
                        if (tag is PlcTagWString) tag = new PlcTagWString(n, new ItemAddress(byName[n].AccessSequence), byName[n].Softdatatype, ushort.MaxValue);
                        if (tag != null) tags.Add(tag);
                        else r.Items.Add(new Item { Name = n, Type = "Unsupported(softdatatype " + byName[n].Softdatatype + ")", ReadError = ulong.MaxValue, Unsupported = true });
                    }
                    if (tags.Count == 0) return r;
                    sw.Restart();
                    var failed = new Dictionary<PlcTag, string>();
                    try { res = conn.ReadTags(tags); }
                    catch (Exception ex)
                    {
                        // 某一项的解析抛了（驱动逐项 ProcessReadResult，一项抛整批丢）：逐个重读，只让抛的那项失败
                        captured.WriteLine("ReadTags threw " + ex.GetType().Name + ": " + ex.Message + " — retrying one by one");
                        res = 0;
                        foreach (var t in tags)
                        {
                            if (holder.Aborted) { failed[t] = "not read: the call was abandoned (timeout)"; continue; }
                            try
                            {
                                int one = conn.ReadTags(new[] { t });
                                if (one != 0) failed[t] = $"S7CommPlus read failed (res={one})";
                            }
                            catch (Exception e1) { failed[t] = "value could not be decoded: " + e1.GetType().Name + ": " + e1.Message; }
                        }
                    }
                    r.ReadMs = sw.ElapsedMilliseconds;
                    foreach (var t in tags)
                    {
                        r.Items.Add(new Item
                        {
                            Name = t.Name,
                            Type = S7PlusSymbolSelect.TypeNameOf(t.GetType()),
                            Value = ValueOf(t),
                            Quality = t.Quality,
                            ReadError = t.LastReadError,
                            ErrorText = failed.TryGetValue(t, out var why) ? why : null
                        });
                    }
                    if (res != 0) r.Error = $"S7CommPlus read failed (res={res}); no value in this response is current.";
                    return r;
                }
                catch (Exception ex)
                {
                    r.Error = "S7CommPlus read threw " + ex.GetType().Name + ": " + ex.Message;
                    return r;
                }
                finally
                {
                    // 已强关的连接再发断开报文只会再等满一个超时
                    if (holder.Aborted) captured.WriteLine("connection was force-closed after the timeout; Disconnect skipped");
                    else try { conn?.Disconnect(); } catch (Exception ex) { captured.WriteLine("Disconnect threw " + ex.GetType().Name + ": " + ex.Message); }
                    Console.SetOut(originalOut);
                    r.ElapsedMs = total.ElapsedMilliseconds;
                    foreach (var line in captured.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        r.DriverLog.Add(line);
                    if (r.DriverLog.Count > 0) Log.Info("S7CommPlus driver [" + ip + "]: " + string.Join(" | ", r.DriverLog));
                }
            }
        }

        /// <summary>
        /// 标签的值。多数驱动标签类有 Value 属性；没有的（PlcTagS5Time）和 Value 不完整的（PlcTagDTL 纳秒另存）单独取，
        /// 否则读出 null 还报 Good、或毫秒被抹成 0（2026-10-12 审查）。离线闸见 S7PlusSymbolReadTests。
        /// </summary>
        private static object? ValueOf(PlcTag t) => t switch
        {
            PlcTagS5Time s => S7PlusSymbolSelect.S5TimeOf(s.TimeBase, s.TimeValue),
            PlcTagDTL d => S7PlusSymbolSelect.DtlText(d.Value, d.ValueNanosecond),
            _ => t.GetType().GetProperty("Value")?.GetValue(t),
        };
    }
}
