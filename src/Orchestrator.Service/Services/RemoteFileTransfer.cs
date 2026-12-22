// =====================================================================================
// FILE PURPOSE (in plain terms):
//   The file-transfer half of a live remote-control session: the operator can SEND a file to
//   the remote PC (it lands in a fixed "Orchestrator Transfers" folder) and PULL a file back
//   from it (by typing a full path). Like the mouse/keyboard input, the bytes arrive from the
//   network and turn into real files on someone's disk, so the rules live here, apart from the
//   session plumbing, and are a PURE, cross-platform static class that unit tests can exercise
//   off Windows:
//     - a sent file's NAME is stripped to a bare, safe name (no path, no "..", no drive, no
//       reserved characters) and always written INSIDE the given folder, never anywhere a
//       crafted name could point;
//     - a pulled file must be named by a rooted (absolute) path and is capped in size;
//     - both directions are capped, so one message can't fill the disk or the link.
//
//   What this does NOT widen: the operator of a remote session can already see the screen and
//   drive the mouse and keyboard, so they could open or save any file by hand anyway. This just
//   makes the common case (get a log off the machine, drop an installer onto it) one step
//   instead of a screen-share pantomime. It is still gated behind the same trusted, signed
//   session as everything else.
// =====================================================================================

using System.Runtime.Versioning;   // [SupportedOSPlatform] for the Windows-only desktop lookup

namespace Orchestrator.Service.Services;

/// <summary>Pure rules for the two file-transfer directions. No Windows calls, no session state —
/// everything it touches is passed in, so it is fully testable on any OS.</summary>
public static class RemoteFileTransfer
{
    /// <summary>The biggest single file either direction will move. One remote-session message
    /// carries the whole file (base64), so this also bounds how large a WebSocket message the
    /// agent will reassemble — see RemoteSessionService's receive loop.</summary>
    public const long MaxFileBytes = 10 * 1024 * 1024;   // 10 MB

    /// <summary>The folder (under the signed-in user's Desktop on Windows) that received files land
    /// in. A fixed, visible place beats guessing, and keeps uploads away from system folders.</summary>
    public const string TransfersFolderName = "Orchestrator Transfers";

    /// <summary>Reduce whatever the operator's browser sent to a bare, safe file name, or null if
    /// nothing usable is left. Drops any directory part, rejects "." / ".." and names that still
    /// contain a separator or an invalid character after trimming.</summary>
    public static string? SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        // Take only the last segment, however the path was spelled (both separators, always).
        var bare = name.Replace('\\', '/');
        var slash = bare.LastIndexOf('/');
        if (slash >= 0) bare = bare[(slash + 1)..];
        bare = bare.Trim().Trim('.');                    // no leading/trailing dots -> no "." or hidden-only names
        if (bare.Length == 0 || bare.Length > 200) return null;
        if (bare is "." or "..") return null;
        // After stripping the path there must be no separator or wildcard left, and nothing from
        // the OS's own invalid-character set (covers ':' on Windows, control chars everywhere).
        if (bare.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0) return null;
        foreach (var c in bare) if (char.IsControl(c)) return null;
        return bare;
    }

    /// <summary>Write an uploaded file inside <paramref name="rootDir"/> under a sanitized name.
    /// Returns the path written, or an error message. The write is proven to stay inside the root
    /// (a last guard on top of the name sanitization), so no crafted name can escape it.</summary>
    public static (string? SavedPath, string? Error) SaveUpload(string rootDir, string? fileName, byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return (null, "empty file");
        if (bytes.LongLength > MaxFileBytes) return (null, $"file is larger than the {MaxFileBytes / (1024 * 1024)} MB limit");
        var safe = SanitizeFileName(fileName);
        if (safe is null) return (null, "unusable file name");

        try
        {
            Directory.CreateDirectory(rootDir);
            var rootFull = Path.GetFullPath(rootDir);
            var target = Path.GetFullPath(Path.Combine(rootFull, safe));
            // Belt and braces: the combined path must still sit directly inside the root.
            if (Path.GetDirectoryName(target) != rootFull.TrimEnd(Path.DirectorySeparatorChar))
                return (null, "refused: resolved outside the transfers folder");
            // Don't clobber: if "report.txt" exists, write "report (1).txt", etc.
            target = Deduplicate(target);
            File.WriteAllBytes(target, bytes);
            return (target, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>Read a file the operator asked to pull off the machine. The path must be rooted
    /// (absolute) so "half a path" can't resolve against some surprise working directory, and the
    /// file must exist and be within the size cap. Returns the bare name + bytes, or an error.</summary>
    public static (string? Name, byte[]? Bytes, string? Error) ReadForDownload(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return (null, null, "no path given");
        if (!Path.IsPathRooted(path)) return (null, null, "give the file's full path");
        try
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) return (null, null, "no such file on the remote PC");
            var info = new FileInfo(full);
            if (info.Length > MaxFileBytes) return (null, null, $"file is larger than the {MaxFileBytes / (1024 * 1024)} MB limit");
            var bytes = File.ReadAllBytes(full);
            return (Path.GetFileName(full), bytes, null);
        }
        catch (Exception ex)
        {
            return (null, null, ex.Message);
        }
    }

    /// <summary>"name.ext" -> "name (1).ext" -> "name (2).ext" … until the path is free, so an
    /// upload never silently overwrites a file already sitting in the transfers folder.</summary>
    private static string Deduplicate(string target)
    {
        if (!File.Exists(target)) return target;
        var dir = Path.GetDirectoryName(target)!;
        var stem = Path.GetFileNameWithoutExtension(target);
        var ext = Path.GetExtension(target);
        for (var n = 1; n < 10_000; n++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return target;   // 10k same-named files: give up and let the write overwrite the last
    }

    /// <summary>Where received files go: the signed-in user's Desktop under the transfers folder on
    /// Windows, falling back to the temp folder. Kept tiny and here so the pure logic above stays
    /// OS-free and testable.</summary>
    [SupportedOSPlatform("windows")]
    public static string ResolveDownloadRoot()
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrEmpty(desktop)) return Path.Combine(desktop, TransfersFolderName);
        }
        catch { /* fall through to temp */ }
        return Path.Combine(Path.GetTempPath(), TransfersFolderName);
    }
}
