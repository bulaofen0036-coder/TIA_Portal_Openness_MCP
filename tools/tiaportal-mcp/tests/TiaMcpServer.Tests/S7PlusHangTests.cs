using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using TiaMcpServer.Runtime;

namespace TiaMcpServer.Tests
{
    /// <summary>
    /// 2026-11-02：ReadPlcSymbolsS7Plus 连续读 1211C 第二次卡死、timeoutMs 不管用、整个引擎堵住。
    /// 修法 = 驱动调用套 BoundedExclusiveRunner（总时限 + 到点强制断开 + 卡住时后来者立即 Busy）。
    /// 这里用会卡死的假 body 做故障注入（驱动那半要真 CPU 验证：S7-1200 连读 20 次、PLCSIM Advanced 连读 40 次）。
    /// </summary>
    internal static class S7PlusHangTests
    {
        internal static void Run(Action<bool, string> check)
        {
            // 1 反向哨兵：正常返回的调用必须原样拿到结果，且不调 abort
            {
                var r = new BoundedExclusiveRunner();
                int aborts = 0;
                var st = r.Run(() => 42, 2000, () => aborts++, 500, out var v, out var e);
                check(st == BoundedExclusiveRunner.Status.Completed && v == 42 && e == null && aborts == 0 && !r.IsBusy,
                    "正常调用：Completed、结果原样、不调 abort、结束后空闲");
            }

            // 2 永远不返回、abort 也放不出来：必须在 时限+宽限 附近返回 TimedOut，abort 恰好调一次
            {
                var r = new BoundedExclusiveRunner();
                var never = new ManualResetEventSlim(false);
                int aborts = 0;
                var sw = Stopwatch.StartNew();
                var st = r.Run(() => { never.Wait(); return 1; }, 300, () => Interlocked.Increment(ref aborts), 200, out _, out _);
                long ms = sw.ElapsedMilliseconds;
                check(st == BoundedExclusiveRunner.Status.TimedOut && aborts == 1 && ms >= 280 && ms < 3000,
                    $"卡死的调用：{ms} ms 内返回 TimedOut、abort 调一次（原来 lock 里无限等）");

                // 3 被放弃的线程还卡着：后来者立即 Busy，不执行 body（不往 PLC 发报文），也不排队等
                int ran = 0;
                sw.Restart();
                var st2 = r.Run(() => { ran++; return 2; }, 5000, null, 0, out _, out _);
                check(st2 == BoundedExclusiveRunner.Status.Busy && ran == 0 && sw.ElapsedMilliseconds < 200 && r.IsBusy,
                    "上一次仍卡着：后来者立即 Busy、body 没执行");

                // 4 卡住的线程终于退出后，恢复空闲、下一次照常执行
                never.Set();
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (r.IsBusy && DateTime.UtcNow < deadline) Thread.Sleep(10);
                var st3 = r.Run(() => 3, 2000, null, 0, out var v3, out _);
                check(!r.IsBusy && st3 == BoundedExclusiveRunner.Status.Completed && v3 == 3, "卡住的线程退出后恢复空闲，下一次照常执行");
            }

            // 5 abort 能把卡住的线程放出来（模拟关 socket 让驱动的读失败退出）：仍按超时报，但随后立即空闲
            {
                var r = new BoundedExclusiveRunner();
                var gate = new ManualResetEventSlim(false);
                var st = r.Run(() => { gate.Wait(); return 5; }, 200, () => gate.Set(), 2000, out var v, out _);
                check(st == BoundedExclusiveRunner.Status.TimedOut && v == 0 && !r.IsBusy,
                    "abort 放出了线程：仍报 TimedOut（读到一半被断开不当成功）、结果不交出、随即空闲");
            }

            // 6 body 抛异常：Faulted 带原异常，不卡、不留忙
            {
                var r = new BoundedExclusiveRunner();
                var st = r.Run<int>(() => throw new InvalidOperationException("boom"), 2000, null, 0, out _, out var e);
                check(st == BoundedExclusiveRunner.Status.Faulted && e is InvalidOperationException && !r.IsBusy, "body 抛异常：Faulted、原异常、不留忙");
            }

            // 7 反向哨兵：慢但在时限内完成的调用不能被误判超时
            {
                var r = new BoundedExclusiveRunner();
                var st = r.Run(() => { Thread.Sleep(150); return 7; }, 1500, () => { }, 0, out var v, out _);
                check(st == BoundedExclusiveRunner.Status.Completed && v == 7, "慢但在时限内：Completed（不误判超时）");
            }

            // 8 总时限公式：默认 5000 → 45 s；上限 300 s；不会比单个请求超时还短
            check(S7PlusSymbolReaderBudget(5000) == 45000, "总时限：timeoutMs=5000 → 45 s");
            check(S7PlusSymbolReaderBudget(int.MaxValue) == 300000, "总时限上限 300 s");
            check(S7PlusSymbolReaderBudget(0) > S7PlusSymbolSelect.ClampTimeout(0), "总时限比单个请求超时长");

            RunSource(check);
        }

