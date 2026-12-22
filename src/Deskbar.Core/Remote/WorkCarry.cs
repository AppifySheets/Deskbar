using System.IO;
using System.IO.Compression;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// A MOVE CARRIES THE WORK IT WOULD LEAVE BEHIND (Deskbar task 203b7362, 2026-12-14). Restart on another machine used to
// refuse a folder with uncommitted changes or unpushed commits ("Commit and push them first", SessionMove.NotPushed), so a
// move took a commit, a push and a second click, and on IT-PC094 the only blocker that day was a file whose sole change was
// its line endings. Now the move packs that work on the machine the session leaves and applies it in the folder the session
// resumes in, so moving a session is one click. Petre's calls, each kept here:
//   - line-ending-only changes are not work: every read goes through `git diff HEAD --ignore-cr-at-eol`, so a file whose
//     only change is CRLF neither blocks a move nor travels;
//   - the work goes over the paired link, never through origin: unpushed commits as a git bundle (`git bundle create ...
//     HEAD --not --remotes=origin`, so only what origin lacks) and tracked changes as a binary diff against HEAD. Nothing
//     is published, no branch needs cleaning up, and no push workflow of any repo runs;
//   - untracked files (not ignored ones) travel too, up to UntrackedBudget in all; the rest are named in the move's note
//     and stay where they were (LeftBehind);
//   - the source keeps a backup ref, refs/deskbar/carried/<name>, holding its commits and tracked changes as they were,
//     and its folder is never touched: if the apply goes wrong on the target, everything is still on the source;
//   - the apply refuses cleanly: anything that could lose the target's own work refuses before a file changes, and a diff
//     that does not apply puts the folder back as it was (git apply is all or nothing).
//
// The package is a zip: work.json (CarriedWork), commits.bundle when there are commits, changes.diff when there are tracked
// changes, and untracked/<path> per untracked file. Pure apart from git and the files it names; the App and the server do
// the moving (SessionMover, RemoteHosting).

/// <summary>
/// What a move carries from one folder: the commit the work stands on (HEAD there, the bundle's tip), the branch it was on
/// (none when detached), how many commits origin lacks, the changed tracked files, the untracked files that came, and the
/// untracked files that stayed because they would have taken the package past <see cref="WorkCarry.UntrackedBudget"/>.
/// </summary>
public sealed record CarriedWork(string Head, string? Branch, int Commits, IReadOnlyList<string> Changed, IReadOnlyList<string> Untracked,
    IReadOnlyList<string> LeftBehind)
{
    /// <summary>
    /// The work in a few words, for the thread and the resumed session: "2 commits, 3 changed files (a.cs, b.cs, c.cs) and
    /// 1 untracked file (notes.md)". Empty when there is nothing (never packed).
    /// </summary>
    public string Summary =>
        string.Join(", ", new[]
            {
                Commits > 0 ? $"{Commits} commit{(Commits == 1 ? "" : "s")} origin lacks" : "",
                Changed.Count > 0 ? $"{Changed.Count} changed file{(Changed.Count == 1 ? "" : "s")}{WorkCarry.Named(Changed)}" : "",
                Untracked.Count > 0 ? $"{Untracked.Count} untracked file{(Untracked.Count == 1 ? "" : "s")}{WorkCarry.Named(Untracked)}" : "",
            }.Where(part => part.Length > 0));

    /// <summary>The untracked files that stayed, in a sentence for the thread; empty when none did.</summary>
    public string Stayed =>
        LeftBehind.Count == 0 ? ""
        : $"{LeftBehind.Count} untracked file{(LeftBehind.Count == 1 ? "" : "s")}{WorkCarry.Named(LeftBehind)} stayed behind: together they " +
          $"would have taken the move past {WorkCarry.UntrackedBudget / (1024 * 1024)} MB.";
}

public static class WorkCarry
{
    /// <summary>How many bytes of untracked files a move carries in all. Past it, files stay behind and are named.</summary>
    public const long UntrackedBudget = 5L * 1024 * 1024;

    /// <summary>
    /// The largest package a move sends (the bundle and the diff included). The link moves it in TranscriptMirror.Budget
    /// chunks, one answered at a time; past this a move is refused with the reason rather than tying the link up for minutes.
    /// </summary>
    public const long PackageLimit = 64L * 1024 * 1024;

