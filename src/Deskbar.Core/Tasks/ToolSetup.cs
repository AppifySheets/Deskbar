namespace Deskbar.Core.Tasks;

// INSTALLING WHAT DESKBAR'S CLAUDE SESSIONS NEED (Deskbar task eb28fb28, "install all the tools needed by deskbar
// automatically - gh cli, etc. under user permissions, not admin").
//
// Three programs, and each one has a part that stops without it:
//   * Git: every session's own work (worktrees, commits), and Claude Code on Windows runs its shell through Git's bash.
//   * GitHub CLI (gh): the pull request, run and issue watches ask GitHub through it (GitHubCli in Deskbar.Windows), and
//     the sessions open their pull requests with it.
//   * Claude Code: the sessions themselves (ClaudeStart's install window, task 3641561d, did this one alone before).
//
// When they are installed is Petre's pick (A, 2026-12-03): the first time a Claude feature is used, never silently at
// Deskbar's start. Deskbar is public and most people who install it never start a session, so a background install would
// put Git and gh on machines that never asked for them; and gh and Claude Code both need a sign-in only the person can
// finish, so a silent install would leave them half done anyway. Settings also lists the three, found or missing, with one
// button that installs what is missing (ManageWindow.Tools.cs).
//
// EVERYTHING HERE INSTALLS FOR THE WINDOWS ACCOUNT ONLY, never needing an administrator:
//   * Git: Git for Windows' own installer, from its latest GitHub release. It is built with Inno Setup's
//     PrivilegesRequired=none (read from git-for-windows/build-extra's installer/install.iss on 2026-12-03), so run
//     without elevation it installs per user: registry under HKCU, its folder wherever /DIR says. /DIR names
//     %LOCALAPPDATA%\Programs\Git, because its default is %ProgramFiles%, which an unelevated process cannot write.
//   * gh: the official zip from cli/cli's latest release, unpacked into %LOCALAPPDATA%\Programs\GitHub CLI. Its MSI is
//     per machine and would ask for an administrator. The zip holds LICENSE and bin\gh.exe (measured on 2.106.0), so the
//     folder that goes on the PATH is bin.
//   * Claude Code: its own official installer, as before (ClaudeStart.InstallerUrl), into %USERPROFILE%\.local\bin.
//
// The script runs in the same window as ClaudeStart's install (Windows PowerShell on -EncodedCommand, -NoExit), so the
// reasons for that shape hold here too; read them there. What is added:
//   * Releases are found through GitHub's REST API (releases/latest, the asset whose name matches), so no version is ever
//     written into Deskbar and the newest release is what installs. 60 anonymous calls an hour is far more than one setup
//     needs (two).
//   * $ProgressPreference = 'SilentlyContinue': Windows PowerShell's Invoke-WebRequest draws its progress bar for every
//     chunk and is many times slower with it, which matters for Git's 60 MB.
//   * TLS 1.2 is switched on for the process, since Windows PowerShell 5.1 on an older Windows can still default to TLS 1.0,
//     which GitHub refuses.
//   * Each tool's folder goes on the user's PATH in the registry, kept as REG_EXPAND_SZ and read without expanding it.
//     [Environment]::SetEnvironmentVariable(..., 'User') would rewrite every %USERPROFILE%-style entry already there as
//     an expanded path and store the whole value as REG_SZ, so the value is written through the registry key instead.
//     Writing it that way announces nothing, so one variable is then set and removed through SetEnvironmentVariable,
//     which broadcasts WM_SETTINGCHANGE: Explorer re-reads the environment and programs started from it see the new PATH.
//     The folder is also put at the front of this window's own PATH, so the next step (gh's sign-in, claude) finds it.
//   * gh's sign-in (gh auth login --web) runs right after gh installs, in the window, because a gh that is not signed in
//     answers every watch with an error. It runs only when gh was installed here: a gh that was already present is the
//     person's own, signed in or not on purpose.
//   * One tool failing does not stop the others: each step has its own try, and says in red what went wrong.
//
// Order: Git, then gh, then Claude Code, because Claude Code's first run (the sign-in, the task's session) needs Git.
public enum SetupTool
{
    Git,
    GitHubCli,
    ClaudeCode,
}