        // S7PlusSymbolReader 依赖驱动，不进测试工程；公式在这里按源码同式核一遍，并用源码扫描对拍（见 RunSource）
        private static int S7PlusSymbolReaderBudget(int timeoutMs) => Math.Min(300000, S7PlusSymbolSelect.ClampTimeout(timeoutMs) * 6 + 15000);

        private static void RunSource(Action<bool, string> check)
        {
            string root = FindToolsRoot();
            string reader = File.ReadAllText(Path.Combine(root, "src", "TiaMcpServer", "Runtime", "S7PlusSymbolReader.cs"));
            string client = File.ReadAllText(Path.Combine(root, "vendor", "S7CommPlusDriver", "src", "S7CommPlusDriver", "Net", "S7Client.cs"));
            string conn = File.ReadAllText(Path.Combine(root, "vendor", "S7CommPlusDriver", "src", "S7CommPlusDriver", "S7CommPlusConnection.cs"));

            check(!Regex.IsMatch(reader, @"\block\s*\(\s*Gate\s*\)"), "S7PlusSymbolReader 不再用 lock(Gate)（上一次卡死就永远不放锁）");
            check(reader.Contains("Runner.Run(") && reader.Contains("holder.Abort"), "S7PlusSymbolReader 经 BoundedExclusiveRunner 调驱动，超时调 Abort");
            check(reader.Contains("ClampTimeout(timeoutMs) * 6 + 15000") && reader.Contains("Math.Min(300000"), "总时限公式与本测试对拍（改一边另一边先红）");
            check(reader.Contains("holder.Set(conn)"), "连接建好就登记给 holder（否则超时时 Abort 找不到连接）");
            var reread = Regex.Match(reader, @"retrying one by one[\s\S]*?foreach \(var t in tags\)\s*\{(?<b>[\s\S]*?)conn\.ReadTags\(new\[\]");
            check(reread.Success && reread.Groups["b"].Value.Contains("holder.Aborted"), "超时放弃后逐个重读收手（否则每个符号再等满超时，「忙」可拖几十分钟）");
            check(Regex.IsMatch(reader, @"if \(holder\.Aborted\)[^\n]*\n\s*else try \{ conn\?\.Disconnect\(\)"), "超时放弃后不再发断开报文（已强关，再发只会多等一个超时）");

            var join = Regex.Match(client, @"public int Disconnect\(\)\s*\{(?<b>[\s\S]*?)\n\t\t\}");
            check(join.Success && Regex.IsMatch(join.Groups["b"].Value, @"m_runThread\?\.Join\(\s*\d+\s*\)") && !join.Groups["b"].Value.Contains("Join();"),
                "驱动 S7Client.Disconnect 等接收线程有时限（原来无时限 Join）");
            check(Regex.IsMatch(client, @"volatile\s+bool\s+m_runThread_DoStop"), "接收循环的停止标志是 volatile");
            check(Regex.IsMatch(client, @"public void Abort\(\)") && Regex.IsMatch(conn, @"public void Abort\(\)\s*\{\s*m_client\?\.Abort\(\);"),
                "驱动有强制断开 Abort（连接层转给 S7Client）");

            // 必错哨兵：判据对原来的写法必须判红
            string oldReader = "lock (Gate)\n{\n conn.Connect(";
            check(Regex.IsMatch(oldReader, @"\block\s*\(\s*Gate\s*\)"), "哨兵：旧写法 lock (Gate) 能被认出");
            string oldClient = "public int Disconnect()\n\t\t{\n\t\t\tm_runThread_DoStop = true;\n\t\t\tm_runThread?.Join();\n\t\t}";
            var m = Regex.Match(oldClient, @"public int Disconnect\(\)\s*\{(?<b>[\s\S]*?)\n\t\t\}");
            check(m.Success && !Regex.IsMatch(m.Groups["b"].Value, @"m_runThread\?\.Join\(\s*\d+\s*\)"), "哨兵：旧写法无时限 Join 能被认出");
            var oldLoop = Regex.Match("retrying one by one\");\n res = 0;\n foreach (var t in tags)\n {\n try\n {\n int one = conn.ReadTags(new[] { t });", @"retrying one by one[\s\S]*?foreach \(var t in tags\)\s*\{(?<b>[\s\S]*?)conn\.ReadTags\(new\[\]");
            check(oldLoop.Success && !oldLoop.Groups["b"].Value.Contains("holder.Aborted"), "哨兵：不看 Aborted 的旧重读循环能被认出");
        }

        private static string FindToolsRoot()
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !Directory.Exists(Path.Combine(d.FullName, "vendor", "S7CommPlusDriver"))) d = d.Parent;
            if (d == null) throw new DirectoryNotFoundException("tiaportal-mcp root (with vendor/S7CommPlusDriver) not found above " + AppContext.BaseDirectory);
            return d.FullName;
        }
    }
}
