using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Core.Contract;
using Jellyfin.Core.Display;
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

    private Task SwitchToBestDisplayModeAsync(DisplayModeSelector<HdmiDisplayMode> selector)
    {
        if (selector.UseDefaultMode)
        {
            return SetDefaultDisplayModeAsync();
        }

        var display = HdmiDisplayInformation.GetForCurrentView();
        if (display?.GetCurrentDisplayMode() is not { } currentMode)
        {
            return Task.CompletedTask;
        }

        var original = _originalMode ?? currentMode;
        var resolution = (original.ResolutionWidthInRawPixels, original.ResolutionHeightInRawPixels);
        var modes = display.GetSupportedDisplayModes().Select(DescribeMode);
        var candidates = selector.GetCandidates(modes, resolution);
        return ApplyDisplayModeAsync(display, currentMode, candidates, skipCurrentMode: selector.KeepResolution);
    }

    private static DisplayMode<HdmiDisplayMode> DescribeMode(HdmiDisplayMode mode)
    {
        return new DisplayMode<HdmiDisplayMode>(
            mode,
            mode.ResolutionWidthInRawPixels,
            mode.ResolutionHeightInRawPixels,
            mode.RefreshRate,
            mode.StereoEnabled,
            mode.IsSmpte2084Supported,
            mode.IsDolbyVisionLowLatencySupported);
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
                    var selector = new DisplayModeSelector<HdmiDisplayMode>(
                        (uint)args.GetNamedNumber("videoWidth"),
                        (uint)args.GetNamedNumber("videoHeight"),
                        args.GetNamedNumber("videoFrameRate"),
                        args.GetNamedString("videoRangeType"),
                        Central.Settings.AutoResolution,
                        Central.Settings.AutoRefreshRate);

                    await SwitchToBestDisplayModeAsync(selector).ConfigureAwait(true);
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