    /// <summary>Where the backup refs live in the source's repo: one per carried session.</summary>
    public const string BackupRefs = "refs/deskbar/carried/";

    // Above this many characters of paths, the diff is taken whole instead of path by path: Windows caps a command line at
    // 32,767 characters. A whole diff also carries line-ending-only changes, which only costs bytes: they apply cleanly.
    const int PathspecBudget = 20_000;

    // --no-renames everywhere (review): with rename detection a `git mv old new` lists only "new", and the deletion of
    // "old" never travelled, so the target kept both files.
    /// <summary>
    /// The tracked files with real changes against HEAD (`git diff HEAD --ignore-cr-at-eol --name-only -z`): staged or
    /// not, added, removed or renamed, but never a file whose only change is its line endings, nor a per-machine file
    /// (SessionMove.PerMachine). A failure carries git's reason (no HEAD yet, not a repo).
    /// </summary>
    public static async Task<Result<IReadOnlyList<string>>> Changed(IGit git, string folder) =>
        (await git.Run(folder, ["diff", "HEAD", "--no-renames", "--ignore-cr-at-eol", "--name-only", "-z", .. Literal]).ConfigureAwait(false))
        .Map(output => (IReadOnlyList<string>)Paths(output).Where(path => !SessionMove.IsPerMachine(path)).ToList());

    // THE DIFF SEES THE FILES AS THEY ARE (Deskbar task 17444da3, measured on git 2.56 on 2026-12-14). Three settings of the
    // user's or the repo's can make `git diff` hide or rewrite a real change, and each is switched off for every diff that
    // decides what is work or carries it:
    //   --no-textconv: a textconv driver diffs a file's converted text, and with --ignore-cr-at-eol a change that leaves
    //     that text alone diffs as nothing. Git for Windows' own system gitattributes send *.doc, *.docx, *.pdf, *.rtf and
    //     others through astextplain, so bolding a word in a .docx read as "no change" (and the folder as clean, which a
    //     fresh worktree's removal then trusts); in the carried patch the converted text would replace the real bytes.
    //   --no-ext-diff: an external diff tool with diff.trustExitCode can answer "no change" for a real one.
    //   --no-relative: with diff.relative=true, a diff run in a subfolder (a session's folder may be one) prints paths from
    //     that subfolder and leaves out every change outside it.
    static readonly string[] Literal = ["--no-textconv", "--no-ext-diff", "--no-relative"];

    // A fetch from origin before the work is applied; GitFetch runs it again when another fetch in the clone won the race.
    static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(60);

