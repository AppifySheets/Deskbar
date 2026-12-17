using System.Reflection;
using System.Windows.Interop;
using System.Windows.Threading;
using Deskbar.Core.Diagnostics;

namespace Deskbar.App;

// The UI thread's stall meter: trace only, started once at startup when the trace switch is on (ClickTrace). The
// bookkeeping and the WHY are in Core's UiStallWatch; this file is the WPF half: the watcher thread that posts the probes,
// and the answer to "what is the UI thread running right now?".
//
// WHO HOLDS THE THREAD. The dispatcher's hooks (Dispatcher.Hooks) say when an operation starts and ends, so a list of the
// operations under way, innermost last, is kept from them; nested ones happen whenever an operation pumps (a modal menu,
// a COM call that waits in a message loop). The hooks run on the UI thread and only add or remove a reference, so they
// cost next to nothing; naming an operation (reflection) happens on the watcher thread, only once a probe is late.
//
// NOT EVERY STALL IS A DISPATCHER OPERATION. WinEvent callbacks (WindowMonitor), the bar's own window procedures and
// low-level hooks run from the message loop with no operation around them. Then the list is empty, and the line says so
// and names the last message the loop took (ComponentDispatcher's pre-process hook sees each one): "WM_TIMER" or a
// WinEvent-sized silence then points at a callback, which narrows the search to a handful of places.
//
// NAMES. A DispatcherOperation does not expose its delegate publicly; WPF keeps it in a private field (`_method`, the
// same field its internal Name property reads). A DispatcherTimer's operation names the timer's FireTick, which says
// nothing, so for a timer the names of its Tick handlers are given instead. An Rx ObserveOn or a lambda names its
// compiler-made method; the declaring type and the enclosing member it carries ("App.RunControl") are usually enough.
// Reflection that fails gives the operation's priority instead of a name: a trace line must never throw.
static class UiStallMeter
{
    static readonly TimeSpan Every = TimeSpan.FromMilliseconds(50);
    static readonly FieldInfo? MethodField = typeof(DispatcherOperation).GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic);
    // The operation's argument: DispatcherSynchronizationContext.Post (how the app's SynchronizationContextScheduler
    // reaches the dispatcher) queues Rx's callback with Rx's STATE as this argument, so our handler hangs off it, not off
    // the callback.
    static readonly FieldInfo? ArgsField = typeof(DispatcherOperation).GetField("_args", BindingFlags.Instance | BindingFlags.NonPublic);
    static readonly FieldInfo? TickField = typeof(DispatcherTimer).GetField("Tick", BindingFlags.Instance | BindingFlags.NonPublic);

    // Operations under way on the UI thread, outermost first. Written on the UI thread (hooks), read on the watcher's.
    static readonly List<DispatcherOperation> Running = [];
    static readonly Lock RunningGate = new();
    static volatile int lastMessage;
    // Start is called from inside App.OnStartup, which itself runs as a dispatcher operation that began before the hooks
    // were attached, so it is never in Running. Until it ends (the first OperationCompleted for an operation we never saw
    // start), an empty Running means "still in OnStartup", not "a window procedure": the startup loads are what the
    // early start is for, and they would all be mislabelled otherwise.
    static volatile bool inStartingOperation;
    // The probes' clock: a Stopwatch does not jump when the wall clock is set (DateTime.UtcNow does), and a jump would
    // read as a stall of its size. UiStallWatch takes DateTime, so the elapsed time is laid on an arbitrary origin.
    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    static DateTime Now => DateTime.UnixEpoch + Clock.Elapsed;
    // Caps on the reflection walk (OwnDelegateIn), so naming one operation stays a few milliseconds at worst.
    const int MaxDepth = 6;
    const int MaxVisited = 300;
    const int MaxFieldsPerObject = 40;

    /// <summary>Starts the meter for `ui` (the app's dispatcher), writing to `write`. Call once, on the UI thread.</summary>
    public static void Start(Dispatcher ui, Action<string> write)
    {
        inStartingOperation = true;
        ui.Hooks.OperationStarted += (_, e) => { lock (RunningGate) Running.Add(e.Operation); };
        ui.Hooks.OperationCompleted += (_, e) => Ended(e.Operation);
        ui.Hooks.OperationAborted += (_, e) => Ended(e.Operation);
        ComponentDispatcher.ThreadPreprocessMessage += (ref MSG msg, ref bool _) => lastMessage = msg.message;

        var watch = new UiStallWatch(Describe, write);
        // AboveNormal: a busy machine is when stalls happen, and a watcher starved of CPU would blame the UI thread for
        // its own lateness. Background, so it never keeps the process alive on exit.
        var watcher = new Thread(() =>
        {
            // Ends with the dispatcher: past that no probe can run, and every one would read as a stall until exit.
            while (!ui.HasShutdownStarted)
            {
                if (watch.Tick(Now))
                {
                    var probe = ui.BeginInvoke(DispatcherPriority.Send, () => watch.Answered(Now));
                    // A dispatcher that is shutting down hands back an operation already aborted, without throwing, and
                    // one still queued at shutdown is aborted later: either way Answered never runs.
                    probe.Aborted += (_, _) => watch.Abandon();
                    if (probe.Status == DispatcherOperationStatus.Aborted) watch.Abandon();
                }
                Thread.Sleep(Every);
            }
        }) { IsBackground = true, Name = "Deskbar UI stall meter", Priority = ThreadPriority.AboveNormal };
        watcher.Start();
        write($"ui stall meter on: a line for every {UiStallWatch.Threshold.TotalMilliseconds:0} ms or more the UI thread did not answer");
    }

    static void Ended(DispatcherOperation operation)
    {
        lock (RunningGate)
        {
            // From the end: the one ending is almost always the innermost.
            var at = Running.LastIndexOf(operation);
            if (at >= 0) Running.RemoveAt(at);
            // One we never saw start: the operation Start was called from (see inStartingOperation) has ended.
            else inStartingOperation = false;
        }
    }

    // What the UI thread is running, innermost first: "FloatingBar.Rebuild, inside App.RunControl (lambda)".
    static string Describe()
    {
        List<DispatcherOperation> now;
        lock (RunningGate) now = [.. Running];
        if (now.Count == 0 && inStartingOperation)
            return "App.OnStartup (the operation that started the meter)";
        if (now.Count == 0)
            return $"no dispatcher operation (a window procedure, WinEvent or hook callback; last message 0x{lastMessage:X4})";
        return string.Join(", inside ", Enumerable.Reverse(now).Select(Name));
    }

    static string Name(DispatcherOperation operation)
    {
        try
        {
            if (MethodField?.GetValue(operation) is not Delegate method) return $"an operation at {operation.Priority}";
            if (method.Target is DispatcherTimer timer && TickField?.GetValue(timer) is Delegate tick)
                return $"timer ({timer.Interval.TotalMilliseconds:0} ms) {string.Join(" + ", tick.GetInvocationList().Select(Of))}";
            if (IsOurs(method)) return Of(method);
            // Not ours: an Rx ObserveOn (DispatcherScheduler's lambda) or another framework wrapper. Our handler is
            // somewhere in what that delegate captured (the scheduled action, the sink, its observer's onNext).
            // On .NET 10 a timer's operation is a lambda in DispatcherTimer.Restart (measured with a probe), not FireTick
            // with the timer as its target, so the branch above rarely fires; the walk reaches the timer's Tick handlers
            // through the lambda's closure instead, and the line says it was a timer.
            var via = OuterType(method.Method.DeclaringType) == typeof(DispatcherTimer) ? "a DispatcherTimer" : Of(method);
            return OwnDelegateIn(method.Target, ArgsField?.GetValue(operation)) is { } ours
                ? $"{Of(ours)} (via {via})"
                : Of(method);
        }
        catch (Exception error)
        {
            return $"an operation at {operation.Priority} (unnamed: {error.GetType().Name})";
        }
    }

    // A compiler-made closure class ("<>c__DisplayClass12_0") stands for the type it is nested in.
    static Type? OuterType(Type? type) =>
        type is { DeclaringType: not null } && type.Name.StartsWith('<') ? OuterType(type.DeclaringType) : type;

    static bool IsOurs(Delegate method) =>
        method.Method.DeclaringType?.Assembly.GetName().Name?.StartsWith("Deskbar", StringComparison.Ordinal) == true;

    // A bounded, breadth-first walk of the objects a framework delegate captured, looking for the nearest delegate of ours.
    // Rx's ObserveOn chain is closure, scheduled action, sink, observer, onNext; the observer sits in a private field of
    // the sink's BASE class, so every class up the chain is read (GetFields alone skips a base's private fields).
    //
    // Two kinds of object are never entered, both found in review: our own meter (the dispatcher's hooks hold its lambdas,
    // so any path through the Dispatcher would "find" UiStallMeter.Start) and the dispatching machinery itself (the
    // Dispatcher, its hooks, synchronization contexts, Rx schedulers), which leads to everything and names nothing.
    // Breadth-first so the nearest delegate wins, with caps (MaxDepth, MaxVisited, MaxFieldsPerObject) so a big object
    // graph cannot turn a trace line into a crawl. Only references are read, on the watcher thread, so a field changing
    // under it gives at worst a wrong or missing name; Name catches anything reflection throws.
    static Delegate? OwnDelegateIn(params object?[] roots)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<(object Item, int Depth)>();
        roots.OfType<object>().ToList().ForEach(root => queue.Enqueue((root, 0)));
        while (queue.Count > 0 && seen.Count < MaxVisited)
        {
            var (item, depth) = queue.Dequeue();
            if (!seen.Add(item) || Skipped(item)) continue;
            if (item is Delegate found)
            {
                var own = found.GetInvocationList().FirstOrDefault(entry => IsOurs(entry) && !IsMeter(entry));
                if (own is not null) return own;
                found.GetInvocationList().Where(entry => entry.Target is not null && !IsMeter(entry))
                    .ToList().ForEach(entry => queue.Enqueue((entry.Target!, depth + 1)));
                continue;
            }
            if (depth >= MaxDepth) continue;
            FieldsOf(item.GetType())
                .Select(field => field.GetValue(item))
                .Where(value => value is not null)
                .ToList()
                .ForEach(value => queue.Enqueue((value!, depth + 1)));
        }
        return null;
    }

    // Reference-typed instance fields of the type and every base class, at most MaxFieldsPerObject: value types are left
    // out BEFORE the cap (a boxed struct holds no delegate we could name, and should not use up the budget).
    static IEnumerable<FieldInfo> FieldsOf(Type type) =>
        ClassChain(type)
            .SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(field => !field.FieldType.IsValueType && field.FieldType != typeof(string))
            .Take(MaxFieldsPerObject);

    // The type, then its base classes, up to but not including object.
    static IEnumerable<Type> ClassChain(Type type)
    {
        for (var at = type; at is not null && at != typeof(object); at = at.BaseType) yield return at;
    }

    static bool Skipped(object item) =>
        item is string or Dispatcher or DispatcherHooks or DispatcherObject or SynchronizationContext or System.Reactive.Concurrency.IScheduler
        || item.GetType().IsValueType || item.GetType() == typeof(UiStallWatch);

    static bool IsMeter(Delegate method) =>
        method.Method.DeclaringType is { } type && (type == typeof(UiStallMeter) || type.DeclaringType == typeof(UiStallMeter));

    // "Type.Method", with a compiler-made lambda shortened to its enclosing member: "<RunControl>b__12_0" in
    // "App+<>c__DisplayClass12_0" reads "App.RunControl (lambda)".
    static string Of(Delegate method)
    {
        var info = method.Method;
        var typeName = OuterType(info.DeclaringType)?.Name ?? "?";
        var name = info.Name;
        if (name.StartsWith('<') && name.IndexOf('>') is var close and > 1)
            return $"{typeName}.{name[1..close]} (lambda)";
        return $"{typeName}.{name}";
    }
}
