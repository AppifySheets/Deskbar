using System.Windows.Input;

namespace Deskbar.App;

// WHETHER THE USER IS ACTING RIGHT NOW (Deskbar task 7cbffc3d; Petre: "why did this task close? did I?"). Every status
// change is stamped with who made it (TaskService.CauseInEffect). The control pipe and the hooks say so themselves; the
// user's own clicks and keys do not, and there are too many buttons, menu items, drags and shortcuts that move a status
// for each to remember to. So this watches WPF's input instead: while a mouse button, a key or a touch is being routed
// through Deskbar's windows (between InputManager's PreNotifyInput and PostNotifyInput for that input), whatever the
// handlers commit is the user's doing. A status a click moves later, after an await or a timer, is not covered and is
// logged with no one named, which the chat shows as no one rather than a wrong name.
static class TaskInputCause
{
    static bool acting;

    /// <summary>Hooks WPF's input once and returns the check TaskService.UserActing reads.</summary>
    public static Func<bool> Watch()
    {
        var input = InputManager.Current;
        // Set on every input's PreNotify, so a handler that threw past its PostNotify cannot leave it stuck on: the next
        // input of any kind puts it right.
        input.PreNotifyInput += (_, e) => acting = e.StagingItem.Input is MouseButtonEventArgs or KeyEventArgs or TouchEventArgs;
        input.PostNotifyInput += (_, _) => acting = false;
        return () => acting;
    }
}
