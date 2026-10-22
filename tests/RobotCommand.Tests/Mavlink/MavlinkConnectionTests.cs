using System.Linq;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using RobotCommand.Core;
using RobotCommand.Infrastructure;
using RobotCommand.Models;
using RobotCommand.Services.Mavlink;
using RobotCommand.Services.Missions;
using RobotCommand.State;
using Xunit;

namespace RobotCommand.Tests.Mavlink;

public sealed class MavlinkConnectionTests
{
    [Fact]
    public async Task AuxiliaryAckBetweenTelemetryFramesDoesNotCountAsPacketLoss()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { Sequence = 10 });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(CommandAck(1, MavlinkCommandIds.MissionStart, MavlinkValues.MavResultAccepted) with { Sequence = 11 });
        transport.Emit(GlobalPosition(1, 47.0, 8.0, 500, 10) with { Sequence = 12 });

        var link = Assert.Single(connection.LiveSnapshot.Links);
        Assert.Null(link.PacketLoss);
        Assert.Null(link.Quality);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task CameraProtocolMessageFromFlightControllerDoesNotCreatePacketLoss()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { Sequence = 10 });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(CameraInformation(1, MavlinkValues.MavCompIdAutopilot1) with { Sequence = 11 });
        transport.Emit(GlobalPosition(1, 47.0, 8.0, 500, 10) with { Sequence = 12 });

        var link = Assert.Single(connection.LiveSnapshot.Links);
        Assert.Null(link.PacketLoss);
        Assert.Null(link.Quality);
        Assert.Equal(AvailabilityState.Online, connection.State);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task BatteryStatus_PreservesBatteryIdsAndUsesFreshSysStatusOnlyAsScalarFallback()
    {
        var now = DateTimeOffset.UtcNow;
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { ReceivedAt = now });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(new MavlinkPacket(2, 1, 1, MavlinkValues.MavCompIdAutopilot1, MavlinkMessageIds.BatteryStatus,
            new Dictionary<string, object>
            {
                ["id"] = (byte)1,
                ["voltages"] = new ushort[] { 3800, 3790, ushort.MaxValue },
                ["voltages_ext"] = new ushort[] { 0 },
                ["current_battery"] = (short)125,
                ["battery_remaining"] = (sbyte)100,
                ["current_consumed"] = -1,
                ["charge_state"] = (byte)1,
                ["fault_bitmask"] = 0u
            }, now));
        transport.Emit(new MavlinkPacket(2, 2, 1, MavlinkValues.MavCompIdAutopilot1, MavlinkMessageIds.BatteryStatus,
            new Dictionary<string, object>
            {
                ["id"] = (byte)2,
                ["voltages"] = new ushort[] { 16000, ushort.MaxValue },
                ["battery_remaining"] = (sbyte)-1,
                ["current_battery"] = (short)-1
            }, now.AddMilliseconds(10)));
        transport.Emit(new MavlinkPacket(2, 3, 1, MavlinkValues.MavCompIdAutopilot1, MavlinkMessageIds.SystemStatus,
            new Dictionary<string, object>
            {
                ["voltage_battery"] = (ushort)15000,
                ["current_battery"] = (short)-1,
                ["battery_remaining"] = (sbyte)75,
                ["onboard_control_sensors_present"] = 0u,
                ["onboard_control_sensors_enabled"] = 0u,
                ["onboard_control_sensors_health"] = 0u,
                ["drop_rate_comm"] = ushort.MaxValue,
                ["errors_comm"] = ushort.MaxValue
            }, now.AddMilliseconds(20)));

        var telemetry = Assert.Single(connection.LiveSnapshot.Telemetry);

        Assert.Equal(new byte[] { 1, 2 }, telemetry.Batteries!.Select(item => item.Id).ToArray());
        Assert.Equal(7.59, telemetry.Batteries[0].PackVoltageVolts!.Value, 2);
        Assert.Equal(16d, telemetry.Batteries[1].PackVoltageVolts!.Value);
        Assert.Empty(telemetry.Batteries[1].CellVoltagesVolts);
        Assert.Null(telemetry.Batteries[1].RemainingPercent);
        Assert.Null(telemetry.Batteries[1].CurrentAmps);
        Assert.Equal(75, telemetry.BatteryRemainingPercent!.Value);
        Assert.All(telemetry.Batteries, item => Assert.Equal("BATTERY_STATUS", item.Source));
        var diagnostics = Assert.Single(connection.LiveSnapshot.VehicleDiagnostics);
        Assert.All(diagnostics.Batteries, item => Assert.Equal(BatteryHealthState.Unverified, item.State));
        Assert.Equal(VehicleDiagnosticCheckState.Unknown,
            Assert.Single(diagnostics.Checks.Where(item => item.Code == "PX4_BATTERY")).State);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task BatteryStatus_UsesNewerSysStatusWhenPerBatterySamplesAreStale()
    {
        var now = DateTimeOffset.UtcNow;
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { ReceivedAt = now });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(new MavlinkPacket(2, 1, 1, MavlinkValues.MavCompIdAutopilot1, MavlinkMessageIds.BatteryStatus,
            new Dictionary<string, object>
            {
                ["id"] = (byte)1,
                ["voltages"] = new ushort[] { 12000, ushort.MaxValue },
                ["battery_remaining"] = (sbyte)100
            }, now.AddSeconds(-7)));
        transport.Emit(new MavlinkPacket(2, 2, 1, MavlinkValues.MavCompIdAutopilot1, MavlinkMessageIds.SystemStatus,
            new Dictionary<string, object>
            {
                ["voltage_battery"] = (ushort)15000,
                ["current_battery"] = (short)-1,
                ["battery_remaining"] = (sbyte)75,
                ["onboard_control_sensors_present"] = 0u,
                ["onboard_control_sensors_enabled"] = 0u,
                ["onboard_control_sensors_health"] = 0u,
                ["drop_rate_comm"] = ushort.MaxValue,
                ["errors_comm"] = ushort.MaxValue
            }, now));

        var telemetry = Assert.Single(connection.LiveSnapshot.Telemetry);

        var fallback = Assert.Single(telemetry.Batteries!);
        Assert.Equal("SYS_STATUS fallback", fallback.Source);
        Assert.Null(fallback.CurrentAmps);
        Assert.Equal(75, fallback.RemainingPercent);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task CameraComponentSequenceDoesNotBlockFlightControllerLinkHealth()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { Sequence = 10 });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(CameraHeartbeat(1, MavlinkValues.MavCompIdCamera) with { Sequence = 200 });
        transport.Emit(CameraInformation(1, MavlinkValues.MavCompIdCamera) with { Sequence = 250 });
        transport.Emit(GlobalPosition(1, 47.0, 8.0, 500, 10) with { Sequence = 11 });

        var link = Assert.Single(connection.LiveSnapshot.Links);
        Assert.Null(link.PacketLoss);
        Assert.Null(link.Quality);
        Assert.DoesNotContain(connection.LiveSnapshot.VehicleDiagnostics.Single().Blockers,
            item => item.Code == "MAVLINK_LINK");
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task MixedComponentsOnOneRouteDoNotProduceMisleadingPacketLoss()
    {
        var start = DateTimeOffset.UtcNow;
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { Sequence = 0, ReceivedAt = start });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);

        // Components can have independent sequence counters even when a
        // router presents them on one receive route. Their counters must not
        // be combined into an apparent physical-link loss percentage.
        transport.Emit(CameraHeartbeat(1, MavlinkValues.MavCompIdCamera) with
        {
            Sequence = 200,
            ReceivedAt = start.AddMilliseconds(100)
        });
        for (var index = 1; index <= 30; index++)
        {
            transport.Emit(GlobalPosition(1, 47.0, 8.0, 500, 10) with
            {
                Sequence = (byte)(index * 2),
                ReceivedAt = start.AddMilliseconds(index * 500)
            });
        }

        var link = Assert.Single(connection.LiveSnapshot.Links);
        Assert.Null(link.PacketLoss);
        Assert.Null(link.Quality);
        Assert.Equal(AvailabilityState.Online, connection.State);
        Assert.Equal("Signal not measured", link.Health);
        Assert.Contains("multiple MAVLink components", link.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(connection.LiveSnapshot.VehicleDiagnostics.Single().Blockers,
            item => item.Code == "MAVLINK_LINK");
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task SignalHealth_WarmsUpAndRecoversFromRecentPacketLoss()
    {
        var start = DateTimeOffset.UtcNow;
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { Sequence = 0, ReceivedAt = start });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);

        // Simulate a burst of missing frames. Until both the time and sample
        // thresholds are satisfied, early sequence gaps must not paint the link
        // degraded or display a misleading percentage.
        for (var index = 1; index <= 30; index++)
        {
            var receivedAt = start.AddMilliseconds(index * 500);
            transport.Emit(GlobalPosition(1, 47.0, 8.0, 500, 10) with
            {
                Sequence = (byte)(index * 2),
                ReceivedAt = receivedAt
            });

            if (index == 10)
            {
                var warmingLink = Assert.Single(connection.LiveSnapshot.Links);
                Assert.Null(warmingLink.Quality);
                Assert.Equal(AvailabilityState.Online, connection.State);
            }
        }

        Assert.Equal(AvailabilityState.Degraded, connection.State);
        var degradedLink = Assert.Single(connection.LiveSnapshot.Links);
        Assert.True(degradedLink.PacketLoss >= 10);

        // Keep the sequence contiguous long enough for the ten-second sample
        // window and recovery hysteresis to clear the older burst.
        for (var index = 1; index <= 90; index++)
        {
            transport.Emit(GlobalPosition(1, 47.0, 8.0, 500, 10) with
            {
                Sequence = (byte)(60 + index),
                ReceivedAt = start.AddSeconds(15).AddMilliseconds(index * 250)
            });
        }

        Assert.Equal(AvailabilityState.Online, connection.State);
        var recoveredLink = Assert.Single(connection.LiveSnapshot.Links);
        Assert.True(recoveredLink.PacketLoss < 10);
        Assert.Equal("Healthy", recoveredLink.Health);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task RadioStatusFromDifferentSystemIdReportsMetricsOnItsReceiveRoute()
    {
        var start = DateTimeOffset.UtcNow;
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { Sequence = 0, ReceivedAt = start });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);

        for (var index = 1; index <= 30; index++)
        {
            transport.Emit(RadioStatus(255, 190, 188, 180, 178, 75, 3, 1) with
            {
                Sequence = (byte)index,
                ReceivedAt = start.AddMilliseconds(index * 250)
            });
        }

        var link = Assert.Single(connection.LiveSnapshot.Links);
        Assert.Equal(190 / 1.9 - 127, link.RssiDbm!.Value, 1);
        Assert.Equal((190 - 180) / 1.9, link.SnrDb!.Value, 1);
        Assert.Equal(AvailabilityState.Degraded, connection.State);
        Assert.Equal("Signal severe", link.Health);
        var linkDiagnostic = connection.LiveSnapshot.VehicleDiagnostics.Single().Checks
            .Single(item => item.Code == "MAVLINK_LINK");
        Assert.Equal(VehicleDiagnosticCheckState.Warning, linkDiagnostic.State);
        Assert.Contains("5.3 dB", linkDiagnostic.Detail, StringComparison.Ordinal);
        Assert.Contains("remote SNR", link.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tx buffer 75%", link.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rx errors 3", link.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("corrected 1", link.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RADIO_STATUS last received", link.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("framing errors", link.Message, StringComparison.OrdinalIgnoreCase);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task StaleRadioStatusIsNotReportedAsCurrentSignalHealth()
    {
        var now = DateTimeOffset.UtcNow;
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { Sequence = 0, ReceivedAt = now });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(RadioStatus(255, 190, 188, 180, 178, 75, 3, 1) with
        {
            ReceivedAt = now.AddSeconds(-6)
        });

        var link = Assert.Single(connection.LiveSnapshot.Links);
        Assert.Null(link.RssiDbm);
        Assert.Null(link.SnrDb);
        Assert.Equal("Signal not measured", link.Health);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task CameraCaptureStatusTelemetryPublishesVideoRecordingState()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(CameraHeartbeat(1, MavlinkValues.MavCompIdCamera));
        transport.Emit(CameraCaptureStatus(1, MavlinkValues.MavCompIdCamera, videoStatus: 1));

        var telemetry = Assert.Single(connection.LiveSnapshot.Telemetry);
        Assert.True(telemetry.CameraRecordingVideo);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task FreshNonHeartbeatTrafficKeepsVehicleOnlineWhenHeartbeatIsDelayed()
    {
        var reference = DateTimeOffset.UtcNow;
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1) with { ReceivedAt = reference.AddSeconds(-5) });

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 10) with { ReceivedAt = reference });
        connection.EvaluateFreshness(reference.AddSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));

        var telemetry = Assert.Single(connection.LiveSnapshot.Telemetry);
        Assert.Equal(AvailabilityState.Online, telemetry.State);
        Assert.Equal(reference, connection.LastSeen);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task OperatorCommandTimeoutReturnsStructuredResultInsteadOfEscaping()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "arm-command",
                "correlation",
                "idempotency",
                OperatorCommandKind.Arm,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "test",
                false,
                DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        Assert.False(result.Accepted);
        Assert.Equal(OperationalCommandState.TimedOut, result.State);
        Assert.Contains("no MAVLink acknowledgement", result.Message, StringComparison.OrdinalIgnoreCase);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task TakeoffAuditCapturesDispatchAckModeAndLandedStateWithoutAutomaticHold()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(1));
            transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 0));
            transport.Emit(ExtendedSystemState(1, MavlinkValues.MavLandedStateOnGround));
        };
        var commandSends = 0;
        transport.OnSend = payload =>
        {
            if (payload is [2])
            {
                commandSends++;
                transport.Emit(CommandAck(1, MavlinkCommandIds.NavTakeoff, MavlinkValues.MavResultAccepted));
            }
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        commandSends = 0;
        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "takeoff-audit",
                "correlation",
                "idempotency",
                OperatorCommandKind.Takeoff,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "Xbox controller",
                false,
                DateTimeOffset.UtcNow,
                Parameters: new OperatorCommandParameters(TakeoffAltitudeAglMetres: 10)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Accepted, result.Message);
        transport.Emit(Heartbeat(1, baseMode: MavlinkValues.MavModeFlagCustomModeEnabled | MavlinkValues.MavModeFlagSafetyArmed, customMode: (4u << 16) | (2u << 24)));
        transport.Emit(ExtendedSystemState(1, MavlinkValues.MavLandedStateInAir));
        transport.Emit(GlobalPosition(1, 43.7, -79.4, 510, 10));
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(1, commandSends);
        Assert.Contains(connection.LiveSnapshot.Events, item =>
            item.Code == "MAVLINK_COMMAND_DISPATCH" &&
            item.SubjectId == "takeoff-audit" &&
            item.Message.Contains("Xbox controller", StringComparison.Ordinal));
        Assert.Contains(connection.LiveSnapshot.Events, item =>
            item.Code == "MAVLINK_COMMAND_ACK" &&
            item.SubjectId == "takeoff-audit" &&
            item.Message.Contains("Accepted", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(connection.LiveSnapshot.Events, item => item.Code == "MAVLINK_MODE_CHANGED" && item.Message.Contains("Takeoff", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(connection.LiveSnapshot.Events, item => item.Code == "MAVLINK_LANDED_STATE_CHANGED" && item.Message.Contains("Flying", StringComparison.OrdinalIgnoreCase));
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task NoAcknowledgementCanLaterBeConfirmedByAltitudeTelemetry()
    {
        var transport = new FakeTransport();
        var commands = new EntityStore<string, OperationalCommandRecord>(item => item.Id, StringComparer.Ordinal);
        var connection = CreateConnection(transport, commands: commands);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(1));
            transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 10));
        };
        commands.Upsert(new OperationalCommandRecord(
            "altitude-command",
            "ChangeAltitude",
            "Vehicle",
            "mavlink:mavlink:1",
            "mavlink",
            OperationalCommandState.InProgress,
            "Change altitude",
            "Change altitude pending",
            "correlation",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow));

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "altitude-command",
                "correlation",
                "idempotency",
                OperatorCommandKind.ChangeAltitude,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "test",
                false,
                DateTimeOffset.UtcNow,
                Parameters: OperatorCommandParameters.ChangeAltitudeAgl(30)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Accepted);
        Assert.Equal(OperationalCommandState.TimedOut, result.State);
        Assert.Contains("Monitoring telemetry", result.Message, StringComparison.OrdinalIgnoreCase);

        // The post-dispatch heartbeat establishes a fresh sample, while the
        // position sample reaches the requested MSL altitude (500 - 10 + 30).
        transport.Emit(Heartbeat(1));
        transport.Emit(GlobalPosition(1, 43.7, -79.4, 520, 30));

        Assert.Equal(OperationalCommandState.Succeeded, commands.Items.Single().State);
        Assert.Contains("no MAVLink acknowledgement", commands.Items.Single().Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("telemetry indicates", commands.Items.Single().Message, StringComparison.OrdinalIgnoreCase);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task OneUdpConnection_DiscoversMultiplePx4Systems()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));

        await connection.ConnectAsync(
            ConnectionCredentials.Empty,
            false,
            TestContext.Current.CancellationToken);
        transport.Emit(Heartbeat(2));

        Assert.Equal(2, connection.Observations.Count);
        Assert.Equal(["PX4 System 1", "PX4 System 2"],
            connection.Observations.Select(item => item.Runtime.DisplayName).ToArray());
        Assert.All(connection.Observations, item =>
            Assert.Contains("go_to", item.Runtime.CapabilityKeys));

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task CameraProtocolDiscoveryPublishesCameraSourceAndDefinition()
    {
        var transport = new FakeTransport();
        var definitions = new EntityStore<string, MavlinkCameraDefinitionRecord>(item => item.Id, StringComparer.Ordinal);
        var connection = CreateConnection(transport, cameraDefinitions: definitions);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(CameraHeartbeat(1, 100));
        transport.Emit(CameraInformation(1, 100));

        var source = Assert.Single(connection.LiveSnapshot.CameraSources);
        Assert.Equal("mavlink:1:100", source.Id);
        Assert.Contains("Acme", source.Name);
        Assert.True(source.SupportsPhoto);
        Assert.True(source.SupportsVideo);
        Assert.Contains("camera_photo", connection.Observations[0].Runtime.CapabilityKeys);
        Assert.Contains("camera_video", connection.Observations[0].Runtime.CapabilityKeys);
        var definition = Assert.Single(definitions.Items);
        Assert.Equal("Acme", definition.VendorName);
        Assert.Equal("SurveyCam", definition.ModelName);
        Assert.Equal("https://example.invalid/survey.xml", definition.DefinitionUri);

        await connection.DisposeAsync();
        Assert.Empty(definitions.Items);
    }

    [Fact]
    public async Task StandaloneCameraActionsTargetDiscoveredCameraAndGimbalSetpointsAcquireManagerAndUseCommand()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(CameraHeartbeat(1, 100));
        transport.Emit(CameraInformation(1, 100) with
        {
            Fields = new Dictionary<string, object>
            {
                ["vendor_name"] = "Acme",
                ["model_name"] = "SurveyCam",
                ["flags"] = (uint)3
            }
        });
        transport.Emit(CameraHeartbeat(1, MavlinkValues.MavCompIdGimbal) with
        {
            Fields = new Dictionary<string, object>
            {
                ["type"] = MavlinkValues.MavTypeGimbal,
                ["autopilot"] = MavlinkValues.MavAutopilotInvalid,
                ["base_mode"] = (byte)0,
                ["custom_mode"] = (uint)0,
                ["system_status"] = MavlinkValues.MavStateActive
            }
        });
        transport.Emit(GimbalManagerInformation(1, MavlinkValues.MavCompIdAutopilot1, MavlinkValues.MavCompIdGimbal));
        transport.Emit(GimbalDeviceAttitudeStatus(1, MavlinkValues.MavCompIdGimbal, MavlinkValues.MavCompIdGimbal));

        var capability = connection.GetCameraCapabilities("mavlink:mavlink:1");
        Assert.True(capability.HasGimbal);
        Assert.True(capability.SupportsRoll);
        var telemetry = Assert.Single(connection.LiveSnapshot.Telemetry);
        Assert.Equal(0d, telemetry.GimbalPitchDegrees);
        Assert.Equal(0d, telemetry.GimbalYawDegrees);
        Assert.Equal(0d, telemetry.GimbalRollDegrees);

        var photoTask = connection.SendCameraActionAsync(
            "mavlink:mavlink:1",
            "mavlink:1:100",
            FlightMissionCameraAction.PhotoOnce(),
            TestContext.Current.CancellationToken);
        await Task.Delay(10, TestContext.Current.CancellationToken);
        transport.Emit(CommandAck(1, MavlinkCommandIds.ImageStartCapture, MavlinkValues.MavResultAccepted, 100));
        var photo = await photoTask;

        var gimbalTask = connection.SendCameraActionAsync(
            "mavlink:mavlink:1",
            null,
            FlightMissionCameraAction.SetGimbal(0, 0),
            TestContext.Current.CancellationToken);
        await Task.Delay(10, TestContext.Current.CancellationToken);
        transport.Emit(CommandAck(1, MavlinkCommandIds.DoGimbalManagerConfigure, MavlinkValues.MavResultAccepted));
        await Task.Delay(10, TestContext.Current.CancellationToken);
        transport.Emit(CommandAck(1, MavlinkCommandIds.DoGimbalManagerPitchYaw, MavlinkValues.MavResultAccepted));
        var gimbal = await gimbalTask;

        Assert.True(photo.Accepted, photo.Message);
        Assert.Equal(MavlinkCommandIds.ImageStartCapture, photo.MavlinkCommandId);
        Assert.True(gimbal.Accepted);
        Assert.Equal(MavlinkCommandIds.DoGimbalManagerPitchYaw, gimbal.MavlinkCommandId);
        Assert.Contains(transport.SentPayloads, payload => payload.SequenceEqual([(byte)2]));

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task UdpBootstrapPeer_ReceivesInitialGcsHeartbeatBeforeVehicleDiscovery()
    {
        var transport = new FakeTransport();
        var connection = new MavlinkConnection(
            new ConnectionDefinition(
                "mavlink-bootstrap",
                "PX4 Docker SITL",
                "udp-listen://0.0.0.0:14550?bootstrap=127.0.0.1:18571",
                ConnectionMode.Mavlink,
                Mavlink: new MavlinkConnectionOptions()),
            transport,
            transport.Codec,
            [new Px4MavlinkAutopilotAdapter()],
            new EntityStore<string, OperationalCommandRecord>(item => item.Id, StringComparer.Ordinal),
            new ImmediateDispatcher(),
            new MavlinkConnectionRegistry(),
            NullLogger<MavlinkConnection>.Instance,
            TimeSpan.FromSeconds(1),
            new MavlinkTransportRoute("127.0.0.1:18571", new IPEndPoint(IPAddress.Loopback, 18571)));
        transport.OnSend = payload =>
        {
            if (payload is [1]) transport.Emit(Heartbeat(1));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);

        Assert.Contains([1], transport.SentPayloads);
        Assert.Contains(transport.SentRoutes, route => route.NativeRoute is IPEndPoint endpoint &&
            endpoint.Address.Equals(IPAddress.Loopback) && endpoint.Port == 18571);
        await connection.DisposeAsync();
    }

    [Theory]
    [InlineData("udp-listen://0.0.0.0:14550?bootstrap=127.0.0.1:18571", "127.0.0.1", 18571)]
    [InlineData("udp-listen://0.0.0.0:14550", null, 0)]
    public void UdpBootstrapPeer_ParsesOnlyExplicitBootstrapEndpoint(string target, string? address, int port)
    {
        var endpoint = MavlinkConnectionProvider.ParseUdpBootstrapPeer(target);

        if (address is null)
        {
            Assert.Null(endpoint);
            return;
        }
        Assert.NotNull(endpoint);
        Assert.Equal(IPAddress.Parse(address), endpoint.Address);
        Assert.Equal(port, endpoint.Port);
    }

    [Fact]
    public async Task HeartbeatAlone_ProjectsLimitedVehicleDiagnostics()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));

        await connection.ConnectAsync(
            ConnectionCredentials.Empty,
            false,
            TestContext.Current.CancellationToken);

        var diagnostics = Assert.Single(connection.LiveSnapshot.VehicleDiagnostics);
        Assert.Equal(VehicleDiagnosticStatus.Limited, diagnostics.OverallStatus);
        Assert.NotEqual(VehicleDiagnosticStatus.Ready, diagnostics.ArmReadiness);
        Assert.NotEqual(VehicleDiagnosticStatus.Ready, diagnostics.NavigationReadiness);
        Assert.Equal("Limited", Assert.Single(connection.Observations).Vehicle!.Health);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task MissionUpload_RespondsToRequestedItemsAndTracksReachedProgress()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        transport.OnSend = payload =>
        {
            if (payload.SequenceEqual(new byte[] { 10 })) transport.Emit(MissionRequest(1, 0));
            if (payload.SequenceEqual(new byte[] { 11 })) transport.Emit(MissionAck(1, 0));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var upload = await connection.UploadMissionAsync(
            "mavlink:mavlink:1",
            [new MavlinkMissionItem(0, MavlinkCommandIds.NavTakeoff, 6, 0, 0, 20)],
            TestContext.Current.CancellationToken);

        Assert.True(upload.Succeeded, upload.Summary);
        Assert.Equal(new byte[] { 10 }, transport.SentPayloads[^2]);
        Assert.Equal(new byte[] { 11 }, transport.SentPayloads[^1]);

        transport.Emit(MissionItemReached(1, 0));
        Assert.True(connection.TryGetMissionProgress("mavlink:mavlink:1", out var index, out var updated));
        Assert.Equal(0, index);
        Assert.NotEqual(DateTimeOffset.MinValue, updated);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task MissionStart_UsesSetModeAndConfirmsMissionHeartbeat()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        transport.OnSend = payload =>
        {
            if (payload is [5])
                transport.Emit(Heartbeat(1, customMode: MavlinkValues.Px4AutoMissionCustomMode));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.SetMissionModeAsync(
            "mavlink:mavlink:1",
            paused: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Summary);
        Assert.Contains(transport.SentPayloads, payload => payload is [15]);
        Assert.Contains(transport.SentPayloads, payload => payload is [5]);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Px4MissionProgress_ReportsRcManualModeAsInterrupted()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(Heartbeat(1, customMode: 1u << 16));

        var executor = new Px4MissionExecutor(new SingleConnectionRegistry(connection));
        Assert.True(executor.TryGetProgress(
            connection.Definition.Id,
            "mavlink:mavlink:1",
            out var progress));
        Assert.Equal(FlightMissionExecutionState.Interrupted, progress.State);
        Assert.Contains("Manual", progress.Summary, StringComparison.OrdinalIgnoreCase);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Px4MissionProgress_ReportsTelemetryFailsafeAsDistinctState()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        transport.OnSend = payload =>
        {
            if (payload.SequenceEqual(new byte[] { 10 })) transport.Emit(MissionRequest(1, 0));
            if (payload.SequenceEqual(new byte[] { 11 })) transport.Emit(MissionAck(1, 0));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var executor = new Px4MissionExecutor(new SingleConnectionRegistry(connection));
        var artifact = new FlightMissionExecutionArtifact(
            "failsafe-mission",
            "PX4",
            [new FlightMissionCompiledItem(0, "takeoff", FlightMissionStepKind.Takeoff, null, 20, 5)],
            "test-hash");
        var upload = await executor.UploadAsync(
            connection.Definition.Id,
            "mavlink:mavlink:1",
            artifact,
            [new MavlinkMissionItem(0, MavlinkCommandIds.NavTakeoff, 6, 0, 0, 20)],
            TestContext.Current.CancellationToken);

        Assert.True(upload.Succeeded, upload.Summary);
        transport.Emit(StatusText(1, "Failsafe activated: entering Hold for 5 seconds"));

        Assert.True(executor.TryGetProgress(
            connection.Definition.Id,
            "mavlink:mavlink:1",
            out var progress));
        Assert.Equal(FlightMissionExecutionState.Failsafe, progress.State);
        Assert.Contains("Failsafe activated", progress.Summary, StringComparison.Ordinal);

        await connection.DisposeAsync();
    }

    [Theory]
    [InlineData(MavlinkAutopilotProfile.Px4, MavlinkValues.MavAutopilotPx4, MavlinkValues.Px4AutoLoiterCustomMode)]
    [InlineData(MavlinkAutopilotProfile.ArduPilot, MavlinkValues.MavAutopilotArduPilot, 4u)]
    public async Task VehicleFailsafeStatus_FailsActiveCommandAndSurfacesGenericBlocker(
        MavlinkAutopilotProfile profile,
        byte mavAutopilot,
        uint customMode)
    {
        var transport = new FakeTransport();
        var commands = new EntityStore<string, OperationalCommandRecord>(item => item.Id, StringComparer.Ordinal);
        var connection = CreateConnection(transport, autopilot: profile, commands: commands);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(1, autopilot: mavAutopilot, customMode: customMode));
            transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 10));
        };
        transport.OnSend = payload =>
        {
            if (payload is [2] or [9])
                transport.Emit(CommandAck(1, MavlinkCommandIds.DoReposition, MavlinkValues.MavResultAccepted));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        commands.Upsert(new OperationalCommandRecord(
            "failsafe-go-to",
            "GoTo",
            "Vehicle",
            "mavlink:mavlink:1",
            "mavlink",
            OperationalCommandState.InProgress,
            "Go To",
            "Go To pending",
            "correlation",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow));

        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "failsafe-go-to",
                "correlation",
                "idempotency",
                OperatorCommandKind.GoTo,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "test",
                false,
                DateTimeOffset.UtcNow,
                Parameters: OperatorCommandParameters.GlobalGoTo(43.701, -79.401, 510, 2)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(OperationalCommandState.InProgress, result.State);

        transport.Emit(StatusText(1, "Failsafe activated: entering Hold for 5 seconds", severity: 6));
        transport.Emit(GlobalPosition(1, 43.701, -79.401, 510, 10));

        var command = Assert.Single(commands.Items);
        Assert.Equal(OperationalCommandState.Failed, command.State);
        Assert.Equal("VEHICLE_FAILSAFE", command.Reason);
        Assert.Contains("vehicle reported a failsafe", command.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(profile.ToString(), command.Message, StringComparison.OrdinalIgnoreCase);

        var diagnostics = Assert.Single(connection.LiveSnapshot.VehicleDiagnostics);
        var failsafe = Assert.Single(diagnostics.Blockers.Where(item => item.Code == "VEHICLE_FAILSAFE"));
        Assert.Contains("Vehicle reported an active failsafe", failsafe.Detail, StringComparison.Ordinal);
        var message = Assert.Single(diagnostics.RecentMessages.Where(item => item.Source == "Vehicle safety"));
        Assert.Contains("Failsafe reported by vehicle", message.Text, StringComparison.Ordinal);

        transport.Emit(StatusText(1, "Failsafe cleared", severity: 6));
        Assert.DoesNotContain(connection.LiveSnapshot.VehicleDiagnostics.Single().Checks,
            item => item.Code == "VEHICLE_FAILSAFE");

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task PreArmFailsafeWarning_DoesNotMarkVehicleFailsafeActive()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () => transport.Emit(Heartbeat(
            1,
            autopilot: MavlinkValues.MavAutopilotArduPilot,
            customMode: 4));

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.Emit(StatusText(1, "PreArm: Radio failsafe on"));

        var diagnostics = Assert.Single(connection.LiveSnapshot.VehicleDiagnostics);
        Assert.DoesNotContain(diagnostics.Checks, item => item.Code == "VEHICLE_FAILSAFE");

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotMissionStart_ConfirmsAutoThenSendsMissionStartCommand()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () => transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot, customMode: MavlinkValues.ArduPilotLoiterCustomMode));
        transport.OnSend = payload =>
        {
            if (payload is [5])
                transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot, customMode: MavlinkValues.ArduPilotAutoCustomMode));
            else if (payload is [2])
                transport.Emit(CommandAck(1, MavlinkCommandIds.MissionStart, MavlinkValues.MavResultAccepted));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.SetMissionModeAsync(
            "mavlink:mavlink:1",
            paused: false,
            restartFromBeginning: true,
            sendMissionStartCommand: true,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Summary);
        Assert.Contains(transport.SentPayloads, payload => payload is [15]);
        Assert.Contains(transport.SentPayloads, payload => payload is [5]);
        Assert.Contains(transport.SentPayloads, payload => payload is [2]);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotMissionUpload_UsesSharedMissionTransferAndReportsReadableAck()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () => transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot));
        transport.OnSend = payload =>
        {
            if (payload is [10]) transport.Emit(new MavlinkPacket(2, 2, 1, MavlinkValues.MavCompIdAutopilot1, MavlinkMessageIds.MissionRequest,
                new Dictionary<string, object> { ["seq"] = (ushort)0 }, DateTimeOffset.UtcNow));
            if (payload is [11]) transport.Emit(MissionAck(1, 0));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.UploadMissionAsync(
            "mavlink:mavlink:1",
            [new MavlinkMissionItem(0, MavlinkCommandIds.NavTakeoff, 6, 0, 0, 20)],
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Summary);
        Assert.Contains("Uploaded 1 mission items", result.Summary);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task StaleTelemetryCancelsActiveMovementAndRecordsSafetyReason()
    {
        var transport = new FakeTransport();
        var commands = new EntityStore<string, OperationalCommandRecord>(item => item.Id, StringComparer.Ordinal);
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot,
            commands: commands);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(
                1,
                autopilot: MavlinkValues.MavAutopilotArduPilot,
                customMode: 4));
            transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 10));
        };
        transport.OnSend = payload =>
        {
            if (payload is [9])
                transport.Emit(CommandAck(1, MavlinkCommandIds.DoReposition, MavlinkValues.MavResultAccepted));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        commands.Upsert(new OperationalCommandRecord(
            "stale-go-to",
            "GoTo",
            "Vehicle",
            "mavlink:mavlink:1",
            "mavlink",
            OperationalCommandState.InProgress,
            "Go To",
            "Go To pending",
            "correlation",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow));

        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "stale-go-to",
                "correlation",
                "idempotency",
                OperatorCommandKind.GoTo,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "test",
                false,
                DateTimeOffset.UtcNow,
                Parameters: OperatorCommandParameters.GlobalGoTo(43.7001, -79.4001, 510, 2)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Accepted, result.Message);
        connection.EvaluateFreshness(
            DateTimeOffset.UtcNow.AddSeconds(4),
            TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(10));

        var command = Assert.Single(commands.Items);
        Assert.Equal(OperationalCommandState.Cancelled, command.State);
        Assert.Equal("MAVLINK_TELEMETRY_LOSS", command.Reason);
        Assert.Contains("telemetry is stale", command.Message, StringComparison.OrdinalIgnoreCase);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task MissionTransfer_IgnoresRequestsFromTheWrongComponent()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        transport.OnSend = payload =>
        {
            if (payload is [10])
            {
                transport.Emit(new MavlinkPacket(
                    2,
                    2,
                    1,
                    42,
                    MavlinkMessageIds.MissionRequestInt,
                    new Dictionary<string, object> { ["seq"] = (ushort)0 },
                    DateTimeOffset.UtcNow));
            }
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.UploadMissionAsync(
            "mavlink:mavlink:1",
            [new MavlinkMissionItem(0, MavlinkCommandIds.NavTakeoff, 6, 0, 0, 20)],
            cancellation.Token));

        Assert.DoesNotContain(transport.SentPayloads, payload => payload is [11]);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotLivePreArmStatusTextBecomesAReadinessBlocker()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot));
            transport.Emit(StatusText(1, "PreArm: GPS not healthy"));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);

        var diagnostics = Assert.Single(connection.LiveSnapshot.VehicleDiagnostics);
        var blocker = Assert.Single(diagnostics.Blockers, item => item.Code.Contains("PREARM", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("PreArm: GPS not healthy", blocker.Detail);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotReceiverBlockerDoesNotClearUntilReceiverEvidenceIsValid()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot));
            transport.Emit(StatusText(1, "PreArm: Radio failsafe on"));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);

        transport.Emit(RcChannels(1, 0, ushort.MaxValue));
        Assert.Contains(connection.LiveSnapshot.VehicleDiagnostics,
            diagnostics => diagnostics.Blockers.Any(item => item.Detail == "PreArm: Radio failsafe on"));

        transport.Emit(RcChannels(1, 80, 1500, 1500));
        Assert.DoesNotContain(connection.LiveSnapshot.VehicleDiagnostics,
            diagnostics => diagnostics.Blockers.Any(item => item.Detail == "PreArm: Radio failsafe on"));

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotReceiverBlockerDoesNotClearWhenChannelRssiIsUnknown()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot));
            transport.Emit(StatusText(1, "PreArm: Radio failsafe on"));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);

        transport.Emit(RcChannels(1, 0, 1500, 1500));

        Assert.Contains(connection.LiveSnapshot.VehicleDiagnostics,
            diagnostics => diagnostics.Blockers.Any(item => item.Detail == "PreArm: Radio failsafe on"));

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotFailedArmAckUsesFreshPreArmStatusTextInsteadOfResultParam2()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () => transport.Emit(Heartbeat(
            1,
            autopilot: MavlinkValues.MavAutopilotArduPilot,
            customMode: MavlinkValues.ArduPilotGuidedCustomMode));
        transport.OnSend = payload =>
        {
            if (payload is [2])
            {
                transport.Emit(CommandAck(1, MavlinkCommandIds.ComponentArmDisarm, MavlinkValues.MavResultFailed));
                transport.Emit(StatusText(1, "PreArm: GPS not healthy"));
            }
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "arm-command",
                "correlation",
                "idempotency",
                OperatorCommandKind.Arm,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "test",
                false,
                DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        Assert.False(result.Accepted);
        Assert.Contains("ArduPilot rejected Arm: PreArm: GPS not healthy", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed (0)", result.Message, StringComparison.OrdinalIgnoreCase);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotFailedArmAckWithoutStatusTextIncludesModeContext()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () => transport.Emit(Heartbeat(
            1,
            autopilot: MavlinkValues.MavAutopilotArduPilot,
            customMode: MavlinkValues.ArduPilotLandCustomMode));
        transport.OnSend = payload =>
        {
            if (payload is [5] && transport.Codec.LastCustomMode == MavlinkValues.ArduPilotGuidedCustomMode)
            {
                transport.Emit(Heartbeat(
                    1,
                    autopilot: MavlinkValues.MavAutopilotArduPilot,
                    customMode: MavlinkValues.ArduPilotGuidedCustomMode));
            }
            else if (payload is [2])
                transport.Emit(CommandAck(1, MavlinkCommandIds.ComponentArmDisarm, MavlinkValues.MavResultFailed));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "arm-command",
                "correlation",
                "idempotency",
                OperatorCommandKind.Arm,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "test",
                false,
                DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        Assert.False(result.Accepted);
        Assert.Contains("MAV_RESULT_FAILED", result.Message, StringComparison.Ordinal);
        Assert.Contains("No vehicle status reason was reported", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed (0)", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(connection.LiveSnapshot.VehicleDiagnostics,
            diagnostics => diagnostics.OverallStatus == VehicleDiagnosticStatus.Blocked);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotArmFromLandedOrStabilizeModeEntersGuidedBeforeArm()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(
                1,
                autopilot: MavlinkValues.MavAutopilotArduPilot,
                customMode: MavlinkValues.ArduPilotLandCustomMode));
            transport.Emit(ExtendedSystemState(1, MavlinkValues.MavLandedStateOnGround));
        };
        var guidedConfirmed = false;
        transport.OnSend = payload =>
        {
            if (payload is [5] && transport.Codec.LastCustomMode == MavlinkValues.ArduPilotGuidedCustomMode)
            {
                guidedConfirmed = true;
                transport.Emit(Heartbeat(
                    1,
                    autopilot: MavlinkValues.MavAutopilotArduPilot,
                    customMode: MavlinkValues.ArduPilotGuidedCustomMode));
            }
            else if (payload is [2] && guidedConfirmed)
            {
                transport.Emit(CommandAck(1, MavlinkCommandIds.ComponentArmDisarm, MavlinkValues.MavResultAccepted));
                transport.Emit(Heartbeat(
                    1,
                    autopilot: MavlinkValues.MavAutopilotArduPilot,
                    baseMode: MavlinkValues.MavModeFlagCustomModeEnabled | MavlinkValues.MavModeFlagSafetyArmed,
                    customMode: MavlinkValues.ArduPilotGuidedCustomMode));
            }
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "arm-command",
                "correlation",
                "idempotency",
                OperatorCommandKind.Arm,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "test",
                false,
                DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        Assert.True(result.Accepted, result.Message);
        var modeIndex = transport.SentPayloads.FindIndex(payload => payload is [5]);
        var armIndex = transport.SentPayloads.FindIndex(modeIndex + 1, payload => payload is [2]);
        Assert.True(modeIndex >= 0, "The Arm request did not enter ArduPilot Guided mode.");
        Assert.True(armIndex > modeIndex, "ArduPilot Arm was sent before Guided mode confirmation.");
        Assert.Equal(MavlinkValues.ArduPilotGuidedCustomMode, transport.Codec.LastCustomMode);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotGlobalMovementConfirmsGuidedBeforeDispatch()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot, customMode: 5));
            transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 10));
        };
        transport.OnSend = payload =>
        {
            if (payload is [5])
            {
                transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot, customMode: 4));
            }
            else if (payload is [9])
            {
                transport.Emit(CommandAck(1, MavlinkCommandIds.DoReposition, MavlinkValues.MavResultAccepted));
            }
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "command",
                "correlation",
                "idempotency",
                OperatorCommandKind.GoTo,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "test",
                false,
                DateTimeOffset.UtcNow,
                Parameters: OperatorCommandParameters.GlobalGoTo(43.7001, -79.4001, 510, 2)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Accepted, result.Message);
        Assert.Contains(transport.SentPayloads, payload => payload is [5]);
        Assert.Contains(transport.SentPayloads, payload => payload is [9]);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotFormation_StreamsGlobalRelativeTargets_AndReleasesToStableBrake()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () =>
        {
            transport.Emit(Heartbeat(
                1,
                autopilot: MavlinkValues.MavAutopilotArduPilot,
                baseMode: MavlinkValues.MavModeFlagCustomModeEnabled | MavlinkValues.MavModeFlagSafetyArmed,
                customMode: MavlinkValues.ArduPilotLoiterCustomMode));
            transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 10));
        };
        transport.OnSend = payload =>
        {
            if (payload is [5])
            {
                var mode = transport.Codec.LastCustomMode;
                transport.Emit(Heartbeat(
                    1,
                    autopilot: MavlinkValues.MavAutopilotArduPilot,
                    baseMode: MavlinkValues.MavModeFlagCustomModeEnabled | MavlinkValues.MavModeFlagSafetyArmed,
                    customMode: mode));
            }

            // Feed fresh position samples while the session is active and
            // while Brake stability is being confirmed on release.
            if (payload is [18])
                transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 10));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var begin = await connection.BeginArduPilotFormationControlAsync(
            "mavlink:mavlink:1",
            "formation-1",
            new ArduPilotFormationSetpoint(43.7001, -79.4001, 12, 1.5f, -0.5f, 0.25f),
            TestContext.Current.CancellationToken);

        Assert.True(begin.Accepted, begin.Message);
        Assert.Equal("Guided active", begin.State);
        await Task.Delay(180, TestContext.Current.CancellationToken);
        Assert.True(transport.SentPayloads.Count(payload => payload is [18]) >= 2);

        var updatesBefore = transport.SentPayloads.Count(payload => payload is [18]);
        var updated = await connection.UpdateArduPilotFormationControlAsync(
            "mavlink:mavlink:1",
            "formation-1",
            new ArduPilotFormationSetpoint(43.7002, -79.4002, 14, 0, 0, 0),
            TestContext.Current.CancellationToken);
        Assert.True(updated.Accepted, updated.Message);
        await Task.Delay(140, TestContext.Current.CancellationToken);
        Assert.True(transport.SentPayloads.Count(payload => payload is [18]) > updatesBefore);
        Assert.Equal(4u, transport.Codec.LastCustomMode);

        var stopped = await connection.StopArduPilotFormationControlAsync(
            "mavlink:mavlink:1",
            "formation-1",
            "Formation released.",
            TestContext.Current.CancellationToken);
        Assert.True(stopped.Accepted, stopped.Message);
        Assert.Equal("Holding", stopped.State);
        Assert.Equal(MavlinkValues.ArduPilotBrakeCustomMode, transport.Codec.LastCustomMode);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotHoldWaitsForStablePositionAndAltitudeTelemetry()
    {
        var transport = new FakeTransport();
        var commands = new EntityStore<string, OperationalCommandRecord>(item => item.Id, StringComparer.Ordinal);
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot,
            commands: commands);
        transport.OnOpen = () =>
            transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot, customMode: 4));
        transport.OnSend = payload =>
        {
            if (payload is [5] && transport.Codec.LastCustomMode == MavlinkValues.ArduPilotBrakeCustomMode)
            {
                transport.Emit(Heartbeat(1, autopilot: MavlinkValues.MavAutopilotArduPilot, customMode: MavlinkValues.ArduPilotBrakeCustomMode));
            }
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var command = new OperatorCommandRequest(
            "hold-command",
            "correlation",
            "idempotency",
            OperatorCommandKind.Hold,
            new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
            "test",
            false,
            DateTimeOffset.UtcNow);
        commands.Upsert(new OperationalCommandRecord(
            "hold-command",
            "Hold",
            "Vehicle",
            "mavlink:mavlink:1",
            "mavlink",
            OperationalCommandState.InProgress,
            "Hold",
            "Hold pending",
            "correlation",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow));

        var result = await connection.SendOperatorCommandAsync(command, TestContext.Current.CancellationToken);
        Assert.True(result.Accepted, result.Message);
        Assert.Equal(OperationalCommandState.InProgress, result.State);

        transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 10));
        Assert.Equal(OperationalCommandState.InProgress, commands.Items.Single().State);

        await Task.Delay(1100, TestContext.Current.CancellationToken);
        transport.Emit(GlobalPosition(1, 43.700001, -79.400001, 500, 10));

        Assert.Equal(OperationalCommandState.Succeeded, commands.Items.Single().State);
        Assert.Contains("telemetry confirmed", commands.Items.Single().Message, StringComparison.OrdinalIgnoreCase);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArmRequiresPostDispatchArmedHeartbeatBeforeCompletion()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () =>
            transport.Emit(Heartbeat(
                1,
                autopilot: MavlinkValues.MavAutopilotArduPilot,
                customMode: MavlinkValues.ArduPilotGuidedCustomMode));
        transport.OnSend = payload =>
        {
            if (payload is [2])
                transport.Emit(CommandAck(1, MavlinkCommandIds.ComponentArmDisarm, MavlinkValues.MavResultAccepted));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var result = await connection.SendOperatorCommandAsync(
            new OperatorCommandRequest(
                "arm-command",
                "correlation",
                "idempotency",
                OperatorCommandKind.Arm,
                new OperatorCommandTarget("mavlink", "mavlink:mavlink:1", null, DateTimeOffset.UtcNow),
                "test",
                false,
                DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(OperationalCommandState.InProgress, result.State);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task MissionResume_DoesNotResetCurrentItem()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        transport.OnSend = payload =>
        {
            if (payload is [5])
                transport.Emit(Heartbeat(1, customMode: MavlinkValues.Px4AutoMissionCustomMode));
        };

        await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        transport.SentPayloads.Clear();
        var result = await connection.SetMissionModeAsync(
            "mavlink:mavlink:1",
            paused: false,
            restartFromBeginning: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Summary);
        Assert.DoesNotContain(transport.SentPayloads, payload => payload is [15]);
        Assert.Contains(transport.SentPayloads, payload => payload is [5]);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task UnsupportedHeartbeat_DoesNotCompleteConnection()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(
            1,
            mavType: 1,
            autopilot: MavlinkValues.MavAutopilotPx4));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.ConnectAsync(
            ConnectionCredentials.Empty,
            false,
            new CancellationTokenSource(TimeSpan.FromMilliseconds(50)).Token));

        Assert.Single(connection.Observations);
        Assert.NotEqual(AvailabilityState.Online, connection.State);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task CancelledHeartbeatWait_ClosesSessionAndAllowsFreshReconnect()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);

        using (var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.ConnectAsync(
                ConnectionCredentials.Empty,
                reconnecting: false,
                timeout.Token));
        }

        Assert.False(transport.IsOpen);
        Assert.Equal(1, transport.OpenCount);

        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        await connection.ConnectAsync(
            ConnectionCredentials.Empty,
            reconnecting: true,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, transport.OpenCount);
        Assert.Equal(AvailabilityState.Online, connection.State);
        Assert.Single(connection.Observations);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Px4ManualControl_PrimesInputAndRequiresPx4ManualInputConfirmation()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        transport.OnSend = payload =>
        {
            if (payload is [7])
            {
                transport.Emit(ParameterValue(1, "COM_RC_IN_MODE", 3, 6, 0, 1));
            }
            else if (payload is [5])
            {
                transport.Emit(Heartbeat(
                    1,
                    baseMode: MavlinkValues.MavModeFlagCustomModeEnabled | MavlinkValues.MavModeFlagManualInputEnabled,
                    customMode: MavlinkValues.Px4PositionCustomMode));
            }
        };

        var observation = await connection.ConnectAsync(
            ConnectionCredentials.Empty,
            false,
            TestContext.Current.CancellationToken);
        var vehicleId = observation.Vehicle!.VehicleId;

        var begin = await connection.BeginManualControlAsync(vehicleId, TestContext.Current.CancellationToken);
        Assert.True(begin.Accepted, begin.Message);

        var streamed = await connection.SendManualControlAsync(
            vehicleId,
            ManualControlSetpoint.Neutral(DateTimeOffset.UtcNow),
            new ManualControlProfile(),
            TestContext.Current.CancellationToken);
        Assert.True(streamed.Accepted, streamed.Message);

        var released = await connection.EndManualControlAsync(vehicleId, TestContext.Current.CancellationToken);
        Assert.True(released.Accepted, released.Message);

        Assert.Contains([5], transport.SentPayloads);
        Assert.True(transport.SentPayloads.Count(payload => payload is [4]) >= 8);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Px4ManualControl_RejectsWhenPx4IsConfiguredForRcOnlyInput()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        transport.OnSend = payload =>
        {
            if (payload is [7])
                transport.Emit(ParameterValue(1, "COM_RC_IN_MODE", 0, 6, 0, 1));
        };

        var observation = await connection.ConnectAsync(
            ConnectionCredentials.Empty,
            false,
            TestContext.Current.CancellationToken);

        var result = await connection.BeginManualControlAsync(
            observation.Vehicle!.VehicleId,
            TestContext.Current.CancellationToken);

        Assert.False(result.Accepted);
        Assert.Contains("RC-only", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain([5], transport.SentPayloads);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Px4ManualControl_RejectsWhenPx4DoesNotConfirmMavlinkManualInput()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        transport.OnSend = payload =>
        {
            if (payload is [7])
                transport.Emit(ParameterValue(1, "COM_RC_IN_MODE", 3, 6, 0, 1));
        };

        var observation = await connection.ConnectAsync(
            ConnectionCredentials.Empty,
            false,
            TestContext.Current.CancellationToken);

        var result = await connection.BeginManualControlAsync(
            observation.Vehicle!.VehicleId,
            TestContext.Current.CancellationToken);

        Assert.False(result.Accepted);
        Assert.Contains("did not enable MAVLink manual input", result.Message, StringComparison.Ordinal);
        Assert.Contains(transport.SentPayloads, payload => payload is [5]);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotManualControl_UsesNativeManualControlStreamAndSafeRelease()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () => transport.Emit(Heartbeat(
            1,
            autopilot: MavlinkValues.MavAutopilotArduPilot,
            customMode: 0)); // Stabilize: no GPS is required.
        transport.OnOpen += () => transport.Emit(GlobalPosition(1, 43.7, -79.4, 500, 10));
        transport.OnSend = payload =>
        {
            if (payload is [7])
            {
                // The fake codec does not preserve the requested name, so
                // provide all three optional admission values on every read.
                transport.Emit(ParameterValue(1, "MAV_GCS_SYSID", 255, 6, 0, 1));
                transport.Emit(ParameterValue(1, "MAV_OPTIONS", 1, 6, 0, 1));
                transport.Emit(ParameterValue(1, "RC_OPTIONS", 0, 6, 0, 1));
            }
            else if (payload is [5])
            {
                transport.Emit(Heartbeat(
                    1,
                    autopilot: MavlinkValues.MavAutopilotArduPilot,
                    customMode: 5)); // Loiter safe-release confirmation.
            }
        };

        var observation = await connection.ConnectAsync(
            ConnectionCredentials.Empty,
            false,
            TestContext.Current.CancellationToken);
        var vehicleId = observation.Vehicle!.VehicleId;

        var begin = await connection.BeginManualControlAsync(vehicleId, TestContext.Current.CancellationToken);
        Assert.True(begin.Accepted, begin.Message);
        await Task.Delay(150, TestContext.Current.CancellationToken);

        Assert.True(connection.TryGetManualControlStatus(vehicleId, out var status));
        Assert.Equal("Stabilize", status.Mode);
        Assert.Equal(ManualControlModeClass.GpsIndependent, status.ModeClass);
        Assert.True(status.ParameterAdmissionVerified);
        Assert.True(status.StreamRateHertz >= 10, $"Expected a live 20 Hz stream, got {status.StreamRateHertz:0.0} Hz.");
        Assert.Contains(transport.SentPayloads, payload => payload is [4]);

        var sent = await connection.SendManualControlAsync(
            vehicleId,
            new ManualControlSetpoint(250, -100, 300, 50, true, DateTimeOffset.UtcNow),
            new ManualControlProfile(),
            TestContext.Current.CancellationToken);
        Assert.True(sent.Accepted, sent.Message);

        var released = await connection.EndManualControlAsync(vehicleId, TestContext.Current.CancellationToken);
        Assert.True(released.Accepted, released.Message);
        Assert.Contains(transport.SentPayloads, payload => payload is [5]);
        Assert.True(transport.SentPayloads.Count(payload => payload is [4]) >= 8);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ArduPilotManualControl_RejectsAutomatedModesWithoutStartingAStream()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(
            transport,
            adapters: [new ArduPilotMavlinkAutopilotAdapter()],
            autopilot: MavlinkAutopilotProfile.ArduPilot);
        transport.OnOpen = () => transport.Emit(Heartbeat(
            1,
            autopilot: MavlinkValues.MavAutopilotArduPilot,
            customMode: 4)); // Guided is automated guidance, not pilot input.

        var observation = await connection.ConnectAsync(
            ConnectionCredentials.Empty,
            false,
            TestContext.Current.CancellationToken);
        var result = await connection.BeginManualControlAsync(
            observation.Vehicle!.VehicleId,
            TestContext.Current.CancellationToken);

        Assert.False(result.Accepted);
        Assert.Contains("compatible mode", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(transport.SentPayloads, payload => payload is [4]);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ParameterDownload_CollectsParamValuesAfterRequestList()
    {
        var transport = new FakeTransport();
        var connection = CreateConnection(transport);
        transport.OnOpen = () => transport.Emit(Heartbeat(1));
        transport.OnSend = payload =>
        {
            if (payload.Length > 0 && payload[0] == 6)
            {
                transport.Emit(ParameterValue(1, "MPC_XY_VEL_MAX", 12.5f, 9, 0, 2));
                transport.Emit(ParameterValue(1, "MPC_Z_VEL_MAX_UP", 3f, 9, 1, 2));
            }
        };

        var observation = await connection.ConnectAsync(ConnectionCredentials.Empty, false, TestContext.Current.CancellationToken);
        var document = await connection.DownloadParametersAsync(observation.Vehicle!.VehicleId, TestContext.Current.CancellationToken);

        Assert.Equal(["MPC_XY_VEL_MAX", "MPC_Z_VEL_MAX_UP"], document.Parameters.Select(item => item.Name).ToArray());
        Assert.Equal("12.5", document.Parameters[0].Value);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task SerialRadioWithoutHeartbeat_RemainsOpenAndDegraded()
    {
        var transport = new FakeTransport { KeepOpenWithoutHeartbeat = true };
        var connection = CreateConnection(transport, TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAsync<TimeoutException>(() => connection.ConnectAsync(
            ConnectionCredentials.Empty,
            false,
            TestContext.Current.CancellationToken));

        Assert.True(transport.IsOpen);
        Assert.Equal(AvailabilityState.Degraded, connection.State);
        Assert.Contains("no PX4 MAVLink heartbeat", connection.LastError, StringComparison.OrdinalIgnoreCase);
        connection.EvaluateFreshness(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));
        Assert.Equal(AvailabilityState.Degraded, connection.State);
        Assert.Single(connection.LiveSnapshot.Links);
        await connection.DisposeAsync();
    }

    private static MavlinkConnection CreateConnection(
        FakeTransport transport,
        TimeSpan? heartbeatTimeout = null,
        IReadOnlyList<IMavlinkAutopilotAdapter>? adapters = null,
        MavlinkAutopilotProfile autopilot = MavlinkAutopilotProfile.Px4,
        IEntityStore<string, OperationalCommandRecord>? commands = null,
        IEntityStore<string, MavlinkCameraDefinitionRecord>? cameraDefinitions = null)
        => new(
            new ConnectionDefinition(
                "mavlink",
                "PX4 SITL",
                "udp-listen://0.0.0.0:14550",
                ConnectionMode.Mavlink,
                Mavlink: new MavlinkConnectionOptions(Autopilot: autopilot)),
            transport,
            transport.Codec,
            adapters ?? (autopilot == MavlinkAutopilotProfile.ArduPilot
                ? [new ArduPilotMavlinkAutopilotAdapter()]
                : [new Px4MavlinkAutopilotAdapter()]),
            commands ?? new EntityStore<string, OperationalCommandRecord>(item => item.Id, StringComparer.Ordinal),
            new ImmediateDispatcher(),
            new MavlinkConnectionRegistry(),
            NullLogger<MavlinkConnection>.Instance,
            heartbeatTimeout,
            cameraDefinitions: cameraDefinitions);

    private static MavlinkPacket Heartbeat(
        byte systemId,
        byte mavType = 2,
        byte autopilot = MavlinkValues.MavAutopilotPx4,
        byte baseMode = MavlinkValues.MavModeFlagCustomModeEnabled,
        uint customMode = MavlinkValues.Px4AutoLoiterCustomMode)
        => new(
            2,
            1,
            systemId,
            MavlinkValues.MavCompIdAutopilot1,
            MavlinkMessageIds.Heartbeat,
            new Dictionary<string, object>
            {
                ["type"] = mavType,
                ["autopilot"] = autopilot,
                ["base_mode"] = baseMode,
                ["custom_mode"] = customMode,
                ["system_status"] = MavlinkValues.MavStateActive
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket CameraHeartbeat(byte systemId, byte componentId)
        => new(
            2,
            1,
            systemId,
            componentId,
            MavlinkMessageIds.Heartbeat,
            new Dictionary<string, object>
            {
                ["type"] = MavlinkValues.MavTypeCamera,
                ["autopilot"] = MavlinkValues.MavAutopilotInvalid,
                ["base_mode"] = (byte)0,
                ["custom_mode"] = (uint)0,
                ["system_status"] = MavlinkValues.MavStateActive
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket CameraInformation(byte systemId, byte componentId)
        => new(
            2,
            2,
            systemId,
            componentId,
            MavlinkMessageIds.CameraInformation,
            new Dictionary<string, object>
            {
                ["vendor_name"] = "Acme",
                ["model_name"] = "SurveyCam",
                ["firmware_version"] = (uint)0x01020300,
                ["cam_definition_version"] = (byte)4,
                ["cam_definition_uri"] = "https://example.invalid/survey.xml"
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket CameraCaptureStatus(byte systemId, byte componentId, byte videoStatus)
        => new(
            2,
            2,
            systemId,
            componentId,
            MavlinkMessageIds.CameraCaptureStatus,
            new Dictionary<string, object>
            {
                ["video_status"] = videoStatus
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket GimbalManagerInformation(byte systemId, byte componentId, byte deviceId)
        => new(
            2,
            2,
            systemId,
            componentId,
            MavlinkMessageIds.GimbalManagerInformation,
            new Dictionary<string, object>
            {
                ["cap_flags"] = (uint)4,
                ["gimbal_device_id"] = deviceId
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket GimbalDeviceAttitudeStatus(byte systemId, byte componentId, byte deviceId)
        => new(
            2,
            3,
            systemId,
            componentId,
            MavlinkMessageIds.GimbalDeviceAttitudeStatus,
            new Dictionary<string, object>
            {
                ["gimbal_device_id"] = deviceId,
                ["q"] = new[] { 1f, 0f, 0f, 0f }
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket StatusText(byte systemId, string text, byte severity = 4)
        => new(
            2,
            3,
            systemId,
            MavlinkValues.MavCompIdAutopilot1,
            MavlinkMessageIds.StatusText,
            new Dictionary<string, object>
            {
                ["severity"] = severity,
                ["text"] = text,
                ["id"] = (ushort)0,
                ["chunk_seq"] = (byte)0
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket RcChannels(byte systemId, byte rssi, ushort channel1, ushort? channel2 = null)
        => new(
            2,
            4,
            systemId,
            MavlinkValues.MavCompIdAutopilot1,
            MavlinkMessageIds.RcChannels,
            new Dictionary<string, object>
            {
                ["rssi"] = rssi,
                ["chan1_raw"] = channel1,
                ["chan2_raw"] = channel2 ?? ushort.MaxValue
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket RadioStatus(
        byte systemId,
        byte rssi,
        byte remoteRssi,
        byte noise,
        byte remoteNoise,
        byte transmitBuffer,
        ushort receiveErrors,
        ushort correctedPackets)
        => new(
            2,
            109,
            systemId,
            MavlinkValues.MavCompIdAutopilot1,
            MavlinkMessageIds.RadioStatus,
            new Dictionary<string, object>
            {
                ["rssi"] = rssi,
                ["remrssi"] = remoteRssi,
                ["noise"] = noise,
                ["remnoise"] = remoteNoise,
                ["txbuf"] = transmitBuffer,
                ["rxerrors"] = receiveErrors,
                ["fixed"] = correctedPackets
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket GlobalPosition(byte systemId, double latitude, double longitude, int altitudeMsl, int altitudeAgl)
        => new(
            2,
            4,
            systemId,
            MavlinkValues.MavCompIdAutopilot1,
            MavlinkMessageIds.GlobalPositionInt,
            new Dictionary<string, object>
            {
                ["lat"] = (int)Math.Round(latitude * 10_000_000),
                ["lon"] = (int)Math.Round(longitude * 10_000_000),
                ["alt"] = altitudeMsl * 1000,
                ["relative_alt"] = altitudeAgl * 1000,
                ["vx"] = 0,
                ["vy"] = 0,
                ["vz"] = 0,
                ["hdg"] = (ushort)9000
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket ExtendedSystemState(byte systemId, byte landedState)
        => new(
            2,
            1,
            systemId,
            MavlinkValues.MavCompIdAutopilot1,
            MavlinkMessageIds.ExtendedSystemState,
            new Dictionary<string, object> { ["landed_state"] = landedState },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket CommandAck(byte systemId, ushort command, byte result, byte componentId = MavlinkValues.MavCompIdAutopilot1)
        => new(
            2,
            5,
            systemId,
            componentId,
            MavlinkMessageIds.CommandAck,
            new Dictionary<string, object>
            {
                ["command"] = command,
                ["result"] = result,
                ["result_param2"] = 0,
                ["progress"] = (byte)0
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket ParameterValue(byte systemId, string name, float value, byte type, short index, ushort count)
        => new(
            2,
            2,
            systemId,
            MavlinkValues.MavCompIdAutopilot1,
            MavlinkMessageIds.ParamValue,
            new Dictionary<string, object>
            {
                ["param_id"] = name,
                ["param_value"] = value,
                ["param_type"] = type,
                ["param_index"] = index,
                ["param_count"] = count
            },
            DateTimeOffset.UtcNow);

    private static MavlinkPacket MissionRequest(byte systemId, ushort sequence)
        => new(2, 2, systemId, MavlinkValues.MavCompIdAutopilot1, MavlinkMessageIds.MissionRequestInt,
            new Dictionary<string, object> { ["seq"] = sequence }, DateTimeOffset.UtcNow);

    private static MavlinkPacket MissionAck(byte systemId, byte result)
        => new(2, 2, systemId, MavlinkValues.MavCompIdAutopilot1, MavlinkMessageIds.MissionAck,
            new Dictionary<string, object> { ["type"] = result }, DateTimeOffset.UtcNow);

    private static MavlinkPacket MissionItemReached(byte systemId, ushort sequence)
        => new(2, 2, systemId, MavlinkValues.MavCompIdAutopilot1, MavlinkMessageIds.MissionItemReached,
            new Dictionary<string, object> { ["seq"] = sequence }, DateTimeOffset.UtcNow);

    private sealed class FakeCodec : IMavlinkCodec
    {
        private readonly Queue<MavlinkPacket> _packets = new();
        public uint LastCustomMode { get; private set; }

        public void Enqueue(MavlinkPacket packet) => _packets.Enqueue(packet);

        public bool TryDecode(
            ReadOnlySpan<byte> bytes,
            DateTimeOffset receivedAt,
            out MavlinkPacket? packet,
            out string? error)
        {
            packet = _packets.Dequeue();
            error = null;
            return true;
        }

        public byte[] EncodeHeartbeat(byte sourceSystemId, byte sourceComponentId) => [1];

        public byte[] EncodePing(
            byte sourceSystemId,
            byte sourceComponentId,
            ulong timeUsec,
            uint sequence,
            byte targetSystemId,
            byte targetComponentId) => [3];

        public byte[] EncodeCommandLong(
            byte sourceSystemId,
            byte sourceComponentId,
            byte targetSystemId,
            byte targetComponentId,
            ushort command,
            ReadOnlySpan<float> parameters,
            byte confirmation = 0) => [2];

        public byte[] EncodeCommandInt(
            byte sourceSystemId,
            byte sourceComponentId,
            byte targetSystemId,
            byte targetComponentId,
            byte frame,
            ushort command,
            ReadOnlySpan<float> parameters,
            int x,
            int y,
            float z,
            byte confirmation = 0) => [9];

        public byte[] EncodeSetMode(
            byte sourceSystemId,
            byte sourceComponentId,
            byte targetSystemId,
            byte baseMode,
            uint customMode)
        {
            LastCustomMode = customMode;
            return [5];
        }

        public byte[] EncodeSetPositionTargetLocalNed(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, uint timeBootMilliseconds, byte coordinateFrame, ushort typeMask, float north, float east, float down, float velocityNorth, float velocityEast, float velocityDown) => [17];

        public byte[] EncodeSetPositionTargetGlobalInt(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, uint timeBootMilliseconds, byte coordinateFrame, ushort typeMask, int latitudeE7, int longitudeE7, float altitude, float velocityNorth, float velocityEast, float velocityDown) => [18];

        public byte[] EncodeManualControl(
            byte sourceSystemId,
            byte sourceComponentId,
            byte targetSystemId,
            short x,
            short y,
            short z,
            short r,
            ushort buttons = 0) => [4];

        public byte[] EncodeGimbalManagerSetPitchYaw(
            byte sourceSystemId,
            byte sourceComponentId,
            byte targetSystemId,
            byte targetComponentId,
            uint flags,
            byte gimbalDeviceId,
            float pitch,
            float yaw,
            float pitchRate,
            float yawRate) => [19];

        public byte[] EncodeParameterRequestList(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId) => [6];

        public byte[] EncodeParameterRequestRead(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, string parameterName, short parameterIndex) => [7];

        public byte[] EncodeParameterSet(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, string parameterName, float value, byte parameterType) => [8];

        public byte[] EncodeMissionCount(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, ushort count, byte missionType = 0) => [10];

        public byte[] EncodeMissionSetCurrent(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, ushort sequence) => [15];

        public byte[] EncodeMissionClearAll(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, byte missionType = 0) => [16];

        public byte[] EncodeMissionItemInt(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, MavlinkMissionItem item) => [11];

        public byte[] EncodeMissionRequestList(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, byte missionType = 0) => [12];

        public byte[] EncodeMissionRequestInt(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, ushort sequence, byte missionType = 0) => [13];

        public byte[] EncodeMissionAck(byte sourceSystemId, byte sourceComponentId, byte targetSystemId, byte targetComponentId, byte result, byte missionType = 0) => [14];
    }

    private sealed class FakeTransport : IMavlinkTransport
    {
        public FakeCodec Codec { get; } = new();
        public event EventHandler<MavlinkTransportChunk>? ChunkReceived;
        public event EventHandler<MavlinkTransportFault>? Faulted;
        public Action? OnOpen { get; set; }
        public Action<byte[]>? OnSend { get; set; }
        public bool IsOpen { get; private set; }
        public int OpenCount { get; private set; }
        public int CloseCount { get; private set; }
        public List<byte[]> SentPayloads { get; } = [];
        public List<MavlinkTransportRoute> SentRoutes { get; } = [];
        public bool KeepOpenWithoutHeartbeat { get; init; }
        public string TransportName => "UDP";
        public string? LocalEndpoint => "0.0.0.0:14550";
        public MavlinkTransportStatistics Statistics => new();

        public Task OpenAsync(CancellationToken cancellationToken = default)
        {
            IsOpen = true;
            OpenCount++;
            OnOpen?.Invoke();
            return Task.CompletedTask;
        }

        public Task SendAsync(
            ReadOnlyMemory<byte> payload,
            MavlinkTransportRoute route,
            CancellationToken cancellationToken = default)
        {
            SentPayloads.Add(payload.ToArray());
            SentRoutes.Add(route);
            OnSend?.Invoke(payload.ToArray());
            return Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken cancellationToken = default)
        {
            IsOpen = false;
            CloseCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Emit(MavlinkPacket packet)
        {
            Codec.Enqueue(packet);
            ChunkReceived?.Invoke(
                this,
                new MavlinkTransportChunk(
                    new byte[] { 0 },
                    new MavlinkTransportRoute("127.0.0.1:18571", new IPEndPoint(IPAddress.Loopback, 18571)),
                    packet.ReceivedAt));
        }

    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
        {
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class SingleConnectionRegistry(MavlinkConnection connection) : IMavlinkConnectionRegistry
    {
        public bool TryGet(string connectionId, out MavlinkConnection? found)
        {
            found = connectionId == connection.Definition.Id ? connection : null;
            return found is not null;
        }
    }
}
