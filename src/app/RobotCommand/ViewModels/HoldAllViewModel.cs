using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using RobotCommand.Core;
using RobotCommand.Infrastructure;
using RobotCommand.Localization;
using RobotCommand.Services.Workflows;

namespace RobotCommand.ViewModels;

public sealed record HoldAllUnitResult(string UnitId, string UnitName, bool Accepted, string Message);

/// <summary>Two-click, best-effort emergency hold control for all connected units.</summary>
public sealed class HoldAllViewModel : ObservableObject, IDisposable
{
    private readonly IOperatorCommandWorkflow _commands;
    private readonly IUnitObservationWorkflow _units;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILocalizationService _localization;
    private readonly TimeSpan _confirmationWindow;
    private readonly AsyncRelayCommand _clickCommand;
    private readonly Timer _timer;
    private DateTimeOffset? _armedUntil;
    private bool _isArmed;
    private bool _isDispatching;
    private bool _disposed;
    private string _resultSummary = string.Empty;
    private string _resultDetails = string.Empty;

    public HoldAllViewModel(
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
        _clickCommand = new AsyncRelayCommand(HandleButtonClickAsync, () => CanHoldAll);
        _clickCommand.ExecutionFailed += OnExecutionFailed;
        _units.Changed += OnUnitsChanged;
        _localization.PropertyChanged += OnLocalizationChanged;
        _timer = new Timer(OnTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        RefreshCanHoldAll();
    }

    public ICommand ClickCommand => _clickCommand;
    public ObservableCollection<HoldAllUnitResult> Results { get; } = [];
    public bool IsArmed { get => _isArmed; private set => SetProperty(ref _isArmed, value); }
    public bool IsDispatching { get => _isDispatching; private set => SetProperty(ref _isDispatching, value); }
    public bool CanHoldAll { get; private set; }
    public int SecondsRemaining { get; private set; }
    public string ButtonText => IsDispatching
        ? _localization.Get("HoldAllSending")
        : IsArmed
            ? string.Format(CultureInfo.CurrentCulture, _localization.Get("ConfirmHoldAll"), Math.Max(1, SecondsRemaining))
            : _localization.Get("HoldAll");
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

    public async Task HandleButtonClickAsync(CancellationToken cancellationToken = default)
    {
        if (IsDispatching || !CanHoldAll)
        {
            return;
        }

        if (!IsArmed)
        {
            _armedUntil = DateTimeOffset.UtcNow + _confirmationWindow;
            IsArmed = true;
            SecondsRemaining = (int)Math.Ceiling(_confirmationWindow.TotalSeconds);
            OnPropertyChanged(nameof(SecondsRemaining));
            OnPropertyChanged(nameof(ButtonText));
            _timer.Change(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
            return;
        }

        if (_armedUntil is null || DateTimeOffset.UtcNow >= _armedUntil.Value)
        {
            Disarm();
            return;
        }

        Disarm();
        IsDispatching = true;
        RefreshCanHoldAll();
        Results.Clear();
        ResultSummary = string.Empty;
        ResultDetails = string.Empty;

        // Snapshot the target set at confirmation. Never derive emergency targets
        // from the operator's current selection.
        var targets = _units.Units
            .Where(IsConnected)
            .OrderBy(unit => unit.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ResultSummary = string.Format(
            CultureInfo.CurrentCulture,
            _localization.Get("HoldAllSendingSummary"),
            targets.Length);

        try
        {
            foreach (var unit in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var batch = await _commands.QueueAsync(new OperatorCommandQueueRequest(
                        OperatorWorkflowCommandKind.Hold,
                        [new OperatorCommandQueueTarget(unit.Id)],
                        "Emergency Hold All",
                        "Hold All"), cancellationToken);
                    var executions = await _commands.ExecuteAsync(batch.BatchId, cancellationToken);
                    if (executions.Count == 0)
                    {
                        Results.Add(new(unit.Id, unit.Name, false, _localization.Get("HoldAllNoResult")));
                        continue;
                    }

                    foreach (var result in executions)
                    {
                        Results.Add(new HoldAllUnitResult(
                            result.UnitId,
                            unit.Name,
                            result.Accepted,
                            result.Message));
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
                ResultSummary = _localization.Get("HoldAllNoConnectedUnits");
                return;
            }

            var accepted = Results.Count(result => result.Accepted);
            ResultSummary = string.Format(CultureInfo.CurrentCulture, _localization.Get("HoldAllResultSummary"), accepted, Results.Count);
            ResultDetails = string.Join(Environment.NewLine, Results.Select(result =>
                $"{result.UnitName}: {(result.Accepted ? _localization.Get("HoldAllAccepted") : _localization.Get("HoldAllRejected"))} — {result.Message}"));
        }
        finally
        {
            IsDispatching = false;
            RefreshCanHoldAll();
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
        _clickCommand.ExecutionFailed -= OnExecutionFailed;
        _timer.Dispose();
    }

    private static bool IsConnected(UnitObservationSnapshot unit)
        => unit.State is ManagedConnectionState.Online or ManagedConnectionState.Degraded or ManagedConnectionState.Stale;

    private void OnUnitsChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
        {
            RefreshCanHoldAll();
        }
        else
        {
            _ = _dispatcher.InvokeAsync(RefreshCanHoldAll);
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
                OnPropertyChanged(nameof(ButtonText));
            }
        });
    }

    private void Disarm()
    {
        _armedUntil = null;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        IsArmed = false;
        SecondsRemaining = 0;
        OnPropertyChanged(nameof(SecondsRemaining));
        OnPropertyChanged(nameof(ButtonText));
    }

    private void RefreshCanHoldAll()
    {
        if (_disposed)
        {
            return;
        }

        var canHoldAll = !IsDispatching && _units.Units.Any(IsConnected);
        if (CanHoldAll != canHoldAll)
        {
            CanHoldAll = canHoldAll;
            OnPropertyChanged(nameof(CanHoldAll));
        }
        if (!canHoldAll && IsArmed)
        {
            Disarm();
        }
        _clickCommand.RaiseCanExecuteChanged();
    }

    private void OnExecutionFailed(object? sender, Exception exception)
    {
        ResultSummary = exception.Message;
        ResultDetails = exception.ToString();
    }

    private void OnLocalizationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ButtonText));
    }
}
