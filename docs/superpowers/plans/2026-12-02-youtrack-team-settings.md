# YouTrack Team Settings Implementation Plan (shared tasks, step 1)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Each person can point their Deskbar at the shared YouTrack project with their own token, see "signed in as", and map the project's Product values to workspaces, from Manage and from `deskbar.cmd team ...`. No tasks are linked yet.

**Architecture:** Core holds the settings (`AppState.Team`), the address parser, a small YouTrack REST client over an injected `HttpClient`, the probe that turns settings plus token into one status, the `team` commands, and an `ITeamConnection` port. App holds the DPAPI token file, the `TeamConnection` that re-probes when the settings or the token change, and the Manage tab.

**Tech Stack:** .NET 10, WPF, System.Text.Json, System.Reactive, CSharpFunctionalExtensions, xunit (Assert), Microsoft.Reactive.Testing.

**Spec:** `docs/superpowers/specs/2026-12-02-youtrack-shared-tasks-design.md` (step 1 of "Order of work"; sections "Setup, per person (Manage)" and "Decided").

## Global Constraints

- This repository is public: no company, product, host or person name in code, tests, docs or commit messages. Tests use `https://youtrack.example.com/`.
- The token is never written to `state.json`, a trace line, a reply of `deskbar.cmd`, or an exception message. It lives only in the DPAPI file and in memory.
- No `team token` command: a token typed on a command line lands in shell history and, through `ControlArguments.TextForTrace`, in the trace. Manage's box is the only way in.
- The shared project is one (Petre: "one youtrack project with many repos and projects behind it"); the product behind an issue is the single-value enum field named exactly `Product`; the workflow field is named exactly `State`.
- Addresses must be `https`: the token travels in every request.
- Code style is the user's (CLAUDE.md): `var`, expression bodies, readonly collections, init-only or no setters, Rx over events, `Result`/`Result<T>` for expected failures, ample comments that say why. No em dashes in comments or copy.
- Settings changes go through `WorkspaceManager` and `Persist(State with { ... })`; an unchanged value writes nothing (the pattern of `SetClaudeTaskModel`).
- Every new command is listed in `ControlUsage` (a test fails otherwise).
- Before the PR: `dotnet build Deskbar.sln -c Release -warnaserror`, and `dotnet test tests/Deskbar.Core.Tests --filter "Category!=Integration"`. Deskbar.Windows.Tests construct real windows: leave them to CI, never run them on Petre's desktop.
- The PR changes `src/`, so it carries a `## Release notes` section written for users.

## Review Focus

1. Pasting the URL from the browser's address bar (`https://host/projects/KEY`, `.../issue/KEY-12`, `.../projects/KEY/issues`, a trailing slash, a `/youtrack` sub-path) should set the address and the project, not fail.
2. A token with a stray space or line break from copying should work; an empty one should be refused, not saved.
3. YouTrack unreachable, slow, or answering HTML (a login page behind a proxy) should give one readable line, never an exception or a hang of the UI thread.
4. A Product value mapped to a workspace that is later deleted should show as unmapped, not crash Manage or the `team` reply.
5. Changing the address after a successful sign-in must drop the old status at once, so "signed in as" never shows for a host it was not checked against.

---

## File Structure

