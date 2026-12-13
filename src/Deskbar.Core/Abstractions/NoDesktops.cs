using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Abstractions;

// The desktop service for a Windows whose desktops Deskbar does not drive: Windows 10 (WindowsRequirement.Support
// .WithoutDesktops, task 86c23055). Every call fails and nothing ever fires, so the app runs in compatibility mode.
//
// Why a service of its own and not just skipping Initialize on the real one: Slions.VirtualDesktop initialises itself
// on its first static call, so any later desktops call (the pipe's workspace list, a task's Go to, JumpTo's pin check)
// would still run its Windows 10 setup, compile the COM interop, and then really drive Windows 10's desktops, the
// path nobody has tested. With this in its place the library is never reached.
public sealed class NoDesktops : IVirtualDesktopService
{
    const string Unavailable = "Virtual desktops are not used on this Windows build.";

    public Result Initialize() => Result.Failure(Unavailable);
    public Result<IReadOnlyList<DesktopInfo>> GetDesktops() => Result.Failure<IReadOnlyList<DesktopInfo>>(Unavailable);
    public Result<DesktopInfo> Create(string name) => Result.Failure<DesktopInfo>(Unavailable);
    public Result Rename(Guid desktopId, string name) => Result.Failure(Unavailable);
    public Result Switch(Guid desktopId) => Result.Failure(Unavailable);
    public Result Remove(Guid desktopId) => Result.Failure(Unavailable);
    public Result Remove(Guid desktopId, Guid fallbackDesktopId) => Result.Failure(Unavailable);
    public Result MoveWindow(WindowHandle window, Guid desktopId) => Result.Failure(Unavailable);
    public Result<Guid> DesktopOf(WindowHandle window) => Result.Failure<Guid>(Unavailable);
    public Result Pin(WindowHandle window) => Result.Failure(Unavailable);
    public Result Unpin(WindowHandle window) => Result.Failure(Unavailable);
    public Result<bool> IsPinned(WindowHandle window) => Result.Failure<bool>(Unavailable);
    public Result<Guid> CurrentDesktop() => Result.Failure<Guid>(Unavailable);
    public IObservable<Guid> CurrentChanged => Observable.Never<Guid>();
    public IObservable<Guid> Destroyed => Observable.Never<Guid>();
}
