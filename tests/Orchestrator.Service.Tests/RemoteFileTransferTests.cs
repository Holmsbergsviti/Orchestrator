// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Checks for the pure file-transfer rules used during a remote-control session. These sit on
//   the boundary where network bytes become real files on a disk, so (like the input parser)
//   they care as much about what is REFUSED as what is written: a crafted name must never escape
//   the transfers folder, oversized or empty payloads are rejected, a pulled file must be named
//   by a full path, and a second file with the same name doesn't overwrite the first. All run on
//   a temp folder, so they work on any OS.
// =====================================================================================

using Orchestrator.Service.Services;   // the code being tested
using Xunit;                           // the test framework

namespace Orchestrator.Service.Tests;

public sealed class RemoteFileTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xfer-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    [Theory]
    [InlineData("report.txt", "report.txt")]
    [InlineData("  spaced.log  ", "spaced.log")]
    [InlineData("C:\\Windows\\System32\\evil.dll", "evil.dll")]   // drops the path
    [InlineData("/etc/passwd", "passwd")]
    [InlineData("sub/dir/file.bin", "file.bin")]
    public void SanitizeFileName_ReducesToABareName(string input, string expected)
        => Assert.Equal(expected, RemoteFileTransfer.SanitizeFileName(input));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("...")]
    [InlineData("has\u0000null")]
    public void SanitizeFileName_RejectsDangerousOrEmpty(string input)
        => Assert.Null(RemoteFileTransfer.SanitizeFileName(input));

    [Fact]
    public void SaveUpload_WritesInsideTheRoot()
    {
        var (path, err) = RemoteFileTransfer.SaveUpload(_root, "hello.txt", new byte[] { 65, 66, 67 });
        Assert.Null(err);
        Assert.NotNull(path);
        Assert.Equal(Path.GetFullPath(_root), Path.GetDirectoryName(path));
        Assert.Equal(new byte[] { 65, 66, 67 }, File.ReadAllBytes(path!));
    }

    [Fact]
    public void SaveUpload_CannotEscapeTheRoot_ViaPathInName()
    {
        // Even with a traversal-shaped name, the file lands inside the root under a bare name.
        var (path, err) = RemoteFileTransfer.SaveUpload(_root, "../../escape.txt", new byte[] { 1 });
        Assert.Null(err);
        Assert.Equal(Path.GetFullPath(_root), Path.GetDirectoryName(path));
        Assert.Equal("escape.txt", Path.GetFileName(path));
    }

    [Fact]
    public void SaveUpload_DoesNotOverwrite_SameNameTwice()
    {
        var (p1, _) = RemoteFileTransfer.SaveUpload(_root, "dup.txt", new byte[] { 1 });
        var (p2, _) = RemoteFileTransfer.SaveUpload(_root, "dup.txt", new byte[] { 2 });
        Assert.NotEqual(p1, p2);
        Assert.True(File.Exists(p1!) && File.Exists(p2!));   // both survive
    }

    [Fact]
    public void SaveUpload_RejectsEmptyAndOversized()
    {
        Assert.NotNull(RemoteFileTransfer.SaveUpload(_root, "x", Array.Empty<byte>()).Error);
        Assert.NotNull(RemoteFileTransfer.SaveUpload(_root, "x", new byte[RemoteFileTransfer.MaxFileBytes + 1]).Error);
    }

    [Fact]
    public void ReadForDownload_ReturnsNameAndBytes()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "pull.txt");
        File.WriteAllBytes(file, new byte[] { 9, 8, 7 });

        var (name, bytes, err) = RemoteFileTransfer.ReadForDownload(file);
        Assert.Null(err);
        Assert.Equal("pull.txt", name);
        Assert.Equal(new byte[] { 9, 8, 7 }, bytes);
    }

    [Fact]
    public void ReadForDownload_RejectsRelativePath_AndMissingFile()
    {
        Assert.NotNull(RemoteFileTransfer.ReadForDownload("relative/path.txt").Error);
        Assert.NotNull(RemoteFileTransfer.ReadForDownload(Path.Combine(_root, "nope.txt")).Error);
        Assert.NotNull(RemoteFileTransfer.ReadForDownload("").Error);
    }
}
