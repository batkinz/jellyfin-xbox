using System;
using System.Collections.Generic;
using System.Linq;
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
public sealed class FullScreenManager : IFullScreenManager
{
    private readonly ApplicationView _applicationView;
    private readonly Frame _frame;
    private readonly DisplayRequest _displayRequest;
    private readonly ILogger<FullScreenManager> _logger;
    private readonly AsyncAutoResetEventSlim _displayModeReady = new(initialState: true);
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

    private Task SwitchToBestDisplayModeAsync(uint videoWidth, uint videoHeight, double videoFrameRate, string videoRangeType)
    {
        if (videoRangeType == "SDR" && !Central.Settings.AutoResolution)
        {
            return MatchRefreshRateAsync(videoFrameRate);
        }

        if (!TryGetCurrentDisplay(out var display, out var currentMode))
        {
            return Task.CompletedTask;
        }

        var hdrOption = GetHdmiDisplayHdrOption(display, videoRangeType);
        var modes = GetBestDisplayMode(display, videoWidth, videoHeight, videoFrameRate, hdrOption);
        return ApplyDisplayModeAsync(display, currentMode, modes, skipCurrentMode: false);
    }

    private Task MatchRefreshRateAsync(double frameRate)
    {
        if (!Central.Settings.AutoRefreshRate)
        {
            return SetDefaultDisplayModeAsync();
        }

        if (!TryGetCurrentDisplay(out var display, out var currentMode))
        {
            return Task.CompletedTask;
        }

        var modes = GetRefreshRateMatches(display, _originalMode ?? currentMode, frameRate);
        return ApplyDisplayModeAsync(display, currentMode, modes, skipCurrentMode: true);
    }

    private static bool TryGetCurrentDisplay(out HdmiDisplayInformation display, out HdmiDisplayMode currentMode)
    {
        display = HdmiDisplayInformation.GetForCurrentView();
        currentMode = display?.GetCurrentDisplayMode();
        return currentMode != null;
    }

    private async Task ApplyDisplayModeAsync(
        HdmiDisplayInformation display,
        HdmiDisplayMode currentMode,
        IEnumerable<HdmiDisplayMode> modes,
        bool skipCurrentMode)
    {
        foreach (var mode in modes)
        {
            if (skipCurrentMode && mode.IsEqual(currentMode))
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
                _originalMode ??= currentMode;
                return;
            }
        }

        await SetDefaultDisplayModeAsync().ConfigureAwait(true);
    }

    private static IEnumerable<HdmiDisplayMode> GetRefreshRateMatches(HdmiDisplayInformation display, HdmiDisplayMode original, double frameRate)
    {
        if (frameRate <= 0 || double.IsNaN(frameRate) || double.IsInfinity(frameRate))
        {
            return Enumerable.Empty<HdmiDisplayMode>();
        }

        // Match whole multiples at the original resolution, e.g. 50 Hz for 25 fps.
        return display.GetSupportedDisplayModes()
            .Where(mode => !mode.StereoEnabled
                && mode.ResolutionWidthInRawPixels == original.ResolutionWidthInRawPixels
                && mode.ResolutionHeightInRawPixels == original.ResolutionHeightInRawPixels)
            .Select(mode =>
            {
                var multiple = Math.Round(mode.RefreshRate / frameRate);
                var error = Math.Abs(mode.RefreshRate - (multiple * frameRate));
                return (Mode: mode, Multiple: multiple, Error: error);
            })
            .Where(match => match.Multiple >= 1 && match.Error <= 0.5)
            .OrderBy(match => match.Error)
            .ThenBy(match => match.Mode.RefreshRate)
            .Select(match => match.Mode);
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
        if (_originalMode != null && HdmiDisplayInformation.GetForCurrentView() is { } display)
        {
            await display.SetDefaultDisplayModeAsync();
        }

        _originalMode = null;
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
                await _displayModeReady.WaitAsync().ConfigureAwait(true);
                try
                {
                    var videoWidth = (uint)args.GetNamedNumber("videoWidth");
                    var videoHeight = (uint)args.GetNamedNumber("videoHeight");
                    var videoFrameRate = args.GetNamedNumber("videoFrameRate");
                    var videoRangeType = args.GetNamedString("videoRangeType");

                    await SwitchToBestDisplayModeAsync(videoWidth, videoHeight, videoFrameRate, videoRangeType).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to set display mode.");
                }
                finally
                {
                    _displayModeReady.Set();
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
            await _displayModeReady.WaitAsync().ConfigureAwait(true);
            try
            {
                await SetDefaultDisplayModeAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to reset display mode.");
            }
            finally
            {
                _displayModeReady.Set();
            }
        }
        else
        {
            _applicationView.ExitFullScreenMode();
        }

        _logger.LogInformation("Release display lock");
        _displayRequest.RequestRelease();
    }
}
