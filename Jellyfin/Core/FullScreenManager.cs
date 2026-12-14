using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Core.Contract;
using Jellyfin.Utils;
using Microsoft.Extensions.Logging;
using Windows.Data.Json;
using Windows.Graphics.Display.Core;
using Windows.System.Display;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml.Controls;

namespace Jellyfin.Core;

/// <summary>
/// Responsible for changing the full screen mode to best match the video content.
/// </summary>
public sealed class FullScreenManager : IFullScreenManager, IDisposable
{
    private readonly ApplicationView _applicationView;
    private readonly Frame _frame;
    private readonly DisplayRequest _displayRequest;
    private readonly ILogger<FullScreenManager> _logger;
    private readonly SemaphoreSlim _displayModeLock = new(1, 1);
    private HdmiDisplayMode? _originalMode;

    /// <summary>
    /// Initializes a new instance of the <see cref="FullScreenManager"/> class.
    /// </summary>
    /// <param name="applicationView">The <see cref="ApplicationView"/> instance used to manage the application's view state.</param>
    /// <param name="frame">The root frame.</param>
    /// <param name="displayRequest">The display Request.</param>
    /// <param name="logger">The logger instance.</param>
    public FullScreenManager(ApplicationView applicationView, Frame frame, DisplayRequest displayRequest, ILogger<FullScreenManager> logger)
    {
        _applicationView = applicationView;
        _frame = frame;
        _displayRequest = displayRequest;
        _logger = logger;
    }

    private async Task UpdateDisplayModeAsync(JsonObject? video)
    {
        await _displayModeLock.WaitAsync().ConfigureAwait(true);
        try
        {
            var videoRangeType = video?.GetNamedString("videoRangeType");
            var keepResolution = videoRangeType == "SDR" && !Central.Settings.AutoResolution;
            if (video == null || (keepResolution && !Central.Settings.AutoRefreshRate))
            {
                await RestoreDefaultDisplayModeAsync().ConfigureAwait(true);
                return;
            }

            var display = HdmiDisplayInformation.GetForCurrentView();
            var currentMode = display?.GetCurrentDisplayMode();
            if (currentMode == null)
            {
                return;
            }

            var frameRate = video.GetNamedNumber("videoFrameRate");
            var modes = display.GetSupportedDisplayModes().Where(mode => !mode.StereoEnabled);
            var candidates = keepResolution
                ? GetModesAtOriginalResolution(modes, _originalMode ?? currentMode, frameRate)
                : GetBestDisplayMode(
                    modes.ToArray(),
                    (uint)video.GetNamedNumber("videoWidth"),
                    (uint)video.GetNamedNumber("videoHeight"),
                    frameRate,
                    videoRangeType);

            foreach (var mode in candidates)
            {
                if (keepResolution && mode.IsEqual(currentMode))
                {
                    return;
                }

                _logger.LogInformation(
                    "Try to activate {Width}x{Height} at {FrameRate} and {ColorSpace}",
                    mode.ResolutionWidthInRawPixels,
                    mode.ResolutionHeightInRawPixels,
                    mode.RefreshRate,
                    mode.ColorSpace);

                if (await display.RequestSetCurrentDisplayModeAsync(mode))
                {
                    // Keep the mode from before the first successful switch across playlist items.
                    _originalMode ??= currentMode;
                    return;
                }
            }

            await RestoreDefaultDisplayModeAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to set display mode.");
        }
        finally
        {
            _displayModeLock.Release();
        }
    }

    private async Task RestoreDefaultDisplayModeAsync()
    {
        if (_originalMode != null && HdmiDisplayInformation.GetForCurrentView() is { } display)
        {
            await display.SetDefaultDisplayModeAsync();
        }

        _originalMode = null;
    }

    private static IEnumerable<HdmiDisplayMode> GetModesAtOriginalResolution(IEnumerable<HdmiDisplayMode> modes, HdmiDisplayMode originalMode, double frameRate)
    {
        if (frameRate <= 0 || double.IsNaN(frameRate) || double.IsInfinity(frameRate))
        {
            return Enumerable.Empty<HdmiDisplayMode>();
        }

        // Prefer the closest whole multiple of the frame rate, e.g. 50 Hz for 25 fps.
        return modes
            .Where(mode => mode.ResolutionWidthInRawPixels == originalMode.ResolutionWidthInRawPixels
                && mode.ResolutionHeightInRawPixels == originalMode.ResolutionHeightInRawPixels)
            .Select(mode =>
            {
                var multiple = Math.Round(mode.RefreshRate / frameRate);
                var error = Math.Abs(mode.RefreshRate - (multiple * frameRate));
                return (mode, multiple, error);
            })
            .Where(match => match.multiple >= 1 && match.error <= 0.5)
            .OrderBy(match => match.error)
            .ThenBy(match => match.mode.RefreshRate)
            .Select(match => match.mode);
    }

