using System.Windows.Input;

namespace Deskbar.App;

// WHETHER THE USER IS ACTING RIGHT NOW (Deskbar task 7cbffc3d; Petre: "why did this task close? did I?"). Every status
// change is stamped with who made it (TaskService.CauseInEffect). The control pipe and the hooks say so themselves; the
// user's own clicks and keys do not, and there are too many buttons, menu items, drags and shortcuts that move a status
// for each to remember to. So this watches WPF's input instead: while a mouse button, a key or a touch is being routed
// through Deskbar's windows (between InputManager's PreNotifyInput and PostNotifyInput for that input), whatever the
// handlers commit is the user's doing.
//
// Input can nest (a click that opens a modal dialog routes the dialog's own input inside it), so each input saves the
// value it found and puts it back when it is done, rather than clearing it: the click's own commit after the dialog
// closes is still his. A status a click moves later, after an await or a timer, is not covered unless the deferral
// carries it (Carried: the menus that close a task once they have closed themselves); it is logged with no one named,
// which the chat shows as no one rather than a wrong name.
static class TaskInputCause
{
    static bool acting;
    static readonly Stack<bool> outer = new();

    /// <summary>Hooks WPF's input once and returns the check TaskService.UserActing reads.</summary>
    public static Func<bool> Watch()
    {
        var input = InputManager.Current;
        input.PreNotifyInput += (_, e) =>
        {
            outer.Push(acting);
            acting = acting || e.StagingItem.Input is MouseButtonEventArgs or KeyEventArgs or TouchEventArgs;
        };
        input.PostNotifyInput += (_, _) => acting = outer.Count > 0 && outer.Pop();
        return () => acting;
    }

    /// <summary>
    /// <paramref name="act"/>, to run later (a Dispatcher.BeginInvoke after a menu closes), carrying whether the user was
    /// acting when this was called: a "Close anyway" picked from a menu is his close even though it runs a moment later.
    /// </summary>
    public static Action Carried(Action act)
    {
        var was = acting;
        return () =>
        {
            var before = acting;
            acting = before || was;
            try { act(); }
            finally { acting = before; }
        };
    }
}
