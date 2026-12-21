namespace WoofWare.DotnetRuntimeLocator;

/// <summary>
///     The value of e.g. `--roll-forward` or DOTNET_ROLL_FORWARD.
/// </summary>
internal enum RollForward
{
    /// <summary>
    ///     If the requested version is missing, roll forward to the lowest available minor version higher than requested.
    ///     If the requested version is available, silently use the LatestPatch policy.
    ///     Minor is the default if unspecified.
    /// </summary>
    Minor,

    /// <summary>
    ///     If the requested major version is missing, roll forward to the lowest available major version higher than
    ///     requested, at the lowest minor version available for that major (and the highest patch at that minor).
    ///     If the requested major version is available, silently use the Minor policy.
    /// </summary>
    Major,

    /// <summary>
    ///     Roll forward to the highest patch version at exactly the requested major and minor versions.
    /// </summary>
    LatestPatch,

    /// <summary>
    ///     Roll forward to the highest minor version, even if the requested minor version is available.
    /// </summary>
    LatestMinor,

    /// <summary>
    ///     Roll forward to the highest available major version and highest available minor version at that major version,
    ///     even if the requested version is available.
    /// </summary>
    LatestMajor,

    /// <summary>
    ///     Suppress all rolling forward: use only the exact specified version.
    /// </summary>
    Disable
}
