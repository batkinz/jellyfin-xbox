using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Core.Display;

/// <summary>
/// Ranks display modes for one video in the order they should be tried.
/// </summary>
/// <typeparam name="T">The platform's display mode type.</typeparam>
/// <param name="videoWidth">Video width in pixels.</param>
/// <param name="videoHeight">Video height in pixels.</param>
/// <param name="frameRate">Video frames per second.</param>
/// <param name="videoRangeType">The video range reported by Jellyfin.</param>
/// <param name="autoResolution">Whether to match the video resolution.</param>
/// <param name="autoRefreshRate">Whether to match the video frame rate.</param>
internal sealed class DisplayModeSelector<T>(
    uint videoWidth,
    uint videoHeight,
    double frameRate,
    string videoRangeType,
    bool autoResolution,
    bool autoRefreshRate)
{
    private const double RefreshRateTolerance = 0.5;

    public bool KeepResolution => videoRangeType == "SDR" && !autoResolution;

    public bool UseDefaultMode => KeepResolution && !autoRefreshRate;

    public IEnumerable<T> GetCandidates(IEnumerable<DisplayMode<T>> modes, (uint Width, uint Height) originalResolution)
    {
        if (UseDefaultMode)
        {
            return Enumerable.Empty<T>();
        }

        var supported = modes.Where(mode => !mode.Stereo);
        var matches = KeepResolution
            ? GetRefreshRateMatches(supported, originalResolution)
            : GetVideoMatches(supported.ToArray());

        return matches.Select(mode => mode.Source);
    }

    private IEnumerable<DisplayMode<T>> GetRefreshRateMatches(
        IEnumerable<DisplayMode<T>> modes,
        (uint Width, uint Height) resolution)
    {
        if (frameRate <= 0 || double.IsNaN(frameRate) || double.IsInfinity(frameRate))
        {
            return Enumerable.Empty<DisplayMode<T>>();
        }

        // Match whole multiples at the original resolution, e.g. 50 Hz for 25 fps.
        return modes
            .Where(mode => mode.Width == resolution.Width && mode.Height == resolution.Height)
            .Select(mode =>
            {
                var multiple = Math.Round(mode.RefreshRate / frameRate);
                var error = Math.Abs(mode.RefreshRate - (multiple * frameRate));
                return (Mode: mode, Multiple: multiple, Error: error);
            })
            .Where(match => match.Multiple >= 1 && match.Error <= RefreshRateTolerance)
            .OrderBy(match => match.Error)
            .ThenBy(match => match.Mode.RefreshRate)
            .Select(match => match.Mode);
    }

    private IEnumerable<DisplayMode<T>> GetVideoMatches(DisplayMode<T>[] supported)
    {
        var modes = GetDynamicRangeMatches(supported);
        if (autoResolution)
        {
            // Cropped video can match just one dimension of the output.
            modes = PreferMatches(modes, mode => mode.Width == videoWidth || mode.Height == videoHeight);
        }

        if (autoRefreshRate)
        {
            var matchingRates = modes.Where(mode => Math.Abs(mode.RefreshRate - frameRate) <= RefreshRateTolerance).ToArray();
            if (matchingRates.Length > 0)
            {
                return matchingRates;
            }
        }

        return modes
            .Where(mode => mode.Width >= videoWidth || mode.Height >= videoHeight)
            .Where(mode => mode.RefreshRate >= frameRate)
            .OrderBy(mode => mode.Width * mode.Height)
            .ThenBy(mode => mode.RefreshRate);
    }

    private DisplayMode<T>[] GetDynamicRangeMatches(DisplayMode<T>[] modes)
    {
        return videoRangeType switch
        {
            // Only Dolby Vision profile 5 uses the Xbox Dolby Vision mode.
            "DOVI" when modes.Any(mode => mode.SupportsDolbyVision)
                => modes.Where(mode => mode.SupportsDolbyVision).ToArray(),
            "DOVI" or "DOVIWithHDR10" or "DOVIWithHLG" or "HDR" or "HDR10" or "HDR10Plus" or "HLG"
                => PreferMatches(modes, mode => mode.SupportsHdr10),
            _ => modes
        };
    }

    private static DisplayMode<T>[] PreferMatches(DisplayMode<T>[] modes, Func<DisplayMode<T>, bool> matches)
    {
        var preferred = modes.Where(matches).ToArray();
        return preferred.Length > 0 ? preferred : modes;
    }
}