    private static HdmiDisplayHdrOption GetHdmiDisplayHdrOption(IReadOnlyList<HdmiDisplayMode> supportedDisplayModes, string videoRangeType)
    {
        var displaySupportsDoVi = supportedDisplayModes.Any(mode => mode.IsDolbyVisionLowLatencySupported);
        var displaySupportsHdr = supportedDisplayModes.Any(mode => mode.IsSmpte2084Supported);

        var hdrOtherwiseSdr =
            displaySupportsHdr ? HdmiDisplayHdrOption.Eotf2084 : HdmiDisplayHdrOption.None;
        var doViOtherwiseHdrOtherwiseSdr =
            displaySupportsDoVi ? HdmiDisplayHdrOption.DolbyVisionLowLatency : hdrOtherwiseSdr;

        switch (videoRangeType)
        {
            // Xbox only supports DOVI profile 5
            case "DOVI":
                return doViOtherwiseHdrOtherwiseSdr;
            case "DOVIWithHDR10":
            case "DOVIWithHLG":
            case "HDR":
            case "HDR10":
            case "HDR10Plus":
            case "HLG":
                return hdrOtherwiseSdr;
            case "DOVIWithSDR":
            case "SDR":
            case "Unknown":
            default:
                return HdmiDisplayHdrOption.None;
        }
    }

    private static Func<HdmiDisplayMode, bool> RefreshRateMatches(double refreshRate)
    {
        return mode => Math.Abs(refreshRate - mode.RefreshRate) <= 0.5;
    }

    private static Func<HdmiDisplayMode, bool> MinRefreshRateMatches(double refreshRate)
    {
        return mode => mode.RefreshRate >= refreshRate;
    }

    private static Func<HdmiDisplayMode, bool> ResolutionMatches(uint width, uint height)
    {
        return mode => mode.ResolutionWidthInRawPixels == width || mode.ResolutionHeightInRawPixels == height;
    }

    private static Func<HdmiDisplayMode, bool> MinResolutionMatches(uint width, uint height)
    {
        return mode => mode.ResolutionWidthInRawPixels >= width || mode.ResolutionHeightInRawPixels >= height;
    }

    private static Func<HdmiDisplayMode, bool> HdmiDisplayHdrOptionMatches(HdmiDisplayHdrOption hdmiDisplayHdrOption)
    {
        return mode =>
            hdmiDisplayHdrOption == HdmiDisplayHdrOption.None ||
            (hdmiDisplayHdrOption == HdmiDisplayHdrOption.DolbyVisionLowLatency && mode.IsDolbyVisionLowLatencySupported) ||
            (hdmiDisplayHdrOption == HdmiDisplayHdrOption.Eotf2084 && mode.IsSmpte2084Supported);
    }

    private static IEnumerable<HdmiDisplayMode> GetBestDisplayMode(
        IReadOnlyList<HdmiDisplayMode> supportedHdmiDisplayModes,
        uint videoWidth,
        uint videoHeight,
        double videoFrameRate,
        string videoRangeType)
    {
        var hdmiDisplayHdrOption = GetHdmiDisplayHdrOption(supportedHdmiDisplayModes, videoRangeType);
        var hdmiDisplayModes = supportedHdmiDisplayModes.Where(HdmiDisplayHdrOptionMatches(hdmiDisplayHdrOption)).ToArray();

        if (Central.Settings.AutoResolution)
        {
            var matchingResolution = hdmiDisplayModes.Where(ResolutionMatches(videoWidth, videoHeight)).ToArray();
            if (matchingResolution.Length > 0)
            {
                hdmiDisplayModes = matchingResolution;
            }
        }

        if (Central.Settings.AutoRefreshRate)
        {
            var matchingRefreshRates = hdmiDisplayModes.Where(RefreshRateMatches(videoFrameRate)).ToArray();
            if (matchingRefreshRates.Length > 0)
            {
                return matchingRefreshRates;
            }
        }

        return hdmiDisplayModes
            .Where(MinResolutionMatches(videoWidth, videoHeight))
            .Where(MinRefreshRateMatches(videoFrameRate))
            .OrderBy(e => e.ResolutionHeightInRawPixels * e.ResolutionWidthInRawPixels)
            .ThenBy(e => e.RefreshRate);
    }

    /// <summary>
    /// Enables Fullscreen.
    /// </summary>
    /// <param name="args">JsonObject.</param>
    /// <returns>A <see cref="Task"/> representing the result of the asynchronous operation.</returns>
    public async Task EnableFullscreenAsync(JsonObject args)
    {
        if (AppUtils.IsXbox)
        {
            if (args != null)
            {
                await UpdateDisplayModeAsync(args).ConfigureAwait(true);

                try
                {
                    _displayRequest.RequestActive();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to aquire display lock.");
                }
            }
        }
        else
        {
            _logger.LogInformation("Enter Fullscreen");
            _applicationView.TryEnterFullScreenMode();
        }
    }

    /// <summary>
    /// Disables FullScreen.
    /// </summary>
    /// <returns>A task that completes when the fullscreen has been closed.</returns>
    public async Task DisableFullScreen()
    {
        _logger.LogInformation("Exit Fullscreen");
        if (AppUtils.IsXbox)
        {
            await UpdateDisplayModeAsync(video: null).ConfigureAwait(true);
        }
        else
        {
            _applicationView.ExitFullScreenMode();
        }

        _logger.LogInformation("Release display lock");
        _displayRequest.RequestRelease();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _displayModeLock.Dispose();
    }
}
