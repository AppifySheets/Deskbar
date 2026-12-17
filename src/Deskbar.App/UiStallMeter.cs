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
    static readonly FieldInfo? TickField = typeof(DispatcherTimer).GetField("Tick", BindingFlags.Instance | BindingFlags.NonPublic);

    // Operations under way on the UI thread, outermost first. Written on the UI thread (hooks), read on the watcher's.
    static readonly List<DispatcherOperation> Running = [];
    static readonly Lock RunningGate = new();
    static int lastMessage;

    /// <summary>Starts the meter for `ui` (the app's dispatcher), writing to `write`. Call once, on the UI thread.</summary>
    public static void Start(Dispatcher ui, Action<string> write)
    {
        ui.Hooks.OperationStarted += (_, e) => { lock (RunningGate) Running.Add(e.Operation); };
        ui.Hooks.OperationCompleted += (_, e) => Ended(e.Operation);
        ui.Hooks.OperationAborted += (_, e) => Ended(e.Operation);
        ComponentDispatcher.ThreadPreprocessMessage += (ref MSG msg, ref bool _) => lastMessage = msg.message;

        var watch = new UiStallWatch(Describe, write);
        // AboveNormal: a busy machine is when stalls happen, and a watcher starved of CPU would blame the UI thread for
        // its own lateness. Background, so it never keeps the process alive on exit.
        var watcher = new Thread(() =>
        {
            while (true)
            {
                if (watch.Tick(DateTime.UtcNow))
                    ui.BeginInvoke(DispatcherPriority.Send, () => watch.Answered(DateTime.UtcNow));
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
        }
    }

    // What the UI thread is running, innermost first: "FloatingBar.Rebuild, inside App.RunControl (lambda)".
    static string Describe()
    {
        List<DispatcherOperation> now;
        lock (RunningGate) now = [.. Running];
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
            return OwnDelegateIn(method.Target, depth: 0, seen: new HashSet<object>(ReferenceEqualityComparer.Instance)) is { } ours
                ? $"{Of(ours)} (via {Of(method)})"
                : Of(method);
        }
        catch (Exception error)
        {
            return $"an operation at {operation.Priority} (unnamed: {error.GetType().Name})";
        }
    }

    static bool IsOurs(Delegate method) =>
        method.Method.DeclaringType?.Assembly.GetName().Name?.StartsWith("Deskbar", StringComparison.Ordinal) == true;

    // A bounded walk of the objects a framework delegate captured, looking for the first delegate of ours. Depth 5 and 40
    // fields per object are enough for Rx's ObserveOn chain (closure, scheduled action, sink, observer, onNext) and keep a
    // big object graph from turning a trace line into a crawl. Only references are read, on the watcher thread, so a
    // field changing under it gives at worst a wrong or missing name, never a fault.
    static Delegate? OwnDelegateIn(object? target, int depth, HashSet<object> seen)
    {
        if (target is null || depth > 5 || target is string || target.GetType().IsPrimitive || !seen.Add(target)) return null;
        if (target is Delegate found)
        {
            if (IsOurs(found)) return found;
            return found.GetInvocationList().Select(item => OwnDelegateIn(item.Target, depth + 1, seen)).FirstOrDefault(item => item is not null);
        }
        if (target.GetType().IsValueType) return null;
        return target.GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => !field.FieldType.IsPrimitive && field.FieldType != typeof(string))
            .Take(40)
            .Select(field => OwnDelegateIn(field.GetValue(target), depth + 1, seen))
            .FirstOrDefault(item => item is not null);
    }

    // "Type.Method", with a compiler-made lambda shortened to its enclosing member: "<RunControl>b__12_0" in
    // "App+<>c__DisplayClass12_0" reads "App.RunControl (lambda)".
    static string Of(Delegate method)
    {
        var info = method.Method;
        var type = info.DeclaringType;
        while (type is { DeclaringType: not null } && type.Name.StartsWith('<')) type = type.DeclaringType;
        var typeName = type?.Name ?? "?";
        var name = info.Name;
        if (name.StartsWith('<') && name.IndexOf('>') is var close and > 1)
            return $"{typeName}.{name[1..close]} (lambda)";
        return $"{typeName}.{name}";
    }
}
