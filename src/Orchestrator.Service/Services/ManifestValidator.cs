// =====================================================================================
// FILE PURPOSE (in plain terms):
//   A gatekeeper that checks a freshly-downloaded manifest BEFORE the agent acts on it.
//   The manifest is hand-editable JSON in the control repo, so one bad edit — two
//   programs sharing an id, an entry with no installPath, a program with nowhere to
//   download from — used to either crash the planning step (duplicate ids threw inside
//   BuildPlan's dictionary build) or get applied half-broken on every machine at once.
//   This returns the list of reasons a manifest is unsafe to apply; an empty list means
//   it's fine. When it finds anything, the caller keeps the LAST GOOD state instead of
//   applying the broken manifest, so a typo can't take the whole fleet down.
//
//   This is intentionally the SAME set of checks the control repo's CI workflow runs
//   (.github/workflows/validate-manifest.yml in repo-template) so a bad manifest is
//   caught at push time too, before any agent ever fetches it. Keep the two in step.
// =====================================================================================

using Orchestrator.Service.Models;   // for the Manifest / ProgramEntry model classes

namespace Orchestrator.Service.Services;   // groups this with the other services

/// <summary>Pure, stateless structural validation of a manifest. No I/O, no platform calls.</summary>
public static class ManifestValidator   // static = a plain helper, holds no state
{
    /// <summary>
    /// Returns the reasons <paramref name="manifest"/> is unsafe to apply, or an empty list
    /// when it's valid. These are the failures that would otherwise break the sync cycle or
    /// apply a half-formed program fleet-wide — NOT full JSON-schema conformance (the CI check
    /// does that at push time). Rejecting the whole manifest keeps every machine on its last
    /// good state rather than applying a broken edit.
    /// </summary>
    public static IReadOnlyList<string> Validate(Manifest? manifest)
    {
        var errors = new List<string>();                      // collect every problem so one push surfaces them all
        if (manifest is null) { errors.Add("manifest is null"); return errors; }   // nothing to apply

        var programs = manifest.Programs ?? new List<ProgramEntry>();   // tolerate a missing array

        // 1. Duplicate ids. BuildPlan keys programs by id; two entries with the same id made the
        //    old ToDictionary throw, and once a bad baseline was cached every later cycle threw too.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // ids we've already met (case-insensitive)
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);  // so we report each clash once
        foreach (var p in programs)
        {
            var id = (p.Id ?? string.Empty).Trim();                       // normalize for comparison
            if (id.Length == 0) continue;                                 // blank ids are reported separately below
            if (!seen.Add(id) && reported.Add(id))                        // first time we see it repeat...
                errors.Add($"duplicate program id '{id}' (ids must be unique)");
        }

        // 2. Per-program required fields. An entry with no id can't be diffed; an active entry with
        //    no install location or no file name can't be installed or launched; an active entry
        //    with neither url nor path has nothing to download.
        for (var i = 0; i < programs.Count; i++)
        {
            var p = programs[i];
            var where = DescribeEntry(p, i);                              // a human label for this entry in messages

            if (string.IsNullOrWhiteSpace(p.Id))
                errors.Add($"{where}: missing 'id' (every program needs a unique id)");

            if (p.Status == ProgramStatus.Active)                         // only active entries get installed/launched
            {
                if (string.IsNullOrWhiteSpace(p.InstallPath))
                    errors.Add($"{where}: active program has no 'installPath'");
                if (string.IsNullOrWhiteSpace(p.FileName))
                    errors.Add($"{where}: active program has no 'fileName'");
                if (string.IsNullOrWhiteSpace(p.Url) && string.IsNullOrWhiteSpace(p.Path))
                    errors.Add($"{where}: active program has neither 'url' nor 'path' to download from");
            }
            else   // deleted entries are used to clean files up, so they still need somewhere to clean
            {
                if (string.IsNullOrWhiteSpace(p.InstallPath))
                    errors.Add($"{where}: deleted program has no 'installPath' (needed to remove its files)");
            }
        }

        return errors;   // empty => safe to apply
    }

    /// <summary>A short, stable label for an entry in error messages: its id if it has one, else its position.</summary>
    private static string DescribeEntry(ProgramEntry p, int index)
        => string.IsNullOrWhiteSpace(p.Id) ? $"program #{index + 1}" : $"program '{p.Id.Trim()}'";
}