public static class ToolSetup
{
    /// <summary>Every tool Deskbar's sessions need, in the order the setup installs them.</summary>
    public static readonly IReadOnlyList<SetupTool> All = [SetupTool.Git, SetupTool.GitHubCli, SetupTool.ClaudeCode];

    /// <summary>The tool's name as the person reads it.</summary>
    public static string Name(SetupTool tool) => tool switch
    {
        SetupTool.Git => "Git",
        SetupTool.GitHubCli => "GitHub CLI",
        SetupTool.ClaudeCode => "Claude Code",
        _ => tool.ToString(),
    };

    /// <summary>What the tool is for, in a few words, for Settings' list and the setup question.</summary>
    public static string Purpose(SetupTool tool) => tool switch
    {
        SetupTool.Git => "sessions' own work, and Claude Code's shell",
        SetupTool.GitHubCli => "pull requests, and Deskbar's watch on them",
        SetupTool.ClaudeCode => "the sessions themselves",
        _ => "",
    };

    /// <summary>Names joined as English does: "Git", "Git and GitHub CLI", "Git, GitHub CLI and Claude Code".</summary>
    public static string Names(IReadOnlyList<SetupTool> tools) =>
        Ordered(tools).Select(Name).ToList() switch
        {
            [] => "",
            [var one] => one,
            var many => string.Join(", ", many.Take(many.Count - 1)) + " and " + many[^1],
        };

    /// <summary>
    /// The PowerShell the setup window runs: installs <paramref name="missing"/> (in the order of <see cref="All"/>; the
    /// others are left alone), signs in to GitHub when gh was installed, then runs claude in the window's folder.
    /// <paramref name="claude"/> is the claude.exe Deskbar found, or none when Claude Code is among the missing, and the
    /// installed one is run instead. <paramref name="firstMessage"/> makes that claude the task's own session
    /// (ClaudeStart.TerminalJoin). With Claude Code already present and no message, claude is not run at all: the setup
    /// from Settings only installs.
    /// </summary>
    // A message and a path go inside single-quoted PowerShell strings, which end at a quote: an ASCII quote is doubled,
    // PowerShell's own escape there. The typographic quotes PowerShell also ends such a string at are not escaped, so the
    // message is TerminalJoin's fixed text, never free text (as ClaudeStart.InstallScriptFor says).
    public static string Script(IReadOnlyList<SetupTool> missing, string? claude = null, string? firstMessage = null)
    {
        var tools = Ordered(missing);
        var installsClaude = tools.Contains(SetupTool.ClaudeCode);
        var runsClaude = installsClaude || claude is not null && !string.IsNullOrWhiteSpace(firstMessage);
        var fromGitHub = tools.Contains(SetupTool.Git) || tools.Contains(SetupTool.GitHubCli);
        return string.Join("\n", new[]
            {
                Preamble(tools),
                fromGitHub ? GitHubHelpers : [],
                tools.Contains(SetupTool.Git) ? GitBlock : [],
                tools.Contains(SetupTool.GitHubCli) ? GitHubCliBlock : [],
                installsClaude ? ClaudeInstallBlock : [],
                runsClaude ? ClaudeRunBlock(installsClaude ? null : claude, firstMessage) : Finished,
            }
            .SelectMany(lines => lines));
    }

    static IReadOnlyList<SetupTool> Ordered(IReadOnlyList<SetupTool> tools) => All.Where(tools.Contains).ToList();

    static string Quoted(string text) => $"'{text.Replace("'", "''")}'";

    static IReadOnlyList<string> Preamble(IReadOnlyList<SetupTool> tools) =>
    [
        "$ErrorActionPreference = 'Stop'",
        "$ProgressPreference = 'SilentlyContinue'",
        "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12",
        $"Write-Host {Quoted($"Deskbar is installing {Names(tools)} for your Windows account only. No administrator rights are needed.")} -ForegroundColor Cyan",
    ];