- Create `src/Deskbar.Core/Team/TeamSettings.cs`: `TeamSettings`, `TeamProduct`, field-name constants, defaults for the two states.
- Create `src/Deskbar.Core/Team/YouTrackAddress.cs`: parsing what a person pastes into a base address and maybe a project key.
- Create `src/Deskbar.Core/Team/YouTrackClient.cs`: three GET calls and their DTOs, errors as readable lines.
- Create `src/Deskbar.Core/Team/TeamProbe.cs`: `TeamStatus` and the probe.
- Create `src/Deskbar.Core/Team/ITeamConnection.cs`: the port App implements.
- Create `src/Deskbar.Core/Control/RemoteControl.Team.cs`: the `team` verbs.
- Modify `src/Deskbar.Core/Persistence/AppState.cs`: `TeamSettings? Team`.
- Modify `src/Deskbar.Core/WorkspaceManager.cs`: the setters.
- Modify `src/Deskbar.Core/Control/RemoteControl.cs`: constructor parameter and dispatch lines.
- Modify `src/Deskbar.Core/Control/ControlUsage.cs`: a "Team (YouTrack)" section.
- Create `src/Deskbar.App/Team/DpapiTeamToken.cs`, `src/Deskbar.App/Team/TeamConnection.cs`.
- Modify `src/Deskbar.App/App.xaml.cs`: build the connection, pass it to RemoteControl and Manage.
- Modify `src/Deskbar.App/ManageWindow.xaml`, create `src/Deskbar.App/ManageWindow.Team.cs`: the Team tab.
- Modify `docs/features/manage.md`, `docs/superpowers/notes/manual-test-script.md`.
- Tests: `tests/Deskbar.Core.Tests/Team/YouTrackAddressTests.cs`, `TeamSettingsTests.cs`, `YouTrackClientTests.cs`, `TeamProbeTests.cs`, `tests/Deskbar.Core.Tests/Control/RemoteControlTeamTests.cs`, `tests/Deskbar.Windows.Tests/DpapiTeamTokenTests.cs`.

---

### Task 1: Settings, address parsing and the setters

**Files:**
- Create: `src/Deskbar.Core/Team/TeamSettings.cs`, `src/Deskbar.Core/Team/YouTrackAddress.cs`
- Modify: `src/Deskbar.Core/Persistence/AppState.cs` (beside `ReposFolder`), `src/Deskbar.Core/WorkspaceManager.cs` (beside `SetClaudeTaskModel`)
- Test: `tests/Deskbar.Core.Tests/Team/YouTrackAddressTests.cs`, `tests/Deskbar.Core.Tests/Team/TeamSettingsTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record TeamProduct(string Value, Guid WorkspaceId);`
  - `public sealed record TeamSettings { string? Address; string? Project; IReadOnlyList<TeamProduct> Products = []; string? ResolvedState; string? WontDoState; }` (init-only), with `public const string ProductField = "Product"; public const string StateField = "State";` and `public Maybe<Guid> WorkspaceOf(string product)`.
  - `AppState.Team` (`TeamSettings?`, null in every older state.json).
  - `public sealed record YouTrackAddress(Uri Base, Maybe<string> Project)` with `public static Result<YouTrackAddress> Parse(string input)`.
  - `WorkspaceManager`: `Result SetTeamAddress(string input)`, `Result SetTeamProject(string key)`, `Result SetTeamProduct(string value, Maybe<Guid> workspace)`, `Result SetTeamStates(string resolved, string wontDo)`, `Result ForgetTeam()`.

- [ ] **Step 1: Write the failing address tests**

```csharp
[Theory]
[InlineData("youtrack.example.com", "https://youtrack.example.com/", null)]
[InlineData("https://youtrack.example.com", "https://youtrack.example.com/", null)]
[InlineData("https://youtrack.example.com/projects/ECOM", "https://youtrack.example.com/", "ECOM")]
[InlineData("https://youtrack.example.com/projects/ECOM/issues?q=x", "https://youtrack.example.com/", "ECOM")]
[InlineData("https://youtrack.example.com/issue/ECOM-12/some-title", "https://youtrack.example.com/", "ECOM")]
[InlineData("https://host.example.com/youtrack/projects/ECOM", "https://host.example.com/youtrack/", "ECOM")]
[InlineData("  https://youtrack.example.com/  ", "https://youtrack.example.com/", null)]
public void Parse_reads_what_a_browser_shows(string input, string expectedBase, string? expectedProject)
{
    var parsed = YouTrackAddress.Parse(input);
    Assert.True(parsed.IsSuccess);
    Assert.Equal(expectedBase, parsed.Value.Base.ToString());
    Assert.Equal(expectedProject, parsed.Value.Project.GetValueOrDefault());
}

[Theory]
[InlineData("")]
[InlineData("   ")]
[InlineData("http://youtrack.example.com")]
[InlineData("ftp://youtrack.example.com")]
[InlineData("https://")]
public void Parse_refuses_what_cannot_carry_a_token(string input) =>
    Assert.True(YouTrackAddress.Parse(input).IsFailure);
```

