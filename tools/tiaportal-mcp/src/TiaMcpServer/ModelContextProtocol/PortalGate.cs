using System;
using System.Threading;
using System.Threading.Tasks;

namespace TiaMcpServer.ModelContextProtocol
{
    /// <summary>
    /// The one lock that lets a single tool call touch TIA Portal at a time (see <see cref="PortalGateTool"/>).
    ///
    /// It lives in its own zero-dependency file for one reason: a tool that has to wait for something slow
    /// and outside TIA Portal (a person approving a change in plc-fence) must be able to give the lock back
    /// while it waits, so other clients can still read the project, and take it again before it touches
    /// TIA Portal. <see cref="RunOutsideAsync{T}"/> does that, and the offline suite can test it.
    ///
    /// Which call holds the lock is tracked per async flow. A call that does not hold it (a CLI verb, a
    /// tool that is not gated) runs the work as it is, and the lock count is never changed for it.
    /// </summary>
    public static class PortalGate
    {
        internal static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        private static readonly AsyncLocal<Holder?> Current = new AsyncLocal<Holder?>();

        public sealed class Holder
        {
            internal bool Held;
        }

        /// <summary>Waits for the lock and marks this async flow as its holder.</summary>
        /// <remarks>Not async on purpose: an AsyncLocal set inside an async method does not reach the caller.</remarks>
        public static Task<Holder> EnterAsync(CancellationToken cancellationToken)
        {
            var wait = Gate.WaitAsync(cancellationToken);
            var holder = new Holder();
            Current.Value = holder;
            return wait.ContinueWith(t =>
            {
                t.GetAwaiter().GetResult();   // rethrows a cancellation: the lock was never taken
                holder.Held = true;
                return holder;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>Gives the lock back if this holder still has it. Safe to call once in a finally.</summary>
        public static void Exit(Holder holder)
        {
            if (holder != null && holder.Held)
            {
                holder.Held = false;
                Gate.Release();
            }
        }

        /// <summary>True when the current async flow holds the lock.</summary>
        public static bool HeldHere => Current.Value?.Held == true;

        /// <summary>
        /// Runs <paramref name="work"/> without the lock, then takes the lock back before returning.
        /// The work must not touch TIA Portal. If taking the lock back is cancelled, the exception is thrown
        /// and the caller no longer holds the lock (its <see cref="Exit"/> then does nothing).
        /// </summary>
        public static async Task<T> RunOutsideAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            var holder = Current.Value;
            if (holder == null || !holder.Held)
            {
                return await work().ConfigureAwait(false);
            }

            holder.Held = false;
            Gate.Release();
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                holder.Held = true;
            }
        }
    }
}
