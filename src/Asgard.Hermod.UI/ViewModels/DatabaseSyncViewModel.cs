namespace Asgard.Hermod.UI.ViewModels;

/// <summary>同步窗口只提交用户刚刚确认的完整预览，切换选择立即撤销旧预览。</summary>
internal sealed class DatabaseSyncViewModel : ObservableObject, IDisposable
{
    private readonly IDatabaseSyncService _service;
    private readonly Func<string, bool> _confirm;
    private IReadOnlyList<InstanceSummary> _instances;
    private CancellationTokenSource? _operation;
    private (DatabaseSyncEndpoint Source, DatabaseSyncEndpoint Target, DatabaseSyncMode Mode)? _selection;
    private DatabaseSyncPlan? _plan;
    private bool _disposed;

    internal DatabaseSyncViewModel(IDatabaseSyncService service, Func<string, bool> confirm, string? sourceId = null)
    {
        _service = service;
        _confirm = confirm;
        _instances = service.GetInstances();
        Source = new(service, OnSelectionChanged);
        Target = new(service, OnSelectionChanged);
        Modes = [new(DatabaseSyncMode.Structure, Text.Get("DatabaseObjectStructure")),
            new(DatabaseSyncMode.Data, Text.Get("DatabaseObjectData")), new(DatabaseSyncMode.StructureAndData, Text.Get("DbSyncBoth"))];
        Mode = Modes[0];
        CompareCommand = new RelayCommand(_ =>
        {
            AppliedNotice = "";
            Refresh();
        }, _ => _selection.HasValue && _operation is null);
        ApplyCommand = new AsyncRelayCommand(_ => ApplyAsync(), _ => _plan?.CanApply == true && !IsBusy);
        StopCommand = new RelayCommand(_ => Stop(), _ => IsBusy && _operation?.IsCancellationRequested == false);
        Source.SetInstances(_instances);
        Source.Instance = _instances.FirstOrDefault(item => item.Id == sourceId);
        if (_instances.Count == 0) Status = Text.Get("DbSyncNoneAvailable");
    }

    public DatabaseSyncSideViewModel Source { get; }
    public DatabaseSyncSideViewModel Target { get; }
    public IReadOnlyList<ModeOption> Modes { get; }
    public ModeOption Mode
    {
        get;
        set
        {
            if (value is null || !Modes.Contains(value) || !SetProperty(ref field, value)) return;
            // 构造期间命令尚未装配。
            if (CompareCommand is not null) OnSelectionChanged();
        }
    } = null!;

    public bool IsBusy => _operation is not null;
    public bool IsApplying { get; private set => SetProperty(ref field, value); }
    public bool CanChoose => !IsApplying;
    public string Status { get; private set => SetProperty(ref field, value); } = "";
    public string AppliedNotice { get; private set => SetProperty(ref field, value); } = "";
    public IReadOnlyList<DatabaseSyncDifference> Differences => _plan?.Differences ?? [];
    public RelayCommand CompareCommand { get; }
    public RelayCommand StopCommand { get; }
    public AsyncRelayCommand ApplyCommand { get; }

    private void OnSelectionChanged()
    {
        if (_disposed || IsApplying) return;
        AppliedNotice = "";
        var choices = _instances.Where(item => item.TypeId == Source.Instance?.TypeId).ToArray();
        Target.SetInstances(choices);
        var source = Source.Endpoint;
        var target = Target.Endpoint;
        if (source is not null && target is not null && source != target)
        {
            var next = (source, target, Mode.Value);
            if (_selection == next) return;
            _selection = next;
            Refresh();
            return;
        }
        _selection = null;
        CancelPreview();
        Status = source is not null && source == target ? Text.Get("DbSyncSameEndpoint") : "";
        NotifyCommands();
    }

    private void Refresh()
    {
        if (_disposed || IsApplying || _selection is not { } choice) return;
        CancelPreview();
        _ = CompareAsync(choice.Source, choice.Target, choice.Mode);
    }

    private async Task CompareAsync(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target, DatabaseSyncMode mode)
    {
        using var operation = new CancellationTokenSource();
        _operation = operation;
        Status = Text.Get("DbSyncComparing");
        NotifyCommands();
        try
        {
            var plan = await _service.CompareAsync(source, target, mode, operation.Token);
            if (operation.IsCancellationRequested || !VerifyEndpointLabels()) return;
            _plan = plan;
            Status = plan.Differences.Count == 0 ? Text.Get("DbSyncNoChanges")
                : Text.Format("DbSyncSummary", plan.Differences.Count, plan.Differences.Count(item => item.Actionable));
            OnPropertyChanged(nameof(Differences));
        }
        catch (Exception error)
        {
            if (!operation.IsCancellationRequested) Status = Text.Error(error);
        }
        finally
        {
            if (ReferenceEquals(_operation, operation))
            {
                _operation = null;
                NotifyCommands();
            }
        }
    }

    private async Task ApplyAsync()
    {
        if (_disposed || IsBusy || _plan is not { CanApply: true } plan) return;
        var prompt = Text.Format("DbSyncConfirm", Source.Describe(), Target.Describe());
        if (!_confirm(prompt) || _disposed || !ReferenceEquals(_plan, plan) || !VerifyEndpointLabels()) return;
        ClearPlan();
        using var operation = new CancellationTokenSource();
        _operation = operation;
        IsApplying = true;
        AppliedNotice = "";
        Status = Text.Get("DbSyncApplying");
        NotifyCommands();
        bool applied = false;
        try
        {
            await _service.ApplyAsync(plan, operation.Token);
            applied = true;
        }
        catch (Exception error)
        {
            AppliedNotice = Text.Get("DbSyncWriteFailed");
            Status = operation.IsCancellationRequested ? Text.Get("DbSyncWriteInterrupted") : Text.Error(error);
        }
        finally
        {
            _operation = null;
            IsApplying = false;
            NotifyCommands();
        }
        if (applied && !_disposed)
        {
            AppliedNotice = Text.Get("DbSyncAfterApply");
            Refresh();
        }
    }

    // 云同步可能在窗口打开后更新实例，确认使用的名称和地址必须仍和选择器中的快照一致。
    private bool VerifyEndpointLabels()
    {
        try
        {
            var latest = _service.GetInstances();
            bool Current(InstanceSummary? shown) => shown is not null && latest.Any(item => item.Id == shown.Id
                && item.TypeId == shown.TypeId && item.ProviderId == shown.ProviderId
                && item.Name == shown.Name && item.ConnectionAddress == shown.ConnectionAddress);
            if (Current(Source.Instance) && Current(Target.Instance)) return true;
            _instances = latest;
            Source.Instance = null;
            Source.SetInstances(_instances);
            Status = Text.Get("DbSyncSelectionInvalid");
        }
        catch (Exception error)
        {
            ClearPlan();
            Status = Text.Error(error);
        }
        NotifyCommands();
        return false;
    }

    private void Stop()
    {
        if (IsApplying)
        {
            _operation?.Cancel();
            StopCommand.NotifyCanExecuteChanged();
            return;
        }
        CancelPreview();
        Status = Text.Get("DbSyncCanceled");
        NotifyCommands();
    }

    private void CancelPreview()
    {
        _operation?.Cancel();
        _operation = null;
        ClearPlan();
    }

    private void ClearPlan()
    {
        _plan = null;
        OnPropertyChanged(nameof(Differences));
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanChoose));
        CompareCommand.NotifyCanExecuteChanged();
        ApplyCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _disposed = true;
        Source.Dispose();
        Target.Dispose();
        CancelPreview();
    }

    internal sealed record ModeOption(DatabaseSyncMode Value, string Label);
}
