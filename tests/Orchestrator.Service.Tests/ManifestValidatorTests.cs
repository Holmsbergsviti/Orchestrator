// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Checks for ManifestValidator — the gatekeeper that refuses a structurally broken
//   manifest before the agent applies it. These cover the cases that used to break a
//   whole machine's sync (duplicate ids, an active program with nothing to install or
//   nowhere to get it) and confirm a normal manifest passes clean. Also checks that
//   BuildPlan survives a corrupt LOCAL baseline (duplicate/blank ids) instead of
//   throwing, which was the original crash.
// =====================================================================================

using Microsoft.Extensions.Logging.Abstractions;   // no-op logger for the service under test
using Orchestrator.Service.Models;                  // the model classes
using Orchestrator.Service.Services;                // the code being tested
using Xunit;                                        // the test framework

namespace Orchestrator.Service.Tests;   // groups this with the other tests

public sealed class ManifestValidatorTests
{
    [Fact]
    public void CleanManifest_HasNoErrors()
    {
        var m = TestData.Manifest(
            TestData.Program("a", installPath: @"C:\Windows\Orch\programs\a", fileName: "a.exe"),
            TestData.Program("b", installPath: @"C:\Windows\Orch\programs\b", fileName: "b.exe"));
        // Give both a download source, which an active program needs.
        m.Programs[0].Path = "programs/a/a.exe";
        m.Programs[1].Url = "https://raw.githubusercontent.com/o/r/main/programs/b/b.exe";

        Assert.Empty(ManifestValidator.Validate(m));
    }

    [Fact]
    public void DuplicateIds_AreRejected()
    {
        var m = TestData.Manifest(
            TestData.Program("dup", installPath: @"C:\x", fileName: "x.exe"),
            TestData.Program("DUP", installPath: @"C:\y", fileName: "y.exe"));  // same id, different case
        m.Programs[0].Path = "programs/x";
        m.Programs[1].Path = "programs/y";

        var errors = ManifestValidator.Validate(m);

        Assert.Contains(errors, e => e.Contains("duplicate program id", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ActiveProgram_MissingInstallPathOrFileName_IsRejected()
    {
        var m = TestData.Manifest(TestData.Program("a", installPath: "", fileName: ""));
        m.Programs[0].Path = "programs/a";

        var errors = ManifestValidator.Validate(m);

        Assert.Contains(errors, e => e.Contains("installPath"));
        Assert.Contains(errors, e => e.Contains("fileName"));
    }

    [Fact]
    public void ActiveProgram_WithNoUrlAndNoPath_IsRejected()
    {
        var m = TestData.Manifest(TestData.Program("a", installPath: @"C:\x", fileName: "a.exe"));  // no url, no path

        var errors = ManifestValidator.Validate(m);

        Assert.Contains(errors, e => e.Contains("neither 'url' nor 'path'"));
    }

    [Fact]
    public void ProgramWithBlankId_IsRejected()
    {
        var m = TestData.Manifest(TestData.Program("", installPath: @"C:\x", fileName: "a.exe"));
        m.Programs[0].Path = "programs/a";

        var errors = ManifestValidator.Validate(m);

        Assert.Contains(errors, e => e.Contains("missing 'id'"));
    }

    [Fact]
    public void DeletedProgram_WithNoInstallPath_IsRejected()
    {
        var m = TestData.Manifest(TestData.Program("gone", status: ProgramStatus.Deleted, installPath: ""));

        var errors = ManifestValidator.Validate(m);

        Assert.Contains(errors, e => e.Contains("deleted program has no 'installPath'"));
    }

    [Fact]
    public void DeletedProgram_DoesNotNeedUrlOrFileName()
    {
        // A deleted entry only needs enough to clean files up; it isn't downloaded or launched.
        var m = TestData.Manifest(TestData.Program("gone", status: ProgramStatus.Deleted,
            installPath: @"C:\Windows\Orch\programs\gone", fileName: ""));

        Assert.Empty(ManifestValidator.Validate(m));
    }

    [Fact]
    public void Validate_NullManifest_IsRejectedNotThrown()
    {
        var errors = ManifestValidator.Validate(null);
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void BuildPlan_SurvivesCorruptLocalBaseline_WithDuplicateAndBlankIds()
    {
        var svc = new ManifestService(new FakeConfigService(), NullLogger<ManifestService>.Instance);

        // A baseline cache that a pre-validation build could have written: duplicate and blank ids.
        var local = TestData.Manifest(
            TestData.Program("a", version: "1.0"),
            TestData.Program("a", version: "1.0"),   // duplicate id
            TestData.Program("", version: "1.0"));   // blank id
        var remote = TestData.Manifest(TestData.Program("a", version: "2.0"));  // a normal, clean remote

        // Must not throw; the version bump should still be planned as an Update.
        var plan = svc.BuildPlan(remote, local, new Dictionary<string, string>());

        Assert.Contains(plan.Actions, a => a.Type == SyncActionType.Update && a.Program.Id == "a");
    }
}