    // Get-DeskbarDownload: the latest release's asset whose name matches, saved in %TEMP%; its path. Add-DeskbarUserPath:
    // the folder on the user's PATH (see the header for why through the registry) and on this window's.
    static readonly IReadOnlyList<string> GitHubHelpers =
    [
        "$arm = $env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64'",
        "function Get-DeskbarDownload([string]$repo, [string]$pattern) {",
        "  $release = Invoke-RestMethod -Uri \"https://api.github.com/repos/$repo/releases/latest\" -UseBasicParsing",
        "  $asset = $release.assets | Where-Object { $_.name -match $pattern } | Select-Object -First 1",
        "  if (-not $asset) { throw \"The latest release of $repo has no download matching $pattern\" }",
        // A name of its own per download, so two setup windows open at once (Settings' button clicked twice) never write
        // or run the same file (review). The asset's own name stays at the end: Expand-Archive wants .zip.
        "  $file = Join-Path $env:TEMP ('deskbar-' + [guid]::NewGuid().ToString('N') + '-' + $asset.name)",
        "  Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $file -UseBasicParsing",
        "  $file",
        "}",
        "function Add-DeskbarUserPath([string]$folder) {",
        "  $env:Path = \"$folder;$env:Path\"",
        "  $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')",
        "  try {",
        "    $path = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)",
        "    if (($path -split ';') -notcontains $folder) {",
        "      $key.SetValue('Path', (@($path.TrimEnd(';'), $folder) | Where-Object { $_ }) -join ';', [Microsoft.Win32.RegistryValueKind]::ExpandString)",
        "      [Environment]::SetEnvironmentVariable('DESKBAR_PATH_CHANGED', '1', 'User')",
        "      [Environment]::SetEnvironmentVariable('DESKBAR_PATH_CHANGED', $null, 'User')",
        "    }",
        "  } finally {",
        "    $key.Close()",
        "  }",
        "}",
    ];

    /// <summary>Where Git for Windows is installed, under %LOCALAPPDATA% (see the header).</summary>
    public const string GitFolder = @"Programs\Git";

    /// <summary>Where gh's zip is unpacked, under %LOCALAPPDATA%; gh.exe is in its bin folder.</summary>
    public const string GitHubCliFolder = @"Programs\GitHub CLI";

    static readonly IReadOnlyList<string> GitBlock =
    [
        "Write-Host 'Installing Git for Windows from github.com/git-for-windows/git' -ForegroundColor Cyan",
        "$file = $null",
        "try {",
        "  $file = Get-DeskbarDownload 'git-for-windows/git' $(if ($arm) { '^Git-[0-9.]+-arm64\\.exe$' } else { '^Git-[0-9.]+-64-bit\\.exe$' })",
        $"  $dir = Join-Path $env:LOCALAPPDATA {Quoted(GitFolder)}",
        "  Start-Process -FilePath $file -ArgumentList '/VERYSILENT', '/NORESTART', '/NOCANCEL', '/SP-', '/SUPPRESSMSGBOXES', ('/DIR=\"{0}\"' -f $dir) -Wait",
        "  if (Test-Path (Join-Path $dir 'cmd\\git.exe')) {",
        "    Add-DeskbarUserPath (Join-Path $dir 'cmd')",
        "    Write-Host 'Git is installed.' -ForegroundColor Green",
        "  } else {",
        "    Write-Host 'Git was not installed: its installer finished without putting git.exe in place.' -ForegroundColor Red",
        "  }",
        "} catch {",
        "  Write-Host \"Git was not installed: $_\" -ForegroundColor Red",
        "} finally {",
        "  if ($file) { Remove-Item $file -ErrorAction SilentlyContinue }",
        "}",
    ];

