using System.ComponentModel;
using RobotCommand.Core;
using RobotCommand.Infrastructure;
using RobotCommand.Localization;
using RobotCommand.ViewModels;
using Xunit;

namespace RobotCommand.Tests;

public sealed class EmergencyActionsViewModelTests
{
    [Fact]
    public async Task TwoClicksAttemptHoldForEveryConnectedUnitAndReportIndividualResults()
    {
        var workflow = new RecordingOperatorWorkflow
        {
            ResultsByUnit = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["dracula"] = true,
                ["ghost"] = false
            }
        };
        var units = new MutableUnitObservationWorkflow(
            Unit("dracula", ManagedConnectionState.Online, isGhost: false),
            Unit("ghost", ManagedConnectionState.Degraded, isGhost: true),
            Unit("offline", ManagedConnectionState.Offline, isGhost: false));
        using var viewModel = Create(workflow, units);

        Assert.True(viewModel.CanDispatch);
        await viewModel.ClickHoldAllAsync();
        Assert.True(viewModel.IsHoldAllArmed);
        Assert.Equal(5, viewModel.SecondsRemaining);
        Assert.Empty(workflow.QueuedUnits);

        await viewModel.ClickHoldAllAsync();

        Assert.False(viewModel.IsHoldAllArmed);
        Assert.Equal(["dracula", "ghost"], workflow.QueuedUnits);
        Assert.All(workflow.Requests, request => Assert.Equal(OperatorWorkflowCommandKind.Hold, request.Command));
        Assert.Collection(viewModel.Results,
            result => Assert.True(result.Accepted),
            result => Assert.False(result.Accepted));
        Assert.Equal("Hold All accepted by 1 of 2 units", viewModel.ResultSummary);
        Assert.Contains("Dracula: Accepted", viewModel.ResultDetails, StringComparison.Ordinal);
        Assert.Contains("Ghost: Rejected", viewModel.ResultDetails, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnitFailureDoesNotPreventAttemptForOtherConnectedUnits()
    {
        var workflow = new RecordingOperatorWorkflow { ThrowWhileQueueing = "ghost" };
        var units = new MutableUnitObservationWorkflow(
            Unit("dracula", ManagedConnectionState.Online, isGhost: false),
            Unit("ghost", ManagedConnectionState.Online, isGhost: true),
            Unit("bat", ManagedConnectionState.Online, isGhost: false));
        using var viewModel = Create(workflow, units);

        await viewModel.ClickHoldAllAsync();
        await viewModel.ClickHoldAllAsync();

        Assert.Equal(["bat", "dracula", "ghost"], workflow.QueuedUnits);
        Assert.Equal(["bat", "dracula"], workflow.ExecutedUnits);
        Assert.Equal(3, viewModel.Results.Count);
        Assert.False(viewModel.Results.Single(result => result.UnitId == "ghost").Accepted);
        Assert.Contains("Ghost: Rejected", viewModel.ResultDetails, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecutionExceptionDoesNotPreventAttemptForRemainingUnits()
    {
        var workflow = new RecordingOperatorWorkflow { ThrowWhileExecuting = "ghost" };
        var units = new MutableUnitObservationWorkflow(
            Unit("dracula", ManagedConnectionState.Online, isGhost: false),
            Unit("ghost", ManagedConnectionState.Online, isGhost: true),
            Unit("bat", ManagedConnectionState.Online, isGhost: false));
        using var viewModel = Create(workflow, units);

        await viewModel.ClickHoldAllAsync();
        await viewModel.ClickHoldAllAsync();

        Assert.Equal(["bat", "dracula", "ghost"], workflow.QueuedUnits);
        Assert.Equal(["bat", "dracula", "ghost"], workflow.ExecutedUnits);
        Assert.False(viewModel.Results.Single(result => result.UnitId == "ghost").Accepted);
        Assert.Contains("Ghost: Rejected", viewModel.ResultDetails, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmationExpiresAndDoesNotDispatch()
    {
        var workflow = new RecordingOperatorWorkflow();
        var units = new MutableUnitObservationWorkflow(Unit("dracula", ManagedConnectionState.Online, isGhost: false));
        using var viewModel = Create(workflow, units, TimeSpan.FromMilliseconds(250));

        await viewModel.ClickHoldAllAsync();
        Assert.True(viewModel.IsHoldAllArmed);
        await WaitUntilAsync(() => !viewModel.IsHoldAllArmed);

        await viewModel.ClickHoldAllAsync();

        Assert.True(viewModel.IsHoldAllArmed);
        Assert.Empty(workflow.QueuedUnits);
    }

    [Fact]
    public async Task ArmingOtherActionDisarmsFirstAndSecondClickDispatchesOnlyNewAction()
    {
        var workflow = new RecordingOperatorWorkflow();
        var units = new MutableUnitObservationWorkflow(
            Unit("dracula", ManagedConnectionState.Online, isGhost: false),
            Unit("ghost", ManagedConnectionState.Online, isGhost: true));
        using var viewModel = Create(workflow, units);

        await viewModel.ClickHoldAllAsync();
        Assert.True(viewModel.IsHoldAllArmed);
        await viewModel.ClickReturnToHomeAllAsync();

        Assert.False(viewModel.IsHoldAllArmed);
        Assert.True(viewModel.IsReturnToHomeAllArmed);
        Assert.Empty(workflow.QueuedUnits);

        await viewModel.ClickReturnToHomeAllAsync();

        Assert.False(viewModel.IsReturnToHomeAllArmed);
        Assert.Equal([OperatorWorkflowCommandKind.ReturnHome, OperatorWorkflowCommandKind.ReturnHome],
            workflow.Requests.Select(request => request.Command));
        Assert.Equal(["dracula", "ghost"], workflow.QueuedUnits);
    }

    [Fact]
    public async Task DuplicateClickDuringDispatchCannotSendAnotherBatch()
    {
        var workflow = new RecordingOperatorWorkflow { ExecutionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var units = new MutableUnitObservationWorkflow(Unit("dracula", ManagedConnectionState.Online, isGhost: false));
        using var viewModel = Create(workflow, units);
        await viewModel.ClickHoldAllAsync();

        var dispatch = viewModel.ClickHoldAllAsync();
        await WaitUntilAsync(() => viewModel.IsDispatching);
        Assert.Equal("Sending Hold All to 1 units...", viewModel.ResultSummary);
        await viewModel.ClickHoldAllAsync();
        Assert.Single(workflow.QueuedUnits);

        workflow.ExecutionGate.SetResult();
        await dispatch;
        Assert.Single(workflow.ExecutedUnits);
    }

    [Fact]
    public void NoConnectedUnitsDisableTheButton()
    {
        using var viewModel = Create(
            new RecordingOperatorWorkflow(),
            new MutableUnitObservationWorkflow(Unit("offline", ManagedConnectionState.Offline, isGhost: false)));

        Assert.False(viewModel.CanDispatch);
        Assert.False(viewModel.HoldAllCommand.CanExecute(null));
        Assert.False(viewModel.ReturnToHomeAllCommand.CanExecute(null));
    }

    private static EmergencyActionsViewModel Create(
        RecordingOperatorWorkflow workflow,
        MutableUnitObservationWorkflow units,
        TimeSpan? window = null)
        => new(workflow, units, new ImmediateDispatcher(), new TestLocalizationService(), window);

    private static UnitObservationSnapshot Unit(string id, ManagedConnectionState state, bool isGhost)
        => new(id, id switch { "dracula" => "Dracula", "ghost" => "Ghost", _ => id }, [], null, null,
            "Multicopter", "Air", isGhost ? "Ghost" : "MAVLink", state, "Ready", "Ready", "Armed",
            "Healthy", [], DateTimeOffset.UtcNow, isGhost, id, id, id, null, null, [],
            new UnitActionObservation(null, null));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "Condition did not become true before timeout.");
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class TestLocalizationService : ILocalizationService
    {
        private static readonly IReadOnlyDictionary<string, string> Values = new Dictionary<string, string>
        {
            ["HoldAll"] = "Hold All",
            ["ReturnToHomeAll"] = "RTH All",
            ["EmergencyConfirm"] = "Confirm {0} ({1})",
            ["EmergencyNoConnectedUnits"] = "No connected units.",
            ["EmergencyNoResult"] = "No execution result returned.",
            ["EmergencyResultSummary"] = "{0} accepted by {1} of {2} units",
            ["EmergencyAccepted"] = "Accepted",
            ["EmergencyRejected"] = "Rejected",
            ["EmergencySending"] = "Sending {0}...",
            ["EmergencySendingSummary"] = "Sending {0} to {1} units..."
        };

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add { }
            remove { }
        }
        public string CurrentLanguage => "en";
        public IReadOnlyList<LanguageOption> AvailableLanguages => [new("en", "English")];
        public string Get(string key) => Values.GetValueOrDefault(key, key);
        public string this[string key] => Get(key);
        public Task SetLanguageAsync(string language, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class MutableUnitObservationWorkflow(params UnitObservationSnapshot[] units) : IUnitObservationWorkflow
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
        public IReadOnlyList<UnitObservationSnapshot> Units { get; } = units;
        public bool TryGet(string unitId, out UnitObservationSnapshot? unit)
        {
            unit = Units.FirstOrDefault(item => item.Id == unitId);
            return unit is not null;
        }
    }

    private sealed class RecordingOperatorWorkflow : IOperatorCommandWorkflow
    {
        private readonly Dictionary<string, string> _unitByBatch = new(StringComparer.Ordinal);
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
        public OperatorCommandWorkflowStatus Status => new(true, "Ready");
        public IReadOnlyList<OperatorCommandQueueSnapshot> Commands => [];
        public IReadOnlyList<OperatorCommandQueueSnapshot> QueuedCommands => [];
        public IReadOnlyList<OperatorCommandQueueSnapshot> ActiveCommands => [];
        public List<string> QueuedUnits { get; } = [];
        public List<string> ExecutedUnits { get; } = [];
        public List<OperatorCommandQueueRequest> Requests { get; } = [];
        public Dictionary<string, bool> ResultsByUnit { get; init; } = new(StringComparer.Ordinal);
        public string? ThrowWhileQueueing { get; init; }
        public string? ThrowWhileExecuting { get; init; }
        public TaskCompletionSource? ExecutionGate { get; init; }
        public bool TryGet(string queueOrCommandId, out OperatorCommandQueueSnapshot? command)
        {
            command = null;
            return false;
        }

        public Task<OperatorCommandBatchSnapshot> QueueAsync(OperatorCommandQueueRequest request, CancellationToken cancellationToken = default)
        {
            var unitId = Assert.Single(request.Targets).UnitId;
            QueuedUnits.Add(unitId);
            Requests.Add(request);
            if (unitId == ThrowWhileQueueing)
            {
                throw new InvalidOperationException("Simulated preparation failure.");
            }

            var batchId = $"batch-{unitId}";
            _unitByBatch[batchId] = unitId;
            return Task.FromResult(new OperatorCommandBatchSnapshot(batchId, request.Command, "Hold All", []));
        }

        public async Task<IReadOnlyList<OperatorCommandExecutionSnapshot>> ExecuteAsync(string queueOrBatchId, CancellationToken cancellationToken = default)
        {
            if (ExecutionGate is not null)
            {
                await ExecutionGate.Task.WaitAsync(cancellationToken);
            }

            var unitId = _unitByBatch[queueOrBatchId];
            ExecutedUnits.Add(unitId);
            if (unitId == ThrowWhileExecuting)
            {
                throw new InvalidOperationException("Simulated dispatch failure.");
            }
            var accepted = ResultsByUnit.GetValueOrDefault(unitId, true);
            return [new OperatorCommandExecutionSnapshot(
                $"queue-{unitId}", $"command-{unitId}", unitId, accepted,
                accepted ? OperatorWorkflowState.Accepted : OperatorWorkflowState.Rejected,
                accepted ? "Hold accepted" : "Hold rejected")];
        }

        public Task CancelAsync(string queueOrBatchId, string message = "Queued command cleared by operator.", CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<OperatorCommandExecutionSnapshot>> CancelActiveAsync(IReadOnlyList<string> unitIds, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OperatorCommandExecutionSnapshot>>([]);
    }
}
