using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Deskbar.Windows.Monitoring;

// HEARS WINDOWS' LOW-MEMORY SIGNAL and keeps what memory was at each one (SystemMemory.cs in Core has why: the signal is what
// Claude Code stops a session's command on, and it is over in milliseconds, so only a listener can say what it was about).
//
// The wait is the thread pool's (RegisterWaitForSingleObject), which costs nothing until the signal comes. The object stays
// signalled for as long as memory is short, so each signal is followed by a second of not listening; without it a real
// shortage would have this loop spinning on the very PC that is short. A long shortage is then about one signal a second.
public sealed class LowMemoryListener : IDisposable
{
    static readonly TimeSpan Rest = TimeSpan.FromSeconds(1);

    const int LowMemoryResourceNotification = 0;

    readonly DateTimeOffset since = DateTimeOffset.Now;
    readonly WaitHandle? notification;
    readonly IDisposable listening;
    // Swapped whole on the pool's thread, read from any.
    volatile ImmutableQueue<LowMemorySignal> signals = [];

    public LowMemoryListener()
    {
        var handle = CreateMemoryResourceNotification(LowMemoryResourceNotification);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            listening = Disposable.Empty;
            return;
        }
        // ManualResetEvent only as the holder of the handle: WaitHandle itself is abstract.
        var waitable = new ManualResetEvent(false);
        waitable.SafeWaitHandle.Dispose();
        waitable.SafeWaitHandle = handle;
        notification = waitable;
        listening = Repeated(NextSignal(waitable), Rest)
            .Subscribe(_ => signals = signals.With(new LowMemorySignal(DateTimeOffset.Now, SystemMemory.Read())));
    }

    /// <summary>The signals heard in the last hour and since when; none when Windows gave nothing to listen on.</summary>
    public Maybe<LowMemoryLog> Heard =>
        notification is null ? Maybe<LowMemoryLog>.None : new LowMemoryLog(since, signals.ToArray());

    /// <summary>One signal at a time, with <paramref name="rest"/> of not listening after each.</summary>
    internal static IObservable<Unit> Repeated(IObservable<Unit> next, TimeSpan rest) =>
        next.Concat(Observable.Timer(rest).Select(_ => Unit.Default).IgnoreElements()).Repeat();

    /// <summary>Completes after the first time <paramref name="handle"/> is signalled; unsubscribing ends the wait.</summary>
    internal static IObservable<Unit> NextSignal(WaitHandle handle) =>
        Observable.Create<Unit>(observer =>
        {
            var wait = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) =>
            {
                observer.OnNext(Unit.Default);
                observer.OnCompleted();
            }, null, Timeout.Infinite, executeOnlyOnce: true);
            return Disposable.Create(() => wait.Unregister(null));
        });

    public void Dispose()
    {
        listening.Dispose();
        notification?.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeWaitHandle CreateMemoryResourceNotification(int notificationType);
}
