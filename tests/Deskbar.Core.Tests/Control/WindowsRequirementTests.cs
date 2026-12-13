using Deskbar.Core.Control;

namespace Deskbar.Core.Tests.Control;

// Windows 11 and Server 2022 get the whole app; Windows 10 from version 2004 starts in compatibility mode, without
// the desktop API (task 86c23055: a Windows 10 PC as a server for Claude sessions); anything older is refused with a
// message. App.OnStartup asks WindowsRequirement before anything else.
public class WindowsRequirementTests
{
    [Theory]
    [InlineData(10, 0, 20348)] // Server 2022: Petre runs Deskbar on one, and the interop library has a 20348 provider
    [InlineData(10, 0, 22000)] // the first Windows 11 release, 21H2
    [InlineData(10, 0, 22631)] // 23H2
    [InlineData(10, 0, 26200)] // 25H2, Petre's machine
    [InlineData(11, 0, 0)]     // a Windows that bumps the major version is newer, not older
    public void Windows_11_Server_2022_and_later_get_the_whole_app(int major, int minor, int build) =>
        Assert.Equal(WindowsRequirement.Support.Full, WindowsRequirement.Check(new Version(major, minor, build)).Value);

    [Theory]
    [InlineData(10, 0, 19041)] // Windows 10 2004, the platform the projects target
    [InlineData(10, 0, 19045)] // Windows 10 22H2, the last Windows 10
    [InlineData(10, 0, 20347)] // just under Server 2022's build
    public void Windows_10_starts_without_desktops(int major, int minor, int build) =>
        Assert.Equal(WindowsRequirement.Support.WithoutDesktops, WindowsRequirement.Check(new Version(major, minor, build)).Value);

    [Theory]
    [InlineData(10, 0, 19040)] // just under Windows 10 2004
    [InlineData(10, 0, 17763)] // Windows 10 1809 / Server 2019
    [InlineData(6, 3, 9600)]   // Windows 8.1
    public void Older_builds_fail(int major, int minor, int build) =>
        Assert.True(WindowsRequirement.Check(new Version(major, minor, build)).IsFailure);

    // The message says what is needed, what this PC has, and how to stop it coming back at every sign-in.
    [Fact]
    public void Message_names_the_requirement_and_this_build()
    {
        var message = WindowsRequirement.Check(new Version(10, 0, 17763)).Error;
        Assert.StartsWith("Deskbar needs Windows 10 version 2004 or later.", message);
        Assert.Contains("build 17763", message);
        Assert.Contains("Startup tab", message); // Windows 10's name for it, not Windows 11's "Startup apps"
    }
}