Also assert the `http` refusal's error contains `"https"`.

- [ ] **Step 2: Run them to see them fail**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~YouTrackAddressTests"`
Expected: FAIL, `YouTrackAddress` does not exist.

- [ ] **Step 3: Implement `YouTrackAddress.Parse` and `TeamSettings`**

A bare host gets `https://`. The base is everything before the first `/projects/` or `/issue/` segment, always ending in `/`; the project is the segment after `/projects/`, or the part of the issue id before its last `-`. Query and fragment dropped. Add `public TeamSettings? Team { get; init; }` to `AppState` with a comment naming the spec.

- [ ] **Step 4: Write the failing setter tests** (in `TeamSettingsTests`, using the existing manager rig in `Fakes.cs`)

- `SetTeamAddress("https://youtrack.example.com/projects/ECOM")` stores `Address == "https://youtrack.example.com/"` and `Project == "ECOM"`.
- A second `SetTeamAddress` with a URL naming another project does not overwrite a project already set.
- `SetTeamAddress("http://x")` fails and leaves `State.Team` unchanged.
- `SetTeamProduct("Shop", Maybe.From(ws.Id))` then `SetTeamProduct("Shop", Maybe.None)` leaves `Products` empty; mapping to a Guid not in `State.Workspaces` fails.
- `SetTeamStates("Fixed", "Fixed")` fails; `SetTeamStates("Fixed", "Won't fix")` stores both.
- Each unchanged call writes nothing (count `Persist` through the rig's store, as the `SetClaudeTaskModel` tests do).
- `ForgetTeam()` sets `Team` to null.
- `TeamSettings.WorkspaceOf("Shop")` returns None once the mapped workspace is gone from `State.Workspaces` (Review Focus 4: the caller filters by existing workspaces; add `Maybe<Guid> WorkspaceOf(string product, IReadOnlyList<Workspace> existing)` if that reads better, and use the same name in Task 6).

- [ ] **Step 5: Run them to see them fail, implement the setters, run them to see them pass**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~Team"`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add src/Deskbar.Core/Team src/Deskbar.Core/Persistence/AppState.cs src/Deskbar.Core/WorkspaceManager.cs tests/Deskbar.Core.Tests/Team
git commit -m "feat: Team settings for the shared YouTrack project"
```

### Task 2: The YouTrack client

**Files:**
- Create: `src/Deskbar.Core/Team/YouTrackClient.cs`
- Test: `tests/Deskbar.Core.Tests/Team/YouTrackClientTests.cs` (a fake `HttpMessageHandler` like `FakeRelay` in `ReportClientTests`, recording method, URL and the Authorization header)

**Interfaces:**
- Consumes: `YouTrackAddress.Base`.
- Produces:
  - `public sealed record YouTrackUser(string Login, string FullName);`
  - `public sealed record YouTrackProject(string Id, string ShortName, string Name);`
  - `public sealed record YouTrackState(string Name, bool IsResolved);`
  - `public sealed record YouTrackFields(IReadOnlyList<string> Products, IReadOnlyList<YouTrackState> States, bool HasProductField);`
  - `public sealed class YouTrackClient(HttpClient http, Uri baseAddress, string token)` with `Task<Result<YouTrackUser>> MeAsync(CancellationToken cancel = default)`, `Task<Result<IReadOnlyList<YouTrackProject>>> ProjectsAsync(CancellationToken cancel = default)`, `Task<Result<YouTrackFields>> FieldsAsync(string projectId, CancellationToken cancel = default)`.

Requests (exact):
- `GET {base}api/users/me?fields=login,fullName`
- `GET {base}api/admin/projects?fields=id,shortName,name,archived&$top=500` (archived projects dropped)
- `GET {base}api/admin/projects/{id}/customFields?fields=field(name),bundle(values(name,isResolved,archived))&$top=100` (archived values dropped; `Products` from the field named `Product`, `States` from `State`)

Every request sends `Authorization: Bearer <token>` and `Accept: application/json`; the token is trimmed once in the constructor.

Error lines (exact copy, the only text a failure carries):
- 401 or 403: `"YouTrack refused the token."`
- 404: `"There is no YouTrack at {base}."`
- other non-2xx: `"YouTrack answered {code}."`
- a body that is not the JSON expected (HTML login page included): `"YouTrack's answer did not read as YouTrack's API."`
- timeout, DNS, refused connection, any other throw: `"YouTrack did not answer."`

- [ ] **Step 1: Write the failing tests**

- `MeAsync` against `{"login":"jane","fullName":"Jane Doe","$type":"Me"}` returns `YouTrackUser("jane","Jane Doe")`, requested `https://youtrack.example.com/api/users/me?fields=login,fullName`, header `Bearer tok` from a token given as `" tok\r\n"`.
- `ProjectsAsync` drops a project with `"archived":true`.
- `FieldsAsync` returns Product values `["Shop","Dashboard"]` (an archived value dropped), States with `IsResolved` read, `HasProductField == true`; a project without a `Product` field gives `HasProductField == false` and empty `Products`.
- Each error line above, one test each: 401, 404, 500, a 200 with `<html>` body, and a handler that throws `HttpRequestException`.
- No error string contains the token (assert on the 401 case with token `"secret-token-123"`).

- [ ] **Step 2: Run, see them fail; implement; run, see them pass**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~YouTrackClientTests"`
Expected: PASS. The client never throws: every path ends in a `Result`.

- [ ] **Step 3: Commit**

```bash
git add src/Deskbar.Core/Team/YouTrackClient.cs tests/Deskbar.Core.Tests/Team/YouTrackClientTests.cs
git commit -m "feat: a YouTrack REST client for the Team settings"
```

### Task 3: The probe and the port

**Files:**
- Create: `src/Deskbar.Core/Team/TeamProbe.cs`, `src/Deskbar.Core/Team/ITeamConnection.cs`
- Test: `tests/Deskbar.Core.Tests/Team/TeamProbeTests.cs`

**Interfaces:**
- Consumes: `TeamSettings`, `YouTrackClient`, its records.
- Produces:
  - `public sealed record TeamStatus(string Line, bool Ready, Maybe<YouTrackUser> User, IReadOnlyList<YouTrackProject> Projects, Maybe<YouTrackFields> Fields, string CheckedAddress)` with `public static TeamStatus NotSetUp`.
  - `public static class TeamProbe { public static Task<TeamStatus> RunAsync(TeamSettings? settings, Maybe<string> token, HttpClient http, CancellationToken cancel = default); }`
  - `public interface ITeamConnection { TeamStatus Status { get; } IObservable<TeamStatus> Statuses { get; } bool HasToken { get; } Result SaveToken(string token); Result ForgetToken(); void Check(); }`

Lines (exact copy):
- no settings or no address: `"Not set up: enter your YouTrack address."`
- no token: `"Enter your YouTrack token."`
- a client failure: the client's line.
- signed in, no project set: `"Signed in to YouTrack as {FullName}. Pick the shared project."`
- project set but not among `Projects` (compare `ShortName` ignoring case): `"Signed in to YouTrack as {FullName}, but project {Project} is not visible to you."`
- project without a Product field: `"Signed in to YouTrack as {FullName}. Project {Project} has no Product field yet; ask its admin to add it."`
- ready: `"Signed in to YouTrack as {FullName}, project {Project}: {n} products."` (`Ready == true`)

- [ ] **Step 1: Write the failing tests**, one per line above, through the fake handler; plus: `RunAsync` makes no request at all when the address or token is missing; `CheckedAddress` equals the settings' address.

- [ ] **Step 2: Run, see them fail; implement; run, see them pass**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~TeamProbeTests"`
Expected: PASS.

- [ ] **Step 3: Commit**

```bash
git add src/Deskbar.Core/Team tests/Deskbar.Core.Tests/Team/TeamProbeTests.cs
git commit -m "feat: one status line for the Team connection"
```

### Task 4: The `team` commands

**Files:**
- Create: `src/Deskbar.Core/Control/RemoteControl.Team.cs`
- Modify: `src/Deskbar.Core/Control/RemoteControl.cs` (constructor: `ITeamConnection? team = null`, last parameter; dispatch lines beside `claude-model`), `src/Deskbar.Core/Control/ControlUsage.cs`
- Test: `tests/Deskbar.Core.Tests/Control/RemoteControlTeamTests.cs` (a fake `ITeamConnection` with a settable `Status`)

**Interfaces:**
- Consumes: the Task 1 setters, `ITeamConnection`.
- Produces: verbs `team`, `team address <url>`, `team project <key>`, `team product <value> <workspace>|none`, `team states <resolved> <wont-do>`, `team check`, `team forget`.

Replies:
- `team` succeeds with `{ address, project, products: [{ value, workspace }], resolvedState, wontDoState, token: "set"|"missing", status }`, where `workspace` is the workspace's name, or `null` when it no longer exists, and `status` is `team.Status.Line`.
- The setters reply like `claude-model`: the new `team` object on success, the error with the usage line on failure.
- `team product` resolves `<workspace>` the way `move` resolves a workspace name.
- `team check` calls `Check()` and replies `{ status: "checking" }`.
- `team forget` calls `ForgetTeam()` and `ForgetToken()`.
- With no `ITeamConnection` (older wiring), every `team` verb fails with `"Team settings are not available in this build."`

- [ ] **Step 1: Write the failing tests**: each verb's success and one failure; `team` never contains the token (fake connection whose token is `"secret-token-123"`, assert the serialized reply does not contain it); the ControlUsage completeness test passes with the new section.

- [ ] **Step 2: Run, see them fail; implement; run, see them pass**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~RemoteControlTeamTests|FullyQualifiedName~ControlUsage"`
Expected: PASS.

- [ ] **Step 3: Commit**

```bash
git add src/Deskbar.Core/Control tests/Deskbar.Core.Tests/Control/RemoteControlTeamTests.cs
git commit -m "feat: deskbar team commands for the YouTrack settings"
```

### Task 5: Token file and the live connection

**Files:**
- Create: `src/Deskbar.App/Team/DpapiTeamToken.cs`, `src/Deskbar.App/Team/TeamConnection.cs`
- Modify: `src/Deskbar.App/App.xaml.cs` (build it where the other watches are built, near the `RepoWatchPoll` construction; pass it to `RemoteControl` and `ManageWindow`; dispose at exit)
- Test: `tests/Deskbar.Windows.Tests/DpapiTeamTokenTests.cs` (DPAPI needs Windows; no window is created)

**Interfaces:**
- Consumes: `TeamProbe.RunAsync`, `ITeamConnection`, `WorkspaceManager.StateChanged`, `DeployPages.NewClient(version)` for the `HttpClient`.
- Produces: `sealed class DpapiTeamToken(string path)` with `Maybe<string> Read()`, `Result Save(string token)`, `Result Forget()`; `sealed class TeamConnection : ITeamConnection, IDisposable`, constructed with `(WorkspaceManager manager, DpapiTeamToken token, HttpClient http, IScheduler ui, Action<string> trace)`.

Behaviour:
- The file is `youtrack-token.bin` in `AppPaths.NewStateDir`, `ProtectedData.Protect` with `DataProtectionScope.CurrentUser`, as `App.PermissionHandover.cs` does. `Save` trims, refuses an empty token with `"The token is empty."`, overwrites. `Forget` deletes; a missing file is success.
- The connection re-probes on start, after `SaveToken`/`ForgetToken`/`Check()`, and when `State.Team` changes (`StateChanged` projected to `State.Team`, `DistinctUntilChanged`, throttled 500 ms). It publishes on a `BehaviorSubject<TeamStatus>` observed on `ui`; a newer probe cancels an older one (`Switch` over `Observable.FromAsync`).
- When the address changes, `Status` becomes `"Checking…"` with `Ready == false` before the probe starts (Review Focus 5).
- Trace lines (through `ClickTrace.Write`, only when the line changes): `team: <status line>`. Never the token.

- [ ] **Step 1: Write the failing token tests**: save then read gives the trimmed token; the file's bytes do not contain the token's UTF-8 bytes; empty is refused and writes no file; forget then read gives None.

- [ ] **Step 2: Run, see them fail; implement `DpapiTeamToken`; run, see them pass**

Run: `dotnet test tests/Deskbar.Windows.Tests --filter "FullyQualifiedName~DpapiTeamTokenTests"` (this class creates no window, so it is safe to run locally).
Expected: PASS.

- [ ] **Step 3: Implement `TeamConnection` and the App wiring**

- [ ] **Step 4: Build**

Run: `dotnet build Deskbar.sln -c Release -warnaserror`
Expected: 0 warnings, 0 errors.

- [ ] **Step 5: Commit**

```bash
git add src/Deskbar.App tests/Deskbar.Windows.Tests/DpapiTeamTokenTests.cs
git commit -m "feat: the Team token kept with DPAPI and a live YouTrack check"
```

### Task 6: The Team tab in Manage, docs and test steps

**Files:**
- Modify: `src/Deskbar.App/ManageWindow.xaml` (a `<TabItem Header="Team">` after "Time"), `src/Deskbar.App/ManageWindow.xaml.cs` (constructor takes `ITeamConnection`)
- Create: `src/Deskbar.App/ManageWindow.Team.cs`
- Modify: `docs/features/manage.md`, `docs/superpowers/notes/manual-test-script.md`

**Interfaces:**
- Consumes: `ITeamConnection`, the Task 1 setters, `TeamStatus.Projects` and `.Fields`.

- [ ] **Step 1: Mockup before code.** Post a text mockup of the tab on the task with `deskbar.cmd task ask` (the project's rule for visual changes) and wait for the answer. The tab holds, top to bottom: the address box; the token box (a `PasswordBox`) with Save and Forget, and "token saved" or "no token" beside them; the status line with a Check button; the project picker (from `Projects`); one row per Product value with a workspace picker ("None" first); the resolved and won't-do state pickers (resolved states only). Defaults shown when unset: resolved is the first resolved state, won't-do the first resolved state whose name starts with "Won" or "Obsolete", else none.

- [ ] **Step 2: Build the tab** as approved. Every control writes through the setters or the connection, and the tab redraws from `Statuses` (observed on the dispatcher) and `StateChanged`. The token box clears after Save and never shows the saved token. Failures go to the window's existing `Complain`.

- [ ] **Step 3: Docs.** A "Team" section in `docs/features/manage.md` (what each field is, where the token comes from: YouTrack, Profile, Account security, New token, scope YouTrack; that the token stays on this PC for this Windows user). A "Team settings (YouTrack)" block in the manual test script: T1 paste the project URL, T2 bad token, T3 good token shows "Signed in", T4 map a product, delete the workspace, see it unmapped, T5 `deskbar.cmd team` shows no token text.

- [ ] **Step 4: Build and run the Core tests**

Run: `dotnet build Deskbar.sln -c Release -warnaserror` then `dotnet test tests/Deskbar.Core.Tests --filter "Category!=Integration"`
Expected: build clean, all tests PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Deskbar.App docs
git commit -m "feat: a Team tab in Manage for the shared YouTrack project"
```
