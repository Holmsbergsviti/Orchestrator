// =====================================================================================
// FILE PURPOSE (in plain terms):
//   The shape of agent.json in your CONTROL repo — the record of which agent build the fleet
//   is supposed to be running. CI writes it after building and publishing a new exe; every
//   agent reads it each sync and updates itself if it isn't running that build.
//
//   Why the checksum lives here rather than next to the binary: the binary is published to a
//   PUBLIC repo, and an agent installs it as SYSTEM. If the expected hash travelled with the
//   file, anyone who could replace the file could replace the hash too and the check would
//   prove nothing. Keeping it in the private control repo means a downloaded binary is only
//   installed if it matches a hash recorded somewhere the public repo can't reach — so
//   compromising the public repo alone doesn't get you code execution on the fleet.
// =====================================================================================

using System.Text.Json.Serialization;   // for [JsonPropertyName] JSON mapping

namespace Orchestrator.Service.Models;

/// <summary>Root of agent.json: the build every machine should be running.</summary>
public sealed class AgentRelease
{
    /// <summary>SHA-256 of the published exe, lower-case hex. An agent installs the download
    /// only if it hashes to exactly this.</summary>
    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";

    /// <summary>Where to fetch the exe. Normally the dist branch of the code repo.</summary>
    [JsonPropertyName("exeUrl")]
    public string ExeUrl { get; set; } = "";

    /// <summary>Source commit this build came from — for humans reading the file, not used for
    /// the update decision (the hash is what actually decides).</summary>
    [JsonPropertyName("commit")]
    public string? Commit { get; set; }

    [JsonPropertyName("publishedUtc")]
    public string? PublishedUtc { get; set; }

    /// <summary>Set false to stop the fleet updating without having to unpublish anything —
    /// the brake for when a bad build is already out there.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>Staged rollout (canary ring). The hash of a build that only the machines named in
    /// <see cref="CanaryMachines"/> run first; everyone else stays on <see cref="Sha256"/> (the
    /// stable build) until the operator promotes the canary (CI copies this into Sha256). Null or
    /// empty means no canary is in flight — the normal case, where Sha256 is the build for all.
    /// Old agents don't read this field and simply use Sha256, so they're never on a canary.</summary>
    [JsonPropertyName("canarySha256")]
    public string? CanarySha256 { get; set; }

    /// <summary>Hostnames or machine ids that run <see cref="CanarySha256"/> ahead of the fleet.
    /// Matched case-insensitively against a machine's id OR its hostname. Empty/null = no canaries,
    /// so every machine follows Sha256 (today's behaviour).</summary>
    [JsonPropertyName("canaryMachines")]
    public List<string>? CanaryMachines { get; set; }

    /// <summary>Hex-only, lower-case form of any hash string (tolerates "sha256:" / casing / spaces).</summary>
    private static string Normalize(string? sha)
        => string.IsNullOrWhiteSpace(sha) ? "" : new string(sha.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();

    /// <summary>True if this machine is on the canary ring: it's named in <see cref="CanaryMachines"/>
    /// (by id or hostname) and there's a valid canary build to give it.</summary>
    public bool IsCanaryMachine(string? machineId, string? hostname)
    {
        if (Normalize(CanarySha256).Length != 64) return false;   // no usable canary build -> nobody's a canary
        if (CanaryMachines is null) return false;
        foreach (var m in CanaryMachines)
        {
            if (string.IsNullOrWhiteSpace(m)) continue;                                                         // ignore blanks
            var t = m.Trim();
            if (!string.IsNullOrWhiteSpace(machineId) && string.Equals(t, machineId, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(hostname) && string.Equals(t, hostname, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>The build THIS machine should be running: the canary build if it's a canary machine,
    /// otherwise the stable <see cref="Sha256"/>. Returned normalized (lower-case hex), or "" if
    /// neither is a usable 64-char hash.</summary>
    public string ResolveSha256For(string? machineId, string? hostname)
    {
        if (IsCanaryMachine(machineId, hostname))
        {
            var canary = Normalize(CanarySha256);
            if (canary.Length == 64) return canary;   // a canary machine takes the canary build
        }
        return NormalizedSha256();   // everyone else (and canaries with no valid canary build) take the stable build
    }

    /// <summary>Whether this release is usable at all (stable ring): an entry with no hash or no URL
    /// can't be verified, and an unverifiable binary is one we refuse to run.</summary>
    public bool IsUsable()
        => Enabled
           && !string.IsNullOrWhiteSpace(ExeUrl)
           && NormalizedSha256().Length == 64;

    /// <summary>Like <see cref="IsUsable"/> but for the build THIS machine resolves to (canary or stable).</summary>
    public bool IsUsableFor(string? machineId, string? hostname)
        => Enabled
           && !string.IsNullOrWhiteSpace(ExeUrl)
           && ResolveSha256For(machineId, hostname).Length == 64;

    /// <summary>The hash in the one form comparisons use: lower-case, no spaces or separators.</summary>
    public string NormalizedSha256()
    {
        if (string.IsNullOrWhiteSpace(Sha256)) return "";
        var chars = Sha256.Where(Uri.IsHexDigit).ToArray();
        return new string(chars).ToLowerInvariant();
    }

    /// <summary>True if a machine already running <paramref name="currentSha256"/> should install
    /// this release. Comparing the hash of the RUNNING exe (rather than a version number it
    /// reports about itself) means a machine that was rolled back, patched by hand, or failed
    /// halfway through an update still converges on the published build.</summary>
    public bool ShouldUpdate(string? currentSha256)
    {
        if (!IsUsable()) return false;
        var current = Normalize(currentSha256);
        if (current.Length != 64) return false;   // couldn't hash ourselves; don't guess
        return !string.Equals(current, NormalizedSha256(), StringComparison.Ordinal);
    }

    /// <summary>Canary-aware version of <see cref="ShouldUpdate(string?)"/>: compares the running build
    /// against the build THIS machine resolves to (its canary build if it's a canary machine, else the
    /// stable build). This is what the agent uses; the single-argument overload is the stable-only case.</summary>
    public bool ShouldUpdate(string? currentSha256, string? machineId, string? hostname)
    {
        if (!IsUsableFor(machineId, hostname)) return false;
        var current = Normalize(currentSha256);
        if (current.Length != 64) return false;   // couldn't hash ourselves; don't guess
        return !string.Equals(current, ResolveSha256For(machineId, hostname), StringComparison.Ordinal);
    }
}
