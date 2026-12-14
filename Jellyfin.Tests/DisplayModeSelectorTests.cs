using Xunit;
using Mode = Jellyfin.Core.Display.DisplayMode<string>;
using Selector = Jellyfin.Core.Display.DisplayModeSelector<string>;

namespace Jellyfin.Tests;

public sealed class DisplayModeSelectorTests
{
    private static readonly (uint Width, uint Height) FullHd = (1920, 1080);
    private static readonly Mode[] TvModes =
    [
        new("720p50", 1280, 720, 50),
        new("1080p60", 1920, 1080, 60),
        new("1080p50", 1920, 1080, 50)
    ];

    [Fact]
    public void SdrWithBothSettingsOffLeavesTheXboxAtItsDefaultMode()
    {
        var selector = new Selector(720, 540, 25, "SDR", autoResolution: false, autoRefreshRate: false);

        Assert.True(selector.UseDefaultMode);
        Assert.Empty(selector.GetCandidates(TvModes, FullHd));
    }

    [Fact]
    public void RefreshOnlyMatches25FpsAt1080pWithoutDownscalingTo720p()
    {
        var selector = new Selector(720, 540, 25, "SDR", autoResolution: false, autoRefreshRate: true);

        Assert.False(selector.UseDefaultMode);
        Assert.True(selector.KeepResolution);
        Assert.Equal(["1080p50"], selector.GetCandidates(TvModes, FullHd));
    }

    [Fact]
    public void RefreshOnlyRequiresBothOriginalDimensionsAndExcludesStereo()
    {
        Mode[] modes =
        [
            new("same width", 3840, 1080, 50),
            new("same height", 4096, 2160, 50),
            new("stereo", 3840, 2160, 50, stereo: true),
            new("wrong rate", 3840, 2160, 60)
        ];

        Assert.Empty(RefreshOnly(25).GetCandidates(modes, (3840, 2160)));
    }

    [Theory]
    [InlineData(23.976, "23.976 Hz", "24 Hz")]
    [InlineData(24, "24 Hz", "23.976 Hz")]
    public void ClosestRateWinsBeforeLowerRefreshRate(double frameRate, string first, string second)
    {
        Mode[] modes = [new("24 Hz", 1920, 1080, 24), new("23.976 Hz", 1920, 1080, 23.976)];

        Assert.Equal([first, second], RefreshOnly(frameRate).GetCandidates(modes, FullHd));
    }

    [Fact]
    public void EquallyAccurateMultiplesAreTriedLowestFirstWithinHalfAHertz()
    {
        Mode[] modes =
        [
            new("100 Hz", 1920, 1080, 100),
            new("outside tolerance", 1920, 1080, 49.49),
            new("50.5 Hz", 1920, 1080, 50.5),
            new("50 Hz", 1920, 1080, 50)
        ];

        Assert.Equal(["50 Hz", "100 Hz", "50.5 Hz"], RefreshOnly(25).GetCandidates(modes, FullHd));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-25)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidFrameRatesHaveNoRefreshMatches(double frameRate)
    {
        Assert.Empty(RefreshOnly(frameRate).GetCandidates(TvModes, FullHd));
    }

    [Fact]
    public void ExplicitResolutionMatchingCanSelect720p()
    {
        var selector = new Selector(1280, 720, 25, "SDR", autoResolution: true, autoRefreshRate: false);

        Assert.False(selector.KeepResolution);
        Assert.Equal(["720p50"], selector.GetCandidates(TvModes, FullHd));
    }

    [Fact]
    public void ExplicitMatchingUsesTheVideoResolutionBeforeTheFrameRate()
    {
        var selector = new Selector(1920, 1080, 50, "SDR", autoResolution: true, autoRefreshRate: true);

        Assert.Equal(["1080p50"], selector.GetCandidates(TvModes, FullHd));
    }

    [Theory]
    [InlineData(1920, 800)]
    [InlineData(1440, 1080)]
    public void ResolutionMatchingAcceptsOneMatchingDimensionForCroppedVideo(uint width, uint height)
    {
        var selector = new Selector(width, height, 24, "SDR", autoResolution: true, autoRefreshRate: false);
        Mode[] modes = [new("4K", 3840, 2160, 60), new("1080p", 1920, 1080, 60)];

        Assert.Equal(["1080p"], selector.GetCandidates(modes, (3840, 2160)));
    }

    [Fact]
    public void UnavailableVideoResolutionFallsBackToSmallestEligibleModeThenLowestRate()
    {
        var selector = new Selector(720, 540, 25, "SDR", autoResolution: true, autoRefreshRate: false);

        Assert.Equal(["720p50", "1080p50", "1080p60"], selector.GetCandidates(TvModes, FullHd));
    }

    [Fact]
    public void NoExactRateFallsBackToModesAtOrAboveTheFrameRate()
    {
        var selector = new Selector(1920, 1080, 55, "SDR", autoResolution: true, autoRefreshRate: true);

        Assert.Equal(["1080p60"], selector.GetCandidates(TvModes, FullHd));
    }

    [Theory]
    [InlineData("DOVI", "Dolby Vision")]
    [InlineData("DOVIWithHDR10", "HDR10")]
    [InlineData("DOVIWithHLG", "HDR10")]
    [InlineData("HDR", "HDR10")]
    [InlineData("HDR10", "HDR10")]
    [InlineData("HDR10Plus", "HDR10")]
    [InlineData("HLG", "HDR10")]
    public void DynamicRangeMatchingIsIndependentOfSdrSettings(string range, string expected)
    {
        var selector = new Selector(1920, 1080, 24, range, autoResolution: false, autoRefreshRate: false);
        Mode[] modes =
        [
            new("SDR", 1920, 1080, 60),
            new("HDR10", 3840, 2160, 60, supportsHdr10: true),
            new("Dolby Vision", 3840, 2160, 60, supportsDolbyVision: true)
        ];

        Assert.False(selector.UseDefaultMode);
        Assert.False(selector.KeepResolution);
        Assert.Equal([expected], selector.GetCandidates(modes, FullHd));
    }

    [Fact]
    public void DolbyVisionFallsBackToHdr10WhenOnlyStereoOffersDolbyVision()
    {
        var selector = new Selector(1920, 1080, 24, "DOVI", autoResolution: false, autoRefreshRate: false);
        Mode[] modes =
        [
            new("SDR", 1920, 1080, 60),
            new("stereo", 1920, 1080, 60, stereo: true, supportsDolbyVision: true),
            new("HDR10", 3840, 2160, 60, supportsHdr10: true)
        ];

        Assert.Equal(["HDR10"], selector.GetCandidates(modes, FullHd));
    }

    [Theory]
    [InlineData("DOVI")]
    [InlineData("HDR10")]
    [InlineData("DOVIWithSDR")]
    [InlineData("Unknown")]
    public void NoSupportedHdrModeUsesTheVideoFallback(string range)
    {
        var selector = new Selector(1920, 1080, 24, range, autoResolution: false, autoRefreshRate: false);

        Assert.Equal(["1080p50", "1080p60"], selector.GetCandidates(TvModes, FullHd));
    }

    private static Selector RefreshOnly(double frameRate)
    {
        return new Selector(720, 540, frameRate, "SDR", autoResolution: false, autoRefreshRate: true);
    }
}
