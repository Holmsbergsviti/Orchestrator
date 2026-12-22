// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Checks for ProgramUninstaller — the pure logic that turns "uninstall the program called X"
//   into an actual command to run, from the machine's "Programs and Features" entries. It runs
//   as SYSTEM, so the tests pin the safety-critical behaviour: an EXACT name match only (never a
//   substring), prefer a silent command, make a Windows Installer entry silent, and refuse
//   cleanly (no command) when there's no match or nothing to run.
// =====================================================================================

using Orchestrator.Service.Services;   // the code being tested
using Xunit;                            // the test framework

namespace Orchestrator.Service.Tests;

public sealed class ProgramUninstallerTests
{
    private static readonly UninstallEntry[] Sample =
    {
        new("Old Antivirus", @"""C:\Program Files\OldAV\unins000.exe""", @"""C:\Program Files\OldAV\unins000.exe"" /SILENT"),
        new("Old Antivirus Helper", @"""C:\Program Files\OldAV\helper-uninst.exe""", null),
        new("Some MSI App", @"MsiExec.exe /I{0A1B2C3D-0000-0000-0000-000000000001}", null),
        new("No Uninstaller", null, null),
    };

    [Fact]
    public void ExactMatch_PrefersTheQuietCommand()
    {
        var cmd = ProgramUninstaller.Resolve(Sample, "Old Antivirus", out var reason);
        Assert.NotNull(cmd);
        Assert.True(cmd!.IsSilent, reason);
        Assert.Equal(@"C:\Program Files\OldAV\unins000.exe", cmd.Executable);
        Assert.Equal("/SILENT", cmd.Arguments);
    }

    [Fact]
    public void MatchingIsExact_NotSubstring()
    {
        // "Old Antivirus" must not also pull in "Old Antivirus Helper".
        var cmd = ProgramUninstaller.Resolve(Sample, "Old Antivirus", out _);
        Assert.NotNull(cmd);
        Assert.DoesNotContain("helper", cmd!.Executable, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MatchingIsCaseInsensitiveAndTrimmed()
    {
        var cmd = ProgramUninstaller.Resolve(Sample, "  old antivirus  ", out _);
        Assert.NotNull(cmd);
    }

    [Fact]
    public void MsiExecEntry_IsMadeSilentAndSwitchedToUninstall()
    {
        var cmd = ProgramUninstaller.Resolve(Sample, "Some MSI App", out var reason);
        Assert.NotNull(cmd);
        Assert.True(cmd!.IsSilent, reason);
        Assert.True(ProgramUninstaller.IsMsiExec(cmd.Executable));
        Assert.Contains("/x{0A1B2C3D-0000-0000-0000-000000000001}", cmd.Arguments);   // /I -> /x
        Assert.Contains("/qn", cmd.Arguments);                                         // and silenced
    }

    [Fact]
    public void NoMatch_ReturnsNullWithReason()
    {
        var cmd = ProgramUninstaller.Resolve(Sample, "Nonexistent Thing", out var reason);
        Assert.Null(cmd);
        Assert.Contains("no installed program", reason);
    }

    [Fact]
    public void BlankTarget_ReturnsNullWithReason()
    {
        var cmd = ProgramUninstaller.Resolve(Sample, "   ", out var reason);
        Assert.Null(cmd);
        Assert.Contains("no program name", reason);
    }

    [Fact]
    public void MatchWithNoUninstallCommand_ReturnsNullWithReason()
    {
        var cmd = ProgramUninstaller.Resolve(Sample, "No Uninstaller", out var reason);
        Assert.Null(cmd);
        Assert.Contains("no uninstall command", reason);
    }

    [Fact]
    public void NonSilentEntry_IsReturnedButFlaggedNotSilent()
    {
        // Only an UninstallString, not a quiet one, and not msiexec: usable but may need a desktop.
        var entries = new[] { new UninstallEntry("Legacy Tool", @"""C:\Legacy\uninstall.exe""", null) };
        var cmd = ProgramUninstaller.Resolve(entries, "Legacy Tool", out _);
        Assert.NotNull(cmd);
        Assert.False(cmd!.IsSilent);
        Assert.Equal(@"C:\Legacy\uninstall.exe", cmd.Executable);
    }

    [Theory]
    [InlineData(@"""C:\a b\unins.exe"" /S", @"C:\a b\unins.exe", "/S")]
    [InlineData(@"MsiExec.exe /X{GUID}", "MsiExec.exe", "/X{GUID}")]
    [InlineData(@"C:\tool\x.exe", @"C:\tool\x.exe", "")]
    public void SplitCommand_HandlesQuotedAndBareExecutables(string input, string exe, string args)
    {
        var (e, a) = ProgramUninstaller.SplitCommand(input);
        Assert.Equal(exe, e);
        Assert.Equal(args, a);
    }
}
