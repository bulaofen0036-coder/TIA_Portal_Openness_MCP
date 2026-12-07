using System;
using System.Threading;

namespace TiaMcpServer.Runtime
{
    // ───────────────────────────────────────────────────────────────────────────
    //  有时限、同一时刻只跑一个的调用器 —— 零依赖，可单测（S7PlusSymbolReader 用它包驱动调用）。
    //
    //  为什么要它（2026-11-02 现场）：ReadPlcSymbolsS7Plus 连续读 1211C，第二次常常卡死，timeoutMs 不管用，
    //  整个引擎跟着堵住（外层工具闸被占，连 GetState 都不回），只能杀引擎进程。驱动里能无限等的地方不止一处
    //  （断开时 Join 接收线程没有时限、TLS 层在两个线程间交接），逐处补时限补不全，所以在调用方加一道总时限：
    //  - 驱动调用放到独立后台线程跑，调用方最多等 budgetMs；
    //  - 到点调 abort（强制关掉连接，尽量把卡住的线程放出来），再等 graceMs，然后照样返回 TimedOut；
    //  - 被放弃的线程如果还没退出，本调用器保持「忙」，后来的调用**立即**拿到 Busy（不排队、不发报文），
    //    而不是像原来那样在锁上无限等。线程是后台线程，不挡进程退出。
    // ───────────────────────────────────────────────────────────────────────────
    internal sealed class BoundedExclusiveRunner
    {
        internal enum Status { Completed, Faulted, TimedOut, Busy }

        private int _busy;                 // 0 = 空闲，1 = 有调用（含被放弃、还没退出的）占着
        private long _busySinceTicksUtc;

        /// <summary>此刻是否有调用占着（含被放弃、仍卡在里面的）。</summary>
        internal bool IsBusy => Volatile.Read(ref _busy) == 1;

        /// <summary>最近一次 abort 自己抛的异常（没有则 null）。</summary>
        internal Exception? LastAbortError { get; private set; }

        /// <summary>占着多少秒（空闲时 0）。</summary>
        internal int BusySeconds
        {
            get
            {
                if (!IsBusy) return 0;
                var since = new DateTime(Interlocked.Read(ref _busySinceTicksUtc), DateTimeKind.Utc);
                return Math.Max(0, (int)(DateTime.UtcNow - since).TotalSeconds);
            }
        }

        internal Status Run<T>(Func<T> body, int budgetMs, Action? abort, int graceMs, out T? result, out Exception? error)
        {
            if (body == null) throw new ArgumentNullException(nameof(body));
            result = default;
            error = null;
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return Status.Busy;
            Interlocked.Exchange(ref _busySinceTicksUtc, DateTime.UtcNow.Ticks);

            T? r = default;
            Exception? ex = null;
            var done = new ManualResetEventSlim(false);
            var worker = new Thread(() =>
            {
                try { r = body(); }
                catch (Exception e) { ex = e; }
                finally
                {
                    Volatile.Write(ref _busy, 0);   // 线程真正退出才算空闲 —— 被放弃的线程卡着时后来者拿 Busy
                    done.Set();
                }
            })
            { IsBackground = true, Name = "BoundedExclusiveRunner" };
            worker.Start();

            if (!done.Wait(Math.Max(1, budgetMs)))
            {
                try { abort?.Invoke(); } catch (Exception e) { LastAbortError = e; }   // 放人失败不影响按时返回，留给调用方查
                // 给被强行断开的线程一点时间退出（退出了后来者就不会拿 Busy）；
                // 不管退没退出都按超时返回 —— 读到一半被断开，不能当成功
                done.Wait(Math.Max(0, graceMs));
                return Status.TimedOut;
            }
            result = r;
            error = ex;
            return ex == null ? Status.Completed : Status.Faulted;
        }
    }
}
