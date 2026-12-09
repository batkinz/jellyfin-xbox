using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    private HdmiDisplayMode _prePlaybackDisplayMode;
    private bool _restoreDisplayMode;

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

    private async Task SwitchToBestDisplayMode(uint videoWidth, uint videoHeight, double videoFrameRate, string videoRangeType)
    {
        var hdmiDisplayInformation = HdmiDisplayInformation.GetForCurrentView();
        if (hdmiDisplayInformation == null)
        {
            return;
        }

        var currentMode = hdmiDisplayInformation.GetCurrentDisplayMode();
        _prePlaybackDisplayMode ??= currentMode;
        var preserveSdrResolution = videoRangeType == "SDR" && !Central.Settings.AutoResolution;
        var hdmiDisplayHdrOption = GetHdmiDisplayHdrOption(hdmiDisplayInformation, videoRangeType);
        var bestDisplayModes = (preserveSdrResolution
            ? GetSdrDisplayModes(hdmiDisplayInformation, videoFrameRate)
            : GetBestDisplayMode(hdmiDisplayInformation, videoWidth, videoHeight, videoFrameRate, hdmiDisplayHdrOption)).ToArray();

        _restoreDisplayMode |= !preserveSdrResolution;
        if (bestDisplayModes.Length > 0)
        {
            _logger.LogInformation(
                    "Found best match display mode for requested {width}x{height} at {framerate} and {displayOption}",
                    videoWidth,
                    videoHeight,
                    videoFrameRate,
                    hdmiDisplayHdrOption);

            foreach (var item in bestDisplayModes)
            {
                if (preserveSdrResolution && currentMode != null && item.IsEqual(currentMode))
                {
                    _logger.LogInformation("Keeping the current HDMI display mode for SDR playback.");
                    return;
                }

                _logger.LogInformation(
                    "Try to activate {width}x{height} at {framerate} and {colorspace}",
                    item.ResolutionWidthInRawPixels,
                    item.ResolutionHeightInRawPixels,
                    item.RefreshRate,
                    item.ColorSpace);

                if (await hdmiDisplayInformation.RequestSetCurrentDisplayModeAsync(item))
                {
                    _restoreDisplayMode = true;
                    return;
                }
            }

            if (!preserveSdrResolution)
            {
                _logger.LogInformation("No best match found, default display mode.");
                await SetDefaultDisplayModeAsync().ConfigureAwait(true);
            }
        }
    }

    private IEnumerable<HdmiDisplayMode> GetSdrDisplayModes(HdmiDisplayInformation hdmiDisplayInformation, double videoFrameRate)
    {
        var prePlaybackMode = _prePlaybackDisplayMode;
        if (prePlaybackMode == null)
        {
            return Enumerable.Empty<HdmiDisplayMode>();
        }

        if (!Central.Settings.AutoRefreshRate || videoFrameRate <= 0 || double.IsNaN(videoFrameRate) || double.IsInfinity(videoFrameRate))
        {
            return new[] { prePlaybackMode };
        }

        return hdmiDisplayInformation.GetSupportedDisplayModes()
            .Where(mode => !mode.StereoEnabled
                && mode.ResolutionWidthInRawPixels == prePlaybackMode.ResolutionWidthInRawPixels
                && mode.ResolutionHeightInRawPixels == prePlaybackMode.ResolutionHeightInRawPixels)
            .Select(mode =>
            {
                var frameMultiple = Math.Round(mode.RefreshRate / videoFrameRate);
                var refreshRateError = Math.Abs(mode.RefreshRate - (frameMultiple * videoFrameRate));
                return (mode, frameMultiple, refreshRateError);
            })
            .Where(match => match.frameMultiple >= 1 && match.refreshRateError <= 0.5)
            .OrderBy(match => match.refreshRateError)
            .ThenBy(match => match.mode.RefreshRate)
            .Select(match => match.mode)
            .Concat(new[] { prePlaybackMode });
    }

    private HdmiDisplayHdrOption GetHdmiDisplayHdrOption(HdmiDisplayInformation hdmiDisplayInformation, string videoRangeType)
    {
        if (hdmiDisplayInformation == null)
        {
            return HdmiDisplayHdrOption.None;
        }

        var supportedDisplayModes = hdmiDisplayInformation.GetSupportedDisplayModes().Where(e => !e.StereoEnabled);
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

    private IEnumerable<HdmiDisplayMode> GetBestDisplayMode(HdmiDisplayInformation hdmiDisplayInformation, uint videoWidth, uint videoHeight, double videoFrameRate, HdmiDisplayHdrOption hdmiDisplayHdrOption)
    {
        var supportedHdmiDisplayModes = hdmiDisplayInformation.GetSupportedDisplayModes().Where(e => !e.StereoEnabled);

        // `GetHdmiDisplayHdrOption(...)` ensures the HdmiDisplayHdrOption is always a mode the display supports
        var hdmiDisplayModes = supportedHdmiDisplayModes.Where(HdmiDisplayHdrOptionMatches(hdmiDisplayHdrOption)).ToArray();

        if (Central.Settings.AutoResolution)
        {
            var matchingResolution = hdmiDisplayModes.Where(ResolutionMatches(videoWidth, videoHeight)).ToArray();
            if (matchingResolution.Any())
            {
                hdmiDisplayModes = matchingResolution;
            }
        }

        if (Central.Settings.AutoRefreshRate)
        {
            var matchingRefreshRates = hdmiDisplayModes.Where(RefreshRateMatches(videoFrameRate)).ToArray();
            if (matchingRefreshRates.Any())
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

    private async Task SetDefaultDisplayModeAsync()
    {
        await HdmiDisplayInformation.GetForCurrentView()?.SetDefaultDisplayModeAsync();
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
                await _displayModeLock.WaitAsync().ConfigureAwait(true);
                try
                {
                    var videoWidth = (uint)args.GetNamedNumber("videoWidth");
                    var videoHeight = (uint)args.GetNamedNumber("videoHeight");
                    var videoFrameRate = args.GetNamedNumber("videoFrameRate");
                    var videoRangeType = args.GetNamedString("videoRangeType");

                    await SwitchToBestDisplayMode(videoWidth, videoHeight, videoFrameRate, videoRangeType).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to set display mode.");
                }
                finally
                {
                    _displayModeLock.Release();
                }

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
            await _displayModeLock.WaitAsync().ConfigureAwait(true);
            try
            {
                if (_restoreDisplayMode)
                {
                    await SetDefaultDisplayModeAsync().ConfigureAwait(true);
                    _restoreDisplayMode = false;
                }

                _prePlaybackDisplayMode = null;
            }
            finally
            {
                _displayModeLock.Release();
            }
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
