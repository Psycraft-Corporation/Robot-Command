using RobotCommand.Core;
using RobotCommand.ViewModels;
using Xunit;

namespace RobotCommand.Tests.GuiCli;

public sealed class UnitLinkHealthPresentationTests
{
    [Fact]
    public void RecentPacketLossEstimateDoesNotOverrideRuntimeWarmupState()
    {
        var link = new UnitLinkObservation(
            "sik",
            "SiK",
            "Online",
            Connected: true,
            IsStale: false,
            RssiDbm: null,
            SnrDb: null,
            Quality: 0.89,
            PacketLoss: 11,
            LatencyMilliseconds: null,
            ObservedAt: DateTimeOffset.UtcNow);

        Assert.False(UnitLinkHealthPresentation.IsDegraded(link));
        Assert.False(UnitLinkHealthPresentation.IsSevere(link));
    }

    [Theory]
    [InlineData("Degraded", true, false)]
    [InlineData("Severe", true, true)]
    [InlineData("Online", false, false)]
    public void PresentationUsesRuntimeSignalState(string state, bool degraded, bool severe)
    {
        var link = new UnitLinkObservation(
            "sik",
            "SiK",
            state,
            Connected: true,
            IsStale: false,
            RssiDbm: null,
            SnrDb: null,
            Quality: null,
            PacketLoss: null,
            LatencyMilliseconds: null,
            ObservedAt: DateTimeOffset.UtcNow);

        Assert.Equal(degraded, UnitLinkHealthPresentation.IsDegraded(link));
        Assert.Equal(severe, UnitLinkHealthPresentation.IsSevere(link));
    }

    [Fact]
    public void PresentationShowsReportedHealthWhenSignalStrengthIsUnavailable()
    {
        var link = new UnitLinkObservation(
            "sik",
            "Dracula SiK",
            "Online",
            Connected: true,
            IsStale: false,
            RssiDbm: null,
            SnrDb: null,
            Quality: null,
            PacketLoss: null,
            LatencyMilliseconds: null,
            ObservedAt: DateTimeOffset.UtcNow,
            Health: "Healthy");

        var presentation = UnitLinkHealthPresentation.Create([link]);

        Assert.Equal("✓", presentation.Symbol);
        Assert.Equal("Healthy", presentation.Value);
        Assert.Equal("#32D583", presentation.Brush);
    }

    [Fact]
    public void PresentationShowsReportedHealthInsteadOfRadioMetricsWhenQualityIsUnavailable()
    {
        var link = new UnitLinkObservation(
            "sik",
            "Dracula SiK",
            "Online",
            Connected: true,
            IsStale: false,
            RssiDbm: -93.3,
            SnrDb: 18.9,
            Quality: null,
            PacketLoss: null,
            LatencyMilliseconds: null,
            ObservedAt: DateTimeOffset.UtcNow,
            Health: "Healthy");

        var presentation = UnitLinkHealthPresentation.Create([link]);

        Assert.Equal("✓", presentation.Symbol);
        Assert.Equal("Healthy", presentation.Value);
        Assert.Equal("#32D583", presentation.Brush);
    }

    [Fact]
    public void PresentationShowsRuntimeDegradedHealthWithoutQualityPercentage()
    {
        var link = new UnitLinkObservation(
            "sik",
            "Dracula SiK",
            "Degraded",
            Connected: true,
            IsStale: false,
            RssiDbm: null,
            SnrDb: null,
            Quality: null,
            PacketLoss: null,
            LatencyMilliseconds: null,
            ObservedAt: DateTimeOffset.UtcNow,
            Health: "Signal degraded");

        var presentation = UnitLinkHealthPresentation.Create([link]);

        Assert.Equal("!", presentation.Symbol);
        Assert.Equal("Degraded", presentation.Value);
        Assert.Equal("#F5C451", presentation.Brush);
    }
}