    // A -z list's paths: NUL between them, maybe a newline at the end (ClaudeCli reads stdout as text).
    static IEnumerable<string> Paths(string output) =>
        output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim('\r', '\n')).Where(p => p.Length > 0);

    // ---- packing, on the machine the session leaves ----

    /// <summary>
    /// Packs the work in <paramref name="folder"/> that origin lacks into <paramref name="package"/>, and writes the backup
    /// ref <see cref="BackupRefs"/><paramref name="name"/> in its repo. None, and no file, when there is nothing to carry
    /// (or the folder is in no repo). A failure carries the reason, and nothing is left behind but maybe the backup ref.
    /// </summary>
    public static async Task<Result<Maybe<CarriedWork>>> Pack(IGit git, string folder, string package, string name)
    {
        var inside = await git.Run(folder, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        if (inside.IsFailure && inside.Error.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)) return Maybe<CarriedWork>.None;
        if (inside.IsFailure) return Result.Failure<Maybe<CarriedWork>>($"git could not read {folder}: {inside.Error.Trim()}");
        // Paths are the repo's, from its top: a session's folder may be a folder inside its checkout.
        folder = Path.GetFullPath(inside.Value.Trim());
        var head = await git.Run(folder, "rev-parse", "HEAD").ConfigureAwait(false);
        if (head.IsFailure) return Result.Failure<Maybe<CarriedWork>>($"{folder} has no commit to carry work from: {head.Error.Trim()}");
        var branch = await git.Run(folder, "symbolic-ref", "--quiet", "--short", "HEAD").ConfigureAwait(false);
        var count = await git.Run(folder, "rev-list", "--count", "HEAD", "--not", "--remotes=origin").ConfigureAwait(false);
        if (count.IsFailure || !int.TryParse(count.Value.Trim(), out var commits))
            return Result.Failure<Maybe<CarriedWork>>($"git could not tell which commits of {folder} origin lacks: {(count.IsFailure ? count.Error.Trim() : count.Value.Trim())}");
        var changed = await Changed(git, folder).ConfigureAwait(false);
        if (changed.IsFailure) return Result.Failure<Maybe<CarriedWork>>($"git could not list the changes in {folder}: {changed.Error.Trim()}");
        var others = await git.Run(folder, "ls-files", "--others", "--exclude-standard", "-z").ConfigureAwait(false);
        if (others.IsFailure) return Result.Failure<Maybe<CarriedWork>>($"git could not list the untracked files in {folder}: {others.Error.Trim()}");
        var (untracked, leftBehind) = Budgeted(folder, Paths(others.Value).Where(path => !SessionMove.IsPerMachine(path)).ToList());
        if (commits == 0 && changed.Value.Count == 0 && untracked.Count == 0 && leftBehind.Count == 0) return Maybe<CarriedWork>.None;

        var work = new CarriedWork(head.Value.Trim(), branch.IsSuccess && branch.Value.Trim() is { Length: > 0 } b ? b : null, commits,
            changed.Value, untracked, leftBehind);
        var parts = package + ".parts";
        try
        {
            Directory.CreateDirectory(parts);
            var bundle = Path.Combine(parts, "commits.bundle");
            if (commits > 0
                && await git.Run(folder, "bundle", "create", bundle, "HEAD", "--not", "--remotes=origin").ConfigureAwait(false) is { IsFailure: true } bundled)
                return Result.Failure<Maybe<CarriedWork>>($"git could not bundle the commits of {folder}: {bundled.Error.Trim()}");
            var diff = Path.Combine(parts, "changes.diff");
            if (changed.Value.Count > 0)
            {
                string[] whole = ["diff", "HEAD", "--no-renames", "--binary", "--full-index", .. Literal, $"--output={diff}"];
                // Each path goes as ":(literal)<path>", quoted and spaced: thirteen characters more than the path (review).
                var arguments = changed.Value.Sum(p => p.Length + 13) > PathspecBudget ? whole : [.. whole, "--", .. changed.Value.Select(p => ":(literal)" + p)];
                if (await git.Run(folder, arguments).ConfigureAwait(false) is { IsFailure: true } diffed)
                    return Result.Failure<Maybe<CarriedWork>>($"git could not write the changes in {folder}: {diffed.Error.Trim()}");
            }
            // The backup: HEAD plus the tracked changes as a stash-like commit (`git stash create` touches nothing, and
            // prints nothing when there are no tracked changes, when HEAD itself is the backup).
            var stash = await git.Run(folder, "stash", "create", $"deskbar: carried {name}").ConfigureAwait(false);
            var backup = stash.IsSuccess && stash.Value.Trim() is { Length: > 0 } sha ? sha : work.Head;
            if (await git.Run(folder, "update-ref", BackupRefs + name, backup).ConfigureAwait(false) is { IsFailure: true } kept)
                return Result.Failure<Maybe<CarriedWork>>($"git could not keep a backup of the work in {folder}: {kept.Error.Trim()}");

            if (File.Exists(package)) File.Delete(package);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(package))!);
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            {
                zip.CreateEntry("work.json").Open().Using(stream => JsonSerializer.Serialize(stream, work));
                if (File.Exists(bundle)) zip.CreateEntryFromFile(bundle, "commits.bundle", CompressionLevel.NoCompression);
                if (File.Exists(diff)) zip.CreateEntryFromFile(diff, "changes.diff");
                untracked.ToList().ForEach(path => zip.CreateEntryFromFile(Path.Combine(folder, path), "untracked/" + path.Replace('\\', '/')));
            }
            var size = new FileInfo(package).Length;
            if (size > PackageLimit)
            {
                File.Delete(package);
                return Result.Failure<Maybe<CarriedWork>>($"the work in {folder} comes to {size / (1024 * 1024)} MB, more than a move carries " +
                    $"({PackageLimit / (1024 * 1024)} MB). Commit and push it, then restart.");
            }
            return Maybe.From(work);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Result.Failure<Maybe<CarriedWork>>($"the work in {folder} could not be packed: {e.Message}");
        }
        finally
        {
            Delete(parts);
        }
    }

    // The untracked files that fit the budget, in git's order, and the ones that do not (or are gone, or unreadable).
    static (IReadOnlyList<string> Carried, IReadOnlyList<string> Left) Budgeted(string folder, IReadOnlyList<string> paths)
    {
        var sizes = paths.Select(path => (Path: path, Size: SizeOf(Path.Combine(folder, path)))).ToList();
        var carried = sizes
            .Where(f => f.Size.HasValue)
            .Aggregate((Total: 0L, Taken: System.Collections.Immutable.ImmutableList<string>.Empty), (sum, f) =>
                sum.Total + f.Size.Value <= UntrackedBudget ? (sum.Total + f.Size.Value, sum.Taken.Add(f.Path)) : sum)
            .Taken;
        return (carried, paths.Except(carried).ToList());
    }

    static Maybe<long> SizeOf(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : Maybe<long>.None;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<long>.None;
        }
    }

    // ---- applying, in the folder the session resumes in ----

    /// <summary>
    /// The work in <paramref name="package"/> applied in <paramref name="folder"/>: its commits fetched from the bundle and
    /// HEAD brought to them, its tracked changes applied, its untracked files written. Refused, with the folder as it was,
    /// when that could lose anything of the folder's own: changes of its own (unless they are exactly a backup this repo
    /// keeps from carrying work out, <see cref="BackupRefs"/>), commits that neither origin nor the carried work has, an
    /// untracked file of the same name with other content, or a diff that does not apply.
    /// </summary>
    public static async Task<Result<CarriedWork>> Apply(IGit git, string folder, string package)
    {
        var parts = package + ".parts";
        try
        {
            Delete(parts);
            ZipFile.ExtractToDirectory(package, parts);
            var work = JsonSerializer.Deserialize<CarriedWork>(File.ReadAllText(Path.Combine(parts, "work.json")));
            if (work is null || work.Head.Length == 0) return Result.Failure<CarriedWork>("the carried work's description is missing");
            if (work.Untracked.Any(path => SafePath(path).IsFailure)) return Result.Failure<CarriedWork>("the carried work names a file outside its folder");
            return await ApplyParts(git, folder, parts, work).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return Result.Failure<CarriedWork>($"the carried work could not be read: {e.Message}");
        }
        finally
        {
            Delete(parts);
        }
    }

    static async Task<Result<CarriedWork>> ApplyParts(IGit git, string folder, string parts, CarriedWork work)
    {
        var top = await git.Run(folder, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        if (top.IsFailure) return Result.Failure<CarriedWork>($"{folder} is not a git checkout: {top.Error.Trim()}");
        folder = Path.GetFullPath(top.Value.Trim());
        var original = await git.Run(folder, "rev-parse", "HEAD").ConfigureAwait(false);
        if (original.IsFailure) return Result.Failure<CarriedWork>($"{folder} is not a git checkout with a commit: {original.Error.Trim()}");
        var was = original.Value.Trim();
        var onBranch = await git.Run(folder, "symbolic-ref", "--quiet", "--short", "HEAD").ConfigureAwait(false);
        var branchHere = onBranch.IsSuccess && onBranch.Value.Trim() is { Length: > 0 } here ? here : null;

        // 1. The folder's own changes: none, or exactly the work an earlier move carried OUT of this folder (its backup ref
        //    holds them, so they can go). Anything else is the folder's own, and the apply would mix the two.
        var own = await Changed(git, folder).ConfigureAwait(false);
        if (own.IsFailure) return Result.Failure<CarriedWork>($"git could not list the changes in {folder}: {own.Error.Trim()}");
        var leftover = Maybe<string>.None;
        if (own.Value.Count > 0)
        {
            leftover = await CarriedOutBefore(git, folder).ConfigureAwait(false);
            if (leftover.HasNoValue)
                return Result.Failure<CarriedWork>($"{folder} has uncommitted changes of its own{Named(own.Value)}, so the carried work was not mixed into them");
        }

        // 2. Untracked files: one that is there already must be the same bytes, or it would be overwritten.
        var clash = work.Untracked.FirstOrDefault(path =>
            File.Exists(Path.Combine(folder, path)) && !File.ReadAllBytes(Path.Combine(folder, path)).AsSpan()
                .SequenceEqual(File.ReadAllBytes(Path.Combine(parts, "untracked", path))));
        if (clash is not null) return Result.Failure<CarriedWork>($"{folder} already has an untracked {clash} with other content");

        // 3. The commits: from the bundle (its prerequisites are on origin, so origin is fetched first when one is missing),
        //    or, with none to carry, the commit HEAD stood on there, which is on origin.
        var bundle = Path.Combine(parts, "commits.bundle");
        if (File.Exists(bundle))
        {
            if ((await git.Run(folder, "bundle", "verify", bundle).ConfigureAwait(false)).IsFailure)
                await git.Fetch(folder, FetchTimeout, ["origin"]).ConfigureAwait(false);
            if (await git.Run(folder, "fetch", "--no-tags", bundle, "HEAD").ConfigureAwait(false) is { IsFailure: true } fetched)
                return Result.Failure<CarriedWork>($"the carried commits could not be fetched into {folder}: {fetched.Error.Trim()}");
        }
        else if ((await git.Run(folder, "cat-file", "-e", work.Head + "^{commit}").ConfigureAwait(false)).IsFailure)
            await git.Fetch(folder, FetchTimeout, ["origin"]).ConfigureAwait(false);
        if ((await git.Run(folder, "cat-file", "-e", work.Head + "^{commit}").ConfigureAwait(false)).IsFailure)
            return Result.Failure<CarriedWork>($"{folder} does not have the commit {Short(work.Head)} the work stands on, even after a fetch from origin");

        // 4. Moving HEAD must not lose a commit of the folder's own: everything it has must be on origin or in the work.
        //    A detached HEAD loses nothing a local branch still holds, so those count as kept too (review: a worktree made at a
        //    main checkout's HEAD would otherwise refuse over the person's own unpushed commits on main).
        if (was != work.Head)
        {
            string[] kept = branchHere is null ? [work.Head, "--remotes=origin", "--branches"] : [work.Head, "--remotes=origin"];
            var lost = await git.Run(folder, ["rev-list", "--count", was, "--not", .. kept]).ConfigureAwait(false);
            if (lost.IsFailure || !int.TryParse(lost.Value.Trim(), out var n))
                return Result.Failure<CarriedWork>($"git could not tell whether {folder} holds commits of its own: {(lost.IsFailure ? lost.Error.Trim() : lost.Value.Trim())}");
            if (n > 0)
                return Result.Failure<CarriedWork>($"{folder} has {n} commit{(n == 1 ? "" : "s")} that neither origin nor the carried work has, so HEAD was not moved");
        }

        // 4b. Files the folder does not track but the work adds (its commits, or its changes): reset --hard and checkout
        //     would overwrite them without a word (review). One with the very content the work's commit holds is no loss.
        var addedByCommits = was == work.Head ? Result.Success("")
            : await git.Run(folder, "diff", "--name-only", "--no-renames", "--diff-filter=A", "-z", was, work.Head).ConfigureAwait(false);
        if (addedByCommits.IsFailure) return Result.Failure<CarriedWork>($"git could not list what the carried commits add: {addedByCommits.Error.Trim()}");
        var inTheWay = await InTheWay(git, folder, work, Paths(addedByCommits.Value).Concat(work.Changed).Distinct().ToList()).ConfigureAwait(false);
        if (inTheWay.HasValue) return Result.Failure<CarriedWork>($"{folder} has a file of its own the carried work would overwrite: {inTheWay.Value}");

        // 5. HEAD to the work. On the work's own branch, or detached, or with the work on no branch: the branch (or HEAD)
        //    moves. On another branch (the folder here is on the branch the session started on, and it made its own on the
        //    other machine): HEAD is detached at the work, then takes the work's branch when no branch of that name exists
        //    here yet; otherwise it stays detached, and the resume message says so.
        var sameBranch = branchHere is null || work.Branch is null || branchHere == work.Branch;
        // --hard, never --keep: step 1 left no changes but a carried-out backup or line endings (a checkout whose files
        // differ from the index only by CRLF, as IT-PC094's did on 2026-12-14), and step 4 found every commit kept, so
        // nothing of the folder's own is lost; --keep would refuse those very line-ending differences.
        var moved = sameBranch
            ? await git.Run(folder, "reset", "--hard", work.Head).ConfigureAwait(false)
            : await git.Run(folder, "switch", "--detach", "--discard-changes", work.Head).ConfigureAwait(false);
        if (moved.IsFailure) return Result.Failure<CarriedWork>($"HEAD in {folder} could not be moved to the carried work: {moved.Error.Trim()}");
        // Detached now (it was, or step 5 detached it) with the work on a branch no branch here is named after: HEAD takes
        // that name, so the session finds its branch as it left it. A name taken here keeps HEAD detached.
        var created = (branchHere is null || !sameBranch) && work.Branch is { } name
            && (await git.Run(folder, "rev-parse", "--verify", "--quiet", "refs/heads/" + name).ConfigureAwait(false)).IsFailure
            && (await git.Run(folder, "switch", "-c", name).ConfigureAwait(false)).IsSuccess;

        // 6. The tracked changes, all or nothing (git apply without --reject); if they do not apply, the folder goes back.
        //    Applied to the INDEX, whose blobs are line-ending-normalised as the diff is, then written out by git's own
        //    checkout, which gives each file the line endings this checkout uses: applied straight to the files, an LF diff
        //    fails on a checkout that writes CRLF. Files the diff deletes go from the folder too; then the index is put back
        //    to HEAD with new files marked intent-to-add, so the session finds its changes unstaged as git diff shows them.
        var diff = Path.Combine(parts, "changes.diff");
        if (File.Exists(diff) && await Changes(git, folder, diff).ConfigureAwait(false) is { IsFailure: true } applied)
        {
            await Back(git, folder, was, branchHere, leftover).ConfigureAwait(false);
            if (created) await git.Run(folder, "branch", "-D", work.Branch!).ConfigureAwait(false);
            return Result.Failure<CarriedWork>($"the carried changes did not apply in {folder}, which was put back as it was: {applied.Error.Trim()}");
        }

        // 7. The untracked files; a copy that fails puts the folder back too.
        try
        {
            work.Untracked.ToList().ForEach(path =>
            {
                var target = Path.Combine(folder, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(parts, "untracked", path), target, overwrite: true);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Back(git, folder, was, branchHere, leftover).ConfigureAwait(false);
            if (created) await git.Run(folder, "branch", "-D", work.Branch!).ConfigureAwait(false);
            return Result.Failure<CarriedWork>($"the carried untracked files could not be written in {folder}, which was put back as it was: {e.Message}");
        }

        // 8. A backup ref of what came in (review): if the session never runs here (its start fails after this), the folder
        //    holds carried-in changes, and this ref lets a later move into it recognise them as a copy of work kept
        //    elsewhere (CarriedOutBefore) instead of refusing them as the folder's own for good.
        var came = await git.Run(folder, "stash", "create", "deskbar: carried in").ConfigureAwait(false);
        if (came.IsSuccess && came.Value.Trim() is { Length: > 0 } sha)
            await git.Run(folder, "update-ref", BackupRefs + "in-" + Guid.NewGuid().ToString("N")[..12], sha).ConfigureAwait(false);
        return work;
    }

    // The first of `paths` that is in the folder but not tracked at HEAD and whose content is not what the work's commit
    // holds for it (`git hash-object` against `<head>:<path>`): reset --hard or the diff would overwrite it. None when
    // nothing is in the way.
    static async Task<Maybe<string>> InTheWay(IGit git, string folder, CarriedWork work, IReadOnlyList<string> paths)
    {
        foreach (var path in paths.Where(p => File.Exists(Path.Combine(folder, p))))
        {
            if ((await git.Run(folder, "ls-files", "--error-unmatch", "--", ":(literal)" + path).ConfigureAwait(false)).IsSuccess) continue;
            var mine = await git.Run(folder, "hash-object", "--", path).ConfigureAwait(false);
            var theirs = await git.Run(folder, "rev-parse", "--verify", "--quiet", $"{work.Head}:{path}").ConfigureAwait(false);
            if (mine.IsFailure || theirs.IsFailure || mine.Value.Trim() != theirs.Value.Trim()) return path;
        }
        return Maybe<string>.None;
    }

    static async Task<Result> Changes(IGit git, string folder, string diff)
    {
        var applied = await git.Run(folder, "apply", "--cached", "--binary", "--whitespace=nowarn", diff).ConfigureAwait(false);
        if (applied.IsFailure) return Result.Failure(applied.Error.Trim());
        var deleted = await git.Run(folder, "diff", "--cached", "--no-renames", "--name-only", "--diff-filter=D", "-z", "HEAD").ConfigureAwait(false);
        if (deleted.IsSuccess)
            Paths(deleted.Value).Select(path => Path.Combine(folder, path)).Where(File.Exists).ToList().ForEach(File.Delete);
        var written = await git.Run(folder, "checkout", "--", ".").ConfigureAwait(false);
        if (written.IsFailure) return Result.Failure(written.Error.Trim());
        var unstaged = await git.Run(folder, "reset", "-q", "-N").ConfigureAwait(false);
        return unstaged.IsFailure ? Result.Failure(unstaged.Error.Trim()) : Result.Success();
    }

    // The folder back where it was before step 5: its branch (or detached HEAD) at its old commit, and the changes it had,
    // which were a carried-out backup (step 1) and are put back from it.
    static async Task Back(IGit git, string folder, string was, string? branch, Maybe<string> leftover)
    {
        await git.Run(folder, "reset", "--hard").ConfigureAwait(false);
        if (branch is not null) await git.Run(folder, "switch", "--discard-changes", branch).ConfigureAwait(false);
        else await git.Run(folder, "switch", "--detach", "--discard-changes", was).ConfigureAwait(false);
        await git.Run(folder, "reset", "--hard", was).ConfigureAwait(false);
        if (leftover.TryGetValue(out var backup)) await git.Run(folder, "stash", "apply", backup).ConfigureAwait(false);
    }

    // The backup ref whose tracked state is exactly the folder's now (HEAD and its changes), when there is one: the folder
    // still holds work a move carried out of it. Compared by tree, which `git stash create` builds the same way both times.
    static async Task<Maybe<string>> CarriedOutBefore(IGit git, string folder)
    {
        var now = await git.Run(folder, "stash", "create").ConfigureAwait(false);
        if (now.IsFailure || now.Value.Trim() is not { Length: > 0 } stash) return Maybe<string>.None;
        var tree = await git.Run(folder, "rev-parse", stash + "^{tree}").ConfigureAwait(false);
        var head = await git.Run(folder, "rev-parse", "HEAD").ConfigureAwait(false);
        var backups = await git.Run(folder, "for-each-ref", "--format=%(objectname)", BackupRefs).ConfigureAwait(false);
        if (tree.IsFailure || head.IsFailure || backups.IsFailure) return Maybe<string>.None;
        foreach (var backup in backups.Value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (await git.Run(folder, "rev-parse", backup + "^{tree}", backup + "^").ConfigureAwait(false) is { IsSuccess: true } read
                && read.Value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is [var t, var parent]
                && t == tree.Value.Trim() && parent == head.Value.Trim())
                return backup;
        return Maybe<string>.None;
    }

    // A carried untracked path stays inside the folder: relative, no "..", no drive.
    static Result<string> SafePath(string path) =>
        path.Length > 0 && !Path.IsPathRooted(path) && !path.Contains(':')
        && !path.Split('/', '\\').Any(part => part is ".." or "")
            ? path
            : Result.Failure<string>($"{path} is not a plain path");

    /// <summary>A few names and how many more, in brackets after a count (" (a.cs, b.cs and 4 more)"); empty for none.</summary>
    public static string Named(IReadOnlyList<string> paths) =>
        paths.Count == 0 ? ""
        : paths.Count <= 5 ? $" ({string.Join(", ", paths)})"
        : $" ({string.Join(", ", paths.Take(5))} and {paths.Count - 5} more)";

    static string Short(string sha) => sha[..Math.Min(8, sha.Length)];

    static void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A temporary folder that cannot go now is left to the temp cleanup; it holds nothing anyone needs.
        }
    }

    // A stream written by one action and closed.
    static void Using(this Stream stream, Action<Stream> write)
    {
        using (stream) write(stream);
    }
}
