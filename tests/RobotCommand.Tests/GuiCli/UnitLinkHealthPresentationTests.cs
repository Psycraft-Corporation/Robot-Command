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
    public void PresentationUsesFreshOnlineTelemetryWhenSignalMetricsAreUnavailable()
    {
        var link = new UnitLinkObservation(
            "hm30",
            "Dracula HM30 MAVLink",
            "Online",
            Connected: true,
            IsStale: false,
            RssiDbm: null,
            SnrDb: null,
            Quality: null,
            PacketLoss: null,
            LatencyMilliseconds: null,
            ObservedAt: DateTimeOffset.UtcNow,
            Health: "Signal not measured");

        var presentation = UnitLinkHealthPresentation.Create([link]);

        Assert.Equal("✓", presentation.Symbol);
        Assert.Equal("Healthy", presentation.Value);
        Assert.Equal("#32D583", presentation.Brush);
    }

    [Theory]
    [InlineData("Online", true, true, "Degraded", "!", "#F5C451")]
    [InlineData("Offline", false, false, "Severe", "✕", "#F05252")]
    [InlineData("Degraded", true, false, "Degraded", "!", "#F5C451")]
    [InlineData("Severe", true, false, "Severe", "✕", "#F05252")]
    public void PresentationPreservesDegradedAndUnavailableSeverityWithoutSignalMetrics(
        string state, bool connected, bool isStale, string expectedValue, string expectedSymbol, string expectedBrush)
    {
        var link = new UnitLinkObservation(
            "hm30",
            "Dracula HM30 MAVLink",
            state,
            Connected: connected,
            IsStale: isStale,
            RssiDbm: null,
            SnrDb: null,
            Quality: null,
            PacketLoss: null,
            LatencyMilliseconds: null,
            ObservedAt: DateTimeOffset.UtcNow,
            Health: "Signal not measured");

        var presentation = UnitLinkHealthPresentation.Create([link]);

        Assert.Equal(expectedSymbol, presentation.Symbol);
        Assert.Equal(expectedValue, presentation.Value);
        Assert.Equal(expectedBrush, presentation.Brush);
    }

    [Fact]
    public void ConnectionTooltipKeepsUnmeasuredRadioMetricsDistinctFromGenericHealth()
    {
        var connection = new UnitConnectionObservation(
            "hm30",
            "Dracula HM30 MAVLink",
            "Mavlink",
            "udp-listen://0.0.0.0:19856",
            ManagedConnectionState.Online,
            IsCommandAuthority: true,
            IsTelemetryAuthority: true,
            IsDiagnosticsAuthority: true,
            LastSeen: DateTimeOffset.UtcNow);
        var link = new UnitLinkObservation(
            "hm30",
            "Dracula HM30 MAVLink",
            "Online",
            Connected: true,
            IsStale: false,
            RssiDbm: null,
            SnrDb: null,
            Quality: null,
            PacketLoss: null,
            LatencyMilliseconds: null,
            ObservedAt: DateTimeOffset.UtcNow,
            Health: "Signal not measured");

        var chip = UnitConnectionChipViewModel.Create(connection, link);

        Assert.Contains("Link health: Signal not measured", chip.Tooltip, StringComparison.Ordinal);
        Assert.Contains("RSSI not reported", chip.Tooltip, StringComparison.Ordinal);
        Assert.Contains("SNR not reported", chip.Tooltip, StringComparison.Ordinal);
        Assert.Contains("packet loss not reported", chip.Tooltip, StringComparison.Ordinal);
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
