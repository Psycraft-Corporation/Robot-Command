using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using RobotCommand.Core;
using RobotCommand.Infrastructure;
using RobotCommand.Localization;

namespace RobotCommand.ViewModels;

public enum EmergencyUnitAction { Hold, ReturnToHome }

public sealed record EmergencyUnitResult(string UnitId, string UnitName, bool Accepted, string Message);

/// <summary>Shared, mutually exclusive two-click emergency actions for connected units.</summary>
public sealed class EmergencyActionsViewModel : ObservableObject, IDisposable
{
    private readonly IOperatorCommandWorkflow _commands;
    private readonly IUnitObservationWorkflow _units;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILocalizationService _localization;
    private readonly TimeSpan _confirmationWindow;
    private readonly AsyncRelayCommand _holdCommand;
    private readonly AsyncRelayCommand _returnToHomeCommand;
    private readonly Timer _timer;
    private DateTimeOffset? _armedUntil;
    private EmergencyUnitAction? _armedAction;
    private EmergencyUnitAction? _dispatchingAction;
    private bool _disposed;
    private string _resultSummary = string.Empty;
    private string _resultDetails = string.Empty;

    public EmergencyActionsViewModel(
        IOperatorCommandWorkflow commands,
        IUnitObservationWorkflow units,
        IUiDispatcher dispatcher,
        ILocalizationService? localization = null,
        TimeSpan? confirmationWindow = null)
    {
        _commands = commands;
        _units = units;
        _dispatcher = dispatcher;
        _localization = localization ?? LocalizationService.Current;
        _confirmationWindow = confirmationWindow ?? TimeSpan.FromSeconds(5);
        _holdCommand = new AsyncRelayCommand(ConfirmHoldAllAsync, () => CanDispatch);
        _returnToHomeCommand = new AsyncRelayCommand(ConfirmReturnToHomeAllAsync, () => CanDispatch);
        _holdCommand.ExecutionFailed += OnExecutionFailed;
        _returnToHomeCommand.ExecutionFailed += OnExecutionFailed;
        _units.Changed += OnUnitsChanged;
        _localization.PropertyChanged += OnLocalizationChanged;
        _timer = new Timer(OnTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        RefreshCanDispatch();
    }

    public ICommand HoldAllCommand => _holdCommand;
    public ICommand ReturnToHomeAllCommand => _returnToHomeCommand;
    public ObservableCollection<EmergencyUnitResult> Results { get; } = [];
    public bool IsHoldAllArmed => _armedAction == EmergencyUnitAction.Hold;
    public bool IsReturnToHomeAllArmed => _armedAction == EmergencyUnitAction.ReturnToHome;
    public bool IsDispatching => _dispatchingAction is not null;
    public bool CanDispatch { get; private set; }
    public int SecondsRemaining { get; private set; }
    public string HoldAllButtonText => ButtonText(EmergencyUnitAction.Hold);
    public string ReturnToHomeAllButtonText => ButtonText(EmergencyUnitAction.ReturnToHome);
    public string ResultSummary
    {
        get => _resultSummary;
        private set
        {
            if (SetProperty(ref _resultSummary, value))
            {
                OnPropertyChanged(nameof(HasResultSummary));
            }
        }
    }
    public bool HasResultSummary => !string.IsNullOrWhiteSpace(ResultSummary);
    public string ResultDetails { get => _resultDetails; private set => SetProperty(ref _resultDetails, value); }

    public Task ClickHoldAllAsync(CancellationToken cancellationToken = default)
        => HandleButtonClickAsync(EmergencyUnitAction.Hold, cancellationToken);

    public Task ClickReturnToHomeAllAsync(CancellationToken cancellationToken = default)
        => HandleButtonClickAsync(EmergencyUnitAction.ReturnToHome, cancellationToken);

    public async Task HandleButtonClickAsync(EmergencyUnitAction action, CancellationToken cancellationToken = default)
    {
        if (IsDispatching || !CanDispatch)
        {
            return;
        }

        if (_armedAction != action)
        {
            Arm(action);
            return;
        }

        if (_armedUntil is null || DateTimeOffset.UtcNow >= _armedUntil.Value)
        {
            Disarm();
            return;
        }

        Disarm();
        _dispatchingAction = action;
        OnPropertyChanged(nameof(IsDispatching));
        OnPropertyChanged(nameof(HoldAllButtonText));
        OnPropertyChanged(nameof(ReturnToHomeAllButtonText));
        RefreshCanDispatch();
        Results.Clear();
        ResultSummary = string.Empty;
        ResultDetails = string.Empty;

        // Snapshot the target set at confirmation, independent of operator selection.
        var targets = _units.Units
            .Where(IsConnected)
            .OrderBy(unit => unit.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var actionLabel = ActionLabel(action);
        ResultSummary = string.Format(
            CultureInfo.CurrentCulture,
            _localization.Get("EmergencySendingSummary"),
            actionLabel,
            targets.Length);

        try
        {
            foreach (var unit in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var command = action == EmergencyUnitAction.Hold
                        ? OperatorWorkflowCommandKind.Hold
                        : OperatorWorkflowCommandKind.ReturnHome;
                    var batch = await _commands.QueueAsync(new OperatorCommandQueueRequest(
                        command,
                        [new OperatorCommandQueueTarget(unit.Id)],
                        $"Emergency {actionLabel}",
                        actionLabel), cancellationToken);
                    var executions = await _commands.ExecuteAsync(batch.BatchId, cancellationToken);
                    if (executions.Count == 0)
                    {
                        Results.Add(new(unit.Id, unit.Name, false, _localization.Get("EmergencyNoResult")));
                        continue;
                    }

                    foreach (var result in executions)
                    {
                        Results.Add(new EmergencyUnitResult(result.UnitId, unit.Name, result.Accepted, result.Message));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    Results.Add(new(unit.Id, unit.Name, false, exception.Message));
                }
            }

            if (targets.Length == 0)
            {
                ResultSummary = _localization.Get("EmergencyNoConnectedUnits");
                return;
            }

            var accepted = Results.Count(result => result.Accepted);
            ResultSummary = string.Format(
                CultureInfo.CurrentCulture,
                _localization.Get("EmergencyResultSummary"),
                actionLabel,
                accepted,
                Results.Count);
            ResultDetails = string.Join(Environment.NewLine, Results.Select(result =>
                $"{result.UnitName}: {(result.Accepted ? _localization.Get("EmergencyAccepted") : _localization.Get("EmergencyRejected"))} — {result.Message}"));
        }
        finally
        {
            _dispatchingAction = null;
            OnPropertyChanged(nameof(IsDispatching));
            OnPropertyChanged(nameof(HoldAllButtonText));
            OnPropertyChanged(nameof(ReturnToHomeAllButtonText));
            RefreshCanDispatch();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _units.Changed -= OnUnitsChanged;
        _localization.PropertyChanged -= OnLocalizationChanged;
        _holdCommand.ExecutionFailed -= OnExecutionFailed;
        _returnToHomeCommand.ExecutionFailed -= OnExecutionFailed;
        _timer.Dispose();
    }

    private string ButtonText(EmergencyUnitAction action)
    {
        if (_dispatchingAction == action)
        {
            return string.Format(CultureInfo.CurrentCulture, _localization.Get("EmergencySending"), ActionLabel(action));
        }

        return _armedAction == action
            ? string.Format(CultureInfo.CurrentCulture, _localization.Get("EmergencyConfirm"), ActionLabel(action), Math.Max(1, SecondsRemaining))
            : ActionLabel(action);
    }

    private string ActionLabel(EmergencyUnitAction action)
        => _localization.Get(action == EmergencyUnitAction.Hold ? "HoldAll" : "ReturnToHomeAll");

    private static bool IsConnected(UnitObservationSnapshot unit)
        => unit.State is ManagedConnectionState.Online or ManagedConnectionState.Degraded or ManagedConnectionState.Stale;

    private void Arm(EmergencyUnitAction action)
    {
        _armedAction = action;
        _armedUntil = DateTimeOffset.UtcNow + _confirmationWindow;
        SecondsRemaining = (int)Math.Ceiling(_confirmationWindow.TotalSeconds);
        OnPropertyChanged(nameof(IsHoldAllArmed));
        OnPropertyChanged(nameof(IsReturnToHomeAllArmed));
        OnPropertyChanged(nameof(SecondsRemaining));
        OnPropertyChanged(nameof(HoldAllButtonText));
        OnPropertyChanged(nameof(ReturnToHomeAllButtonText));
        _timer.Change(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
    }

    private void OnUnitsChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
        {
            RefreshCanDispatch();
        }
        else
        {
            _ = _dispatcher.InvokeAsync(RefreshCanDispatch);
        }
    }

    private void OnTimer(object? state)
    {
        if (_disposed)
        {
            return;
        }

        _ = _dispatcher.InvokeAsync(() =>
        {
            if (_disposed || _armedUntil is not { } currentDeadline)
            {
                return;
            }

            var remaining = currentDeadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                Disarm();
                return;
            }

            var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
            if (SecondsRemaining != seconds)
            {
                SecondsRemaining = seconds;
                OnPropertyChanged(nameof(SecondsRemaining));
                OnPropertyChanged(nameof(HoldAllButtonText));
                OnPropertyChanged(nameof(ReturnToHomeAllButtonText));
            }
        });
    }

    private void Disarm()
    {
        _armedAction = null;
        _armedUntil = null;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        SecondsRemaining = 0;
        OnPropertyChanged(nameof(IsHoldAllArmed));
        OnPropertyChanged(nameof(IsReturnToHomeAllArmed));
        OnPropertyChanged(nameof(SecondsRemaining));
        OnPropertyChanged(nameof(HoldAllButtonText));
        OnPropertyChanged(nameof(ReturnToHomeAllButtonText));
    }

    private void RefreshCanDispatch()
    {
        if (_disposed)
        {
            return;
        }

        var canDispatch = !IsDispatching && _units.Units.Any(IsConnected);
        if (CanDispatch != canDispatch)
        {
            CanDispatch = canDispatch;
            OnPropertyChanged(nameof(CanDispatch));
        }
        if (!canDispatch && _armedAction is not null)
        {
            Disarm();
        }
        _holdCommand.RaiseCanExecuteChanged();
        _returnToHomeCommand.RaiseCanExecuteChanged();
    }

    private void OnExecutionFailed(object? sender, Exception exception)
    {
        ResultSummary = exception.Message;
        ResultDetails = exception.ToString();
    }

    private void OnLocalizationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HoldAllButtonText));
        OnPropertyChanged(nameof(ReturnToHomeAllButtonText));
    }

    private Task ConfirmHoldAllAsync(CancellationToken cancellationToken)
        => ClickHoldAllAsync(cancellationToken);

    private Task ConfirmReturnToHomeAllAsync(CancellationToken cancellationToken)
        => ClickReturnToHomeAllAsync(cancellationToken);
}
