namespace Jellyfin.Core.Display;

/// <summary>
/// Describes a supported mode while retaining the original value for the caller.
/// </summary>
/// <typeparam name="T">The platform's display mode type.</typeparam>
/// <param name="source">The value to return when this mode matches.</param>
/// <param name="width">Output width in pixels.</param>
/// <param name="height">Output height in pixels.</param>
/// <param name="refreshRate">Output refresh rate in Hz.</param>
/// <param name="stereo">Whether this mode uses stereoscopic output.</param>
/// <param name="supportsHdr10">Whether the mode supports SMPTE ST 2084.</param>
/// <param name="supportsDolbyVision">Whether the mode supports low-latency Dolby Vision.</param>
internal readonly struct DisplayMode<T>(
    T source,
    uint width,
    uint height,
    double refreshRate,
    bool stereo = false,
    bool supportsHdr10 = false,
    bool supportsDolbyVision = false)
{
    public T Source { get; } = source;

    public uint Width { get; } = width;

    public uint Height { get; } = height;

    public double RefreshRate { get; } = refreshRate;

    public bool Stereo { get; } = stereo;

    public bool SupportsHdr10 { get; } = supportsHdr10;

    public bool SupportsDolbyVision { get; } = supportsDolbyVision;
}
