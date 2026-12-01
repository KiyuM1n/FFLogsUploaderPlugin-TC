using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace FFLogsUploaderPlugin.FFLogs;

/// <summary>
/// Resolves the Archon App version that is sent in the User-Agent. FF Logs stops serving the parser to clients
/// that report an outdated Archon version, so the plugin looks up the latest release on startup instead of
/// relying only on a hard-coded value.
/// </summary>
internal static partial class ArchonVersion
{
    /// <summary>Built-in fallback, used when the lookup fails and no newer version was cached.</summary>
    public const string Default = "9.7.31";

    // The AUR package tracks Archon App releases; its version looks like "9.7.31-1" (pkgver-pkgrel).
    private const string AurInfoUrl = "https://aur.archlinux.org/rpc/v5/info?arg%5B%5D=archon-appimage";
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(10);

    [GeneratedRegex(@"^(\d+(?:\.\d+){1,3})(?:-\d+)?$")]
    private static partial Regex AurVersionRegex();

    /// <summary>Where the version currently in use came from, for logs and the in-game hint.</summary>
    public enum Source
    {
        Default,
        Cached,
        Aur,
    }

    /// <summary>
    /// Picks the version to use: the latest one from the AUR if the lookup succeeds, otherwise the newer of
    /// the cached and built-in values.
    /// </summary>
    public static async Task<(string Version, Source Source)> ResolveAsync(
        string? cached, CancellationToken token = default)
    {
        var latest = await TryFetchLatestAsync(token);
        if (latest != null)
            return (latest, Source.Aur);

        if (IsValid(cached) && Compare(cached!, Default) > 0)
            return (cached!, Source.Cached);

        return (Default, Source.Default);
    }

    /// <summary>Returns the latest Archon App version from the AUR, or null if it cannot be determined.</summary>
    public static async Task<string?> TryFetchLatestAsync(CancellationToken token = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(LookupTimeout);

            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("FFLogsUploaderPlugin-TC");

            var body = await http.GetStringAsync(AurInfoUrl, timeout.Token);
            var aurVersion = JObject.Parse(body)["results"]?[0]?["Version"]?.Value<string>();
            var version = Normalize(aurVersion);

            if (version == null)
                Plugin.Log.Warning("[Archon] Unexpected AUR version format: {0}", aurVersion ?? "(none)");

            return version;
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Plugin.Log.Warning(e, "[Archon] Failed to look up the latest Archon App version");
            return null;
        }
    }

    /// <summary>"9.7.31-1" → "9.7.31". Returns null when the string is not a version.</summary>
    public static string? Normalize(string? aurVersion)
    {
        if (string.IsNullOrWhiteSpace(aurVersion))
            return null;

        var match = AurVersionRegex().Match(aurVersion.Trim());
        return match.Success ? match.Groups[1].Value : null;
    }

    public static bool IsValid(string? version) =>
        !string.IsNullOrWhiteSpace(version) && System.Version.TryParse(version, out _);

    private static int Compare(string a, string b) => System.Version.Parse(a).CompareTo(System.Version.Parse(b));
}
