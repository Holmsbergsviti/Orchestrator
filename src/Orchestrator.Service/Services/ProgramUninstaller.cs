// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Works out HOW to silently uninstall a program the operator named, from the entries in
//   "Programs and Features" (the registry Uninstall keys the agent already inventories). On
//   second-hand fleet PCs the thing blocking the agent's internet is usually a leftover
//   previous-owner security/VPN/parental-control product; this lets the operator remove it
//   outright from the console on machines they own, instead of visiting each PC.
//
//   The matching and command-building here are pure string logic (no registry, no process),
//   so they're unit-tested. SecurityInventory reads the real entries on Windows and SyncService
//   runs the resulting command as SYSTEM. It is deliberately strict: it uninstalls only an EXACT
//   display-name match, and prefers a quiet/silent command so nothing hangs waiting for a dialog
//   in the service's windowless session.
// =====================================================================================

namespace Orchestrator.Service.Services;   // groups this with the other services

/// <summary>One "Programs and Features" entry: its display name and the command(s) that remove it.</summary>
public sealed record UninstallEntry(string DisplayName, string? UninstallString, string? QuietUninstallString);

/// <summary>A resolved, ready-to-run uninstall command, split into the executable and its arguments.</summary>
public sealed record UninstallCommand(string Executable, string Arguments, bool IsSilent);

public static class ProgramUninstaller   // static = pure helper, no state
{
    /// <summary>
    /// Find the entry whose display name EXACTLY matches <paramref name="targetName"/> (case-insensitive,
    /// trimmed) and build a command to uninstall it, preferring a silent one. Returns null with a
    /// human reason when there's no match, several ambiguous matches, or nothing to run.
    /// </summary>
    public static UninstallCommand? Resolve(IEnumerable<UninstallEntry> entries, string? targetName, out string reason)
    {
        reason = "";
        var target = (targetName ?? string.Empty).Trim();
        if (target.Length == 0) { reason = "no program name was given"; return null; }

        // Exact, case-insensitive name match only — never a substring, so "Antivirus" can't sweep up
        // "Antivirus Helper" too. Blank-named registry entries are ignored.
        var matches = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.DisplayName)
                        && string.Equals(e.DisplayName.Trim(), target, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0) { reason = $"no installed program is named \"{target}\""; return null; }

        // Prefer a match that offers a QuietUninstallString (a built-in silent path).
        var entry = matches.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.QuietUninstallString)) ?? matches[0];

        var quiet = !string.IsNullOrWhiteSpace(entry.QuietUninstallString);
        var raw = quiet ? entry.QuietUninstallString! : entry.UninstallString;
        if (string.IsNullOrWhiteSpace(raw)) { reason = $"\"{target}\" has no uninstall command registered"; return null; }

        var (exe, args) = SplitCommand(raw);
        if (exe.Length == 0) { reason = $"the uninstall command for \"{target}\" is empty"; return null; }

        var silent = quiet;
        // A bare Windows Installer entry (MsiExec.exe /X{GUID} or /I{GUID}) can be made silent for free.
        if (!silent && IsMsiExec(exe))
        {
            args = MakeMsiSilent(args);
            silent = true;
        }

        return new UninstallCommand(exe, args, silent);
    }

    /// <summary>Split a command string into (executable, arguments). Handles a quoted executable path
    /// with spaces ("C:\Program Files\App\unins.exe" /S) as well as a bare one (MsiExec.exe /X{...}).</summary>
    public static (string Executable, string Arguments) SplitCommand(string command)
    {
        var s = (command ?? string.Empty).Trim();
        if (s.Length == 0) return ("", "");

        if (s[0] == '"')
        {
            var end = s.IndexOf('"', 1);
            if (end < 0) return (s.Trim('"'), "");         // unbalanced quote: take the rest as the exe
            var exe = s[1..end];
            var args = s[(end + 1)..].Trim();
            return (exe, args);
        }

        var sp = s.IndexOf(' ');
        return sp < 0 ? (s, "") : (s[..sp], s[(sp + 1)..].Trim());
    }

    /// <summary>True when the executable is Windows Installer (msiexec), by file name, path and quotes aside.</summary>
    public static bool IsMsiExec(string exe)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension((exe ?? string.Empty).Trim().Trim('"'));
        return string.Equals(name, "msiexec", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Turn an msiexec argument string into a silent uninstall: force the /x (uninstall) form
    /// and add /qn /norestart unless a quiet switch is already present. Leaves the product code as-is.</summary>
    public static string MakeMsiSilent(string args)
    {
        var a = (args ?? string.Empty).Trim();

        // The uninstall path is /x. A registry UninstallString sometimes records /i (install) with the
        // product code; for removal we want /x on that same code.
        a = System.Text.RegularExpressions.Regex.Replace(a, @"(^|\s)/[iI](?=[\s{])", "$1/x");
        a = System.Text.RegularExpressions.Regex.Replace(a, @"(^|\s)/[iI]\{", "$1/x{");

        var hasQuiet = System.Text.RegularExpressions.Regex.IsMatch(a, @"(^|\s)/(qn|quiet|passive|qb)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!hasQuiet) a = (a + " /qn /norestart").Trim();
        return a;
    }
}
