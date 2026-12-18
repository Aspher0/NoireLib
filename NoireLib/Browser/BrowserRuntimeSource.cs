namespace NoireLib.Browser;

/// <summary>Where the browser host is downloaded from when it is not shipped with the plugin.</summary>
/// <param name="Url">A zip of the host's publish output.</param>
/// <param name="Version">Names the unpacked directory; a new version downloads again.</param>
/// <param name="Sha256">Optional hex digest the download must match.</param>
public sealed record BrowserRuntimeSource(string Url, string Version, string? Sha256 = null);
