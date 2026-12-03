using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ToolsPortable.Locks
{
    /// <summary>
    /// A FIFO async lock. Usage: using (await myLock.LockAsync()) { ... }
    /// </summary>
    public class MyAsyncLock
    {
        private readonly object _sync = new object();
        private readonly LinkedList<Waiter> _waiters = new LinkedList<Waiter>();
        private bool _isHeld;

        private sealed class Waiter
        {
            public readonly TaskCompletionSource<IDisposable> Tcs = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationTokenSource TimeoutCts;
        }

        private sealed class Releaser : IDisposable
        {
            private MyAsyncLock _host;

            public Releaser(MyAsyncLock host)
            {
                _host = host;
            }

            public void Dispose()
            {
                // Idempotent: a double Dispose must never release someone else's lock
                var host = Interlocked.Exchange(ref _host, null);
                host?.Release();
            }
        }

        public Task<IDisposable> LockAsync(int millisecondTimeout = int.MaxValue)
        {
            Waiter waiter;
            LinkedListNode<Waiter> node;

            lock (_sync)
            {
                if (!_isHeld)
                {
                    _isHeld = true;
                    return Task.FromResult<IDisposable>(new Releaser(this));
                }

                if (millisecondTimeout == 0)
                {
                    return Task.FromException<IDisposable>(new TimeoutException("Timeout exceeded and lock not established"));
                }

                waiter = new Waiter();
                node = _waiters.AddLast(waiter);

                if (millisecondTimeout != int.MaxValue && millisecondTimeout != Timeout.Infinite)
                {
                    waiter.TimeoutCts = new CancellationTokenSource();
                }
            }

            if (waiter.TimeoutCts != null)
            {
                _ = Task.Delay(millisecondTimeout, waiter.TimeoutCts.Token).ContinueWith(t =>
                {
                    if (t.IsCanceled)
                    {
                        return;
                    }

                    lock (_sync)
                    {
                        // Only time out if still waiting in the queue
                        if (node.List == null)
                        {
                            return;
                        }

                        _waiters.Remove(node);
                    }

                    waiter.Tcs.TrySetException(new TimeoutException("Timeout exceeded and lock not established"));
                }, TaskScheduler.Default);
            }

            return waiter.Tcs.Task;
        }

        private void Release()
        {
            Waiter next;

            lock (_sync)
            {
                if (_waiters.Count == 0)
                {
                    _isHeld = false;
                    return;
                }

                // Ownership transfers directly to the next waiter (lock stays held)
                next = _waiters.First.Value;
                _waiters.RemoveFirst();
            }

            next.TimeoutCts?.Cancel();

            // Continuations run asynchronously, so caller code never executes inside Release
            next.Tcs.TrySetResult(new Releaser(this));
        }
    }
}
