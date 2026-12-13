using System.Text.Json.Nodes;
using Deskbar.Core.Tasks;

namespace Deskbar.Hosting.Tests;

// The disk half of trusting a folder for Claude Code (ClaudeTrustFile), which the server role calls before every hosted
// `claude --bg`. It moved from the WPF app into Deskbar.Hosting with the server role (design
// docs/superpowers/specs/2026-12-12-linux-session-host-design.md, step 2), so it runs here on Windows and on the Linux CI
// leg alike. Each test works in its own temp folder, never the real ~/.claude.json.
public sealed class ClaudeTrustFileTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("deskbar-trust-").FullName;
    string ConfigPath => Path.Combine(dir, ".claude.json");
    string Folder => Path.Combine(dir, "work", "owner", "repo");

    public void Dispose() => Directory.Delete(dir, recursive: true);

    [Fact]
    public void A_folder_is_written_trusted_and_the_rest_of_the_file_kept()
    {
        File.WriteAllText(ConfigPath, """{"numStartups": 7, "projects": {}}""");

        var result = ClaudeTrustFile.Accept(ConfigPath, Folder);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error : "");
        var text = File.ReadAllText(ConfigPath);
        Assert.True(ClaudeTrust.IsAccepted(text, Folder));
        Assert.Equal(7, JsonNode.Parse(text)!["numStartups"]!.GetValue<int>());
    }

    [Fact]
    public void A_folder_already_trusted_is_not_written_again()
    {
        File.WriteAllText(ConfigPath, "{}");
        Assert.True(ClaudeTrustFile.Accept(ConfigPath, Folder).IsSuccess);
        var written = File.GetLastWriteTimeUtc(ConfigPath);
        File.SetLastWriteTimeUtc(ConfigPath, written.AddMinutes(-5));

        Assert.True(ClaudeTrustFile.Accept(ConfigPath, Folder).IsSuccess);
        Assert.Equal(written.AddMinutes(-5), File.GetLastWriteTimeUtc(ConfigPath));
    }

    [Fact]
    public void A_missing_file_is_refused_and_not_made() =>
        Assert.True(ClaudeTrustFile.Accept(ConfigPath, Folder).IsFailure && !File.Exists(ConfigPath));

    [Fact]
    public void The_home_folder_is_refused()
    {
        File.WriteAllText(ConfigPath, "{}");

        Assert.True(ClaudeTrustFile.Accept(ConfigPath, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).IsFailure);
    }

    [Fact]
    public void Text_that_is_not_json_is_left_as_it_is()
    {
        File.WriteAllText(ConfigPath, "not json");

        Assert.True(ClaudeTrustFile.Accept(ConfigPath, Folder, attempts: 1).IsFailure);
        Assert.Equal("not json", File.ReadAllText(ConfigPath));
    }

    // The trace line after an untrusted refusal (task c39f48cc) reads the file as it is now: trusted after Accept, not once
    // another session's save dropped the entry, and not when there is no file at all.
    [Fact]
    public void IsAccepted_reads_the_file_as_it_is_now()
    {
        Assert.False(ClaudeTrustFile.IsAccepted(ConfigPath, Folder));
        File.WriteAllText(ConfigPath, "{}");
        Assert.True(ClaudeTrustFile.Accept(ConfigPath, Folder).IsSuccess);
        Assert.True(ClaudeTrustFile.IsAccepted(ConfigPath, Folder));

        File.WriteAllText(ConfigPath, """{"projects": {}}""");
        Assert.False(ClaudeTrustFile.IsAccepted(ConfigPath, Folder));
    }
}