    // gh's sign-in is a native program reading the keyboard; 'Continue' around it, so nothing it writes to stderr is
    // turned into an error by the 'Stop' above.
    static readonly IReadOnlyList<string> GitHubCliBlock =
    [
        "Write-Host 'Installing GitHub CLI from github.com/cli/cli' -ForegroundColor Cyan",
        "$file = $null",
        "try {",
        "  $file = Get-DeskbarDownload 'cli/cli' $(if ($arm) { '^gh_[0-9.]+_windows_arm64\\.zip$' } else { '^gh_[0-9.]+_windows_amd64\\.zip$' })",
        $"  $dir = Join-Path $env:LOCALAPPDATA {Quoted(GitHubCliFolder)}",
        "  Expand-Archive -LiteralPath $file -DestinationPath $dir -Force",
        "  $gh = Join-Path $dir 'bin\\gh.exe'",
        "  if (Test-Path $gh) {",
        "    Add-DeskbarUserPath (Join-Path $dir 'bin')",
        "    Write-Host 'GitHub CLI is installed. Sign in to GitHub below; Deskbar uses it to follow your pull requests.' -ForegroundColor Green",
        "    $ErrorActionPreference = 'Continue'",
        "    & $gh auth login --hostname github.com --git-protocol https --web",
        "    $ErrorActionPreference = 'Stop'",
        "  } else {",
        "    Write-Host 'GitHub CLI was not installed: its download had no bin\\gh.exe.' -ForegroundColor Red",
        "  }",
        "} catch {",
        "  Write-Host \"GitHub CLI was not installed: $_\" -ForegroundColor Red",
        "} finally {",
        "  $ErrorActionPreference = 'Stop'",
        "  if ($file) { Remove-Item $file -ErrorAction SilentlyContinue }",
        "}",
    ];

    static readonly IReadOnlyList<string> ClaudeInstallBlock =
    [
        $"Write-Host 'Installing Claude Code with its official installer, {ClaudeStart.InstallerUrl}' -ForegroundColor Cyan",
        "$installer = Join-Path $env:TEMP 'deskbar-claude-install.ps1'",
        "try {",
        $"  Invoke-RestMethod -Uri '{ClaudeStart.InstallerUrl}' -OutFile $installer",
        "  & $installer",
        "} catch {",
        "  Write-Host $_ -ForegroundColor Red",
        "} finally {",
        "  Remove-Item $installer -ErrorAction SilentlyContinue",
        "}",
    ];

    // The claude the window runs: the one just installed (claude none), or the one Deskbar found. Kept as it was for the
    // Claude-only install (ClaudeStart.InstallScriptFor): its tests and the words people already saw.
    static IReadOnlyList<string> ClaudeRunBlock(string? claude, string? firstMessage)
    {
        var join = !string.IsNullOrWhiteSpace(firstMessage);
        var ready = claude is null ? "Claude Code is installed. Sign in and trust this folder below" : "Claude starts below. Trust this folder if it asks";
        return
        [
            claude is null ? @"$claude = Join-Path $env:USERPROFILE '.local\bin\claude.exe'" : $"$claude = {Quoted(claude)}",
            "if (Test-Path $claude) {",
            // Without a task (Settings' button) this window is only for the sign-in: the home folder needs no trust.
            join
                ? $"  Write-Host '{ready}, and Claude then starts on your Deskbar task in this window.' -ForegroundColor Green"
                : "  Write-Host 'Claude Code is installed. Sign in below, then close this window. If Claude asks whether to trust this folder, you can say no.' -ForegroundColor Green",
            join ? $"  & $claude {Quoted(firstMessage!)}" : "  & $claude",
            "} else {",
            "  Write-Host 'Claude Code was not installed. What the installer said is above.' -ForegroundColor Red",
            "}",
        ];
    }

    static readonly IReadOnlyList<string> Finished =
    [
        "Write-Host 'Done. Anything that failed is in red above; Settings in Deskbar shows what is still missing.' -ForegroundColor Cyan",
    ];
}
