using System.Diagnostics;

namespace Asgard.Hermod.UI.ViewModels;

/// <summary>对比、勾选与写入分属独立步骤；只有最后一次预览的勾选列表可获得执行授权。</summary>
internal sealed partial class DatabaseSyncViewModel : ObservableObject, IDisposable
{
    private enum Step { Setup, Selection, Preview, Result }

    private readonly IDatabaseSyncService _service;
    private readonly Func<string, bool> _confirm;
    private IReadOnlyList<InstanceSummary> _instances;
    private CancellationTokenSource? _operation;
    private DatabaseSyncPlan? _plan;
    private int[] _approvedIndices = [];
    private HashSet<string>? _rememberedKeys;
    private int _eligibleCount;
    private int _selectedCount;
    private bool _batchChecking;
    private bool _changingDirection;
    private bool _disposed;
    private Step _step = Step.Setup;

    internal DatabaseSyncViewModel(IDatabaseSyncService service, Func<string, bool> confirm, string? sourceId = null)
    {
        _service = service;
        _confirm = confirm;
        _instances = service.GetInstances().ToArray();
        bool CanChangeEndpoint() => IsSetup && CanChoose && !_changingDirection;
        Source = new(service, OnSelectionChanged, CanChangeEndpoint);
        Target = new(service, OnSelectionChanged, CanChangeEndpoint);
        Modes = [new(DatabaseSyncMode.Structure, Text.Get("DbSyncStructure")),
            new(DatabaseSyncMode.Data, Text.Get("DbSyncData")), new(DatabaseSyncMode.StructureAndData, Text.Get("DbSyncBoth"))];
        Mode = Modes[0];
        CompareCommand = new RelayCommand(_ => StartCompare(), _ => !IsPreviewing && CanSaveOrCompare);
        NextCommand = new RelayCommand(_ => Preview(), _ => CanCheck && _selectedCount > 0);
        BackCommand = new RelayCommand(_ => Back(), _ => !IsSetup && !IsApplying && !_disposed);
        SwapCommand = new RelayCommand(_ => Swap(), _ => CanSaveProfile);
        SelectAllCommand = new RelayCommand(_ => CheckAll(true), _ => CanCheck && _selectedCount < _eligibleCount);
        SelectNoneCommand = new RelayCommand(_ => CheckAll(false), _ => CanCheck && _selectedCount > 0);
        ToggleOptionsCommand = new RelayCommand(_ => ShowOptions = !ShowOptions, _ => IsSetup && CanChoose);
        ApplyCommand = new AsyncRelayCommand(_ => ApplyAsync(), _ => IsPreviewing && CanChoose && _plan is not null && _approvedIndices.Length > 0);
        StopCommand = new RelayCommand(_ => _operation?.Cancel(), _ => IsBusy && _operation?.IsCancellationRequested == false);
        Source.SetInstances(_instances);
        Target.SetInstances(_instances);
        Source.Instance = _instances.FirstOrDefault(item => item.Id == sourceId);
        if (_instances.Count == 0) Status = Text.Get("DbSyncNoneAvailable");
    }

    public DatabaseSyncSideViewModel Source { get; private set; }
    public DatabaseSyncSideViewModel Target { get; private set; }
    public IReadOnlyList<ModeOption> Modes { get; }
    public ModeOption Mode
    {
        get;
        set
        {
            if (!IsSetup || !CanChoose || value is null || !Modes.Contains(value) || !SetProperty(ref field, value)) return;
            if (CompareCommand is not null) OnSelectionChanged();
        }
    } = null!;

    public bool IsSetup => _step == Step.Setup;
    public bool IsSelecting => _step == Step.Selection;
    public bool IsPreviewing => _step == Step.Preview;
    public bool IsResult => _step == Step.Result;
    public bool ShowOptions { get; private set => SetProperty(ref field, value); }
    public bool IsBusy => _operation is not null;
    public bool IsApplying { get; private set => SetProperty(ref field, value); }
    public bool CanChoose => !_disposed && !IsBusy && !IsApplying;
    private bool HasPair => Source.Endpoint is { } source && Target.Endpoint is { } target && source != target;
    private bool CanSaveOrCompare => CanChoose && !_changingDirection && HasPair;
    public bool CanSaveProfile => IsSetup && CanSaveOrCompare;
    private bool CanCheck => IsSelecting && CanChoose && _plan is not null;
    public string Status { get; private set => SetProperty(ref field, value); } = "";
    public string AppliedNotice { get; private set => SetProperty(ref field, value); } = "";
    public IReadOnlyList<DatabaseSyncDifferenceItem> DifferenceItems { get; private set => SetProperty(ref field, value); } = [];
    public IReadOnlyList<DatabaseSyncDifference> PreviewItems { get; private set => SetProperty(ref field, value); } = [];
    public string SelectionSummary => _plan is null ? "" :
        Text.Format("DbSyncSelectionSummary", DifferenceItems.Count, _eligibleCount, _selectedCount);
    public RelayCommand CompareCommand { get; }
    public RelayCommand NextCommand { get; }
    public RelayCommand BackCommand { get; }
    public RelayCommand SwapCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }
    public RelayCommand ToggleOptionsCommand { get; }
    public AsyncRelayCommand ApplyCommand { get; }
    public RelayCommand StopCommand { get; }

    private IReadOnlyList<InstanceSummary> TargetChoices() => Source.Instance is { } source
        ? _instances.Where(item => item.TypeId == source.TypeId).ToArray() : _instances;

    private void OnSelectionChanged()
    {
        if (_disposed || _changingDirection || _installingProfile || !IsSetup) return;
        Target.SetInstances(TargetChoices());
        _rememberedKeys = null;
        ClearPlan();
        AppliedNotice = "";
        Status = Source.Endpoint is { } source && source == Target.Endpoint ? Text.Get("DbSyncSameEndpoint") : "";
        NotifyCommands();
    }

    private void SetStep(Step step)
    {
        if (_step == step) return;
        _step = step;
        OnPropertyChanged(nameof(IsSetup));
        OnPropertyChanged(nameof(IsSelecting));
        OnPropertyChanged(nameof(IsPreviewing));
        OnPropertyChanged(nameof(IsResult));
        NotifyCommands();
    }

    private void Swap()
    {
        _changingDirection = true;
        try
        {
            (Source, Target) = (Target, Source);
            Source.SetInstances(_instances);
            Target.SetInstances(TargetChoices());
            OnPropertyChanged(nameof(Source));
            OnPropertyChanged(nameof(Target));
        }
        finally { _changingDirection = false; }
        OnSelectionChanged();
    }

    private void StartCompare()
    {
        if (!VerifyEndpointLabels() || Source.Endpoint is not { } source || Target.Endpoint is not { } target) return;
        // 刷新时沿用同一范围内的已勾选对象。新出现的差异及执行后的剩余差异需要重新勾选。
        RememberSelection();
        var checkedKeys = _rememberedKeys;
        ClearPlan();
        AppliedNotice = "";
        ShowOptions = false;
        SetStep(Step.Selection);
        _ = CompareAsync(source, target, checkedKeys);
    }

    private async Task CompareAsync(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target, HashSet<string>? checkedKeys)
    {
        using var operation = new CancellationTokenSource();
        _operation = operation;
        Status = Text.Get("DbSyncComparing");
        NotifyCommands();
        try
        {
            var plan = await _service.CompareAsync(source, target, Mode.Value, operation.Token);
            if (operation.IsCancellationRequested || !VerifyEndpointLabels()) return;
            _plan = plan;
            DifferenceItems = plan.Differences.Select((d, i) => new DatabaseSyncDifferenceItem(i, d,
                checkedKeys is null || checkedKeys.Contains(d.ChangeKey), () => CanCheck, CheckChanged)).ToArray();
            _eligibleCount = DifferenceItems.Count(item => item.Actionable);
            Status = DifferenceItems.Count == 0 ? Text.Get("DbSyncNoChanges") : "";
            CheckChanged();
        }
        catch (Exception error)
        {
            if (!operation.IsCancellationRequested) Status = Text.Error(error);
        }
        finally
        {
            if (ReferenceEquals(_operation, operation))
            {
                if (operation.IsCancellationRequested) Status = Text.Get("DbSyncCanceled");
                _operation = null;
                NotifyCommands();
            }
        }
    }

    private void CheckAll(bool value)
    {
        _batchChecking = true;
        try { foreach (var item in DifferenceItems) item.IsChecked = value; }
        finally { _batchChecking = false; }
        CheckChanged();
    }

    private void CheckChanged()
    {
        if (_batchChecking) return;
        _selectedCount = DifferenceItems.Count(item => item.IsChecked);
        OnPropertyChanged(nameof(SelectionSummary));
        NotifyCommands();
    }

    private void Preview()
    {
        var selected = DifferenceItems.Where(item => item.IsChecked).ToArray();
        _approvedIndices = selected.Select(item => item.Index).ToArray();
        PreviewItems = selected.Select(item => item.Difference).ToArray();
        SetStep(Step.Preview);
    }

    private void RememberSelection()
    {
        if (IsResult) _rememberedKeys = [];
        else if (IsSelecting && _plan is not null)
            _rememberedKeys = DifferenceItems.Where(i => i.IsChecked && i.Difference.ChangeKey.Length > 0)
                .Select(i => i.Difference.ChangeKey).ToHashSet(StringComparer.Ordinal);
    }

    private void Back()
    {
        if (IsPreviewing)
        {
            _approvedIndices = [];
            PreviewItems = [];
            SetStep(Step.Selection);
            return;
        }
        RememberSelection();
        _operation?.Cancel();
        _operation = null;
        ClearPlan();
        Status = AppliedNotice = "";
        SetStep(Step.Setup);
    }

    private async Task ApplyAsync()
    {
        if (!IsPreviewing || !CanChoose || _plan is not { } plan || _approvedIndices.Length == 0) return;
        var indices = _approvedIndices;
        var prompt = Text.Format("DbSyncConfirmSelected", indices.Length, Source.Describe(), Target.Describe());
        if (!_confirm(prompt) || _disposed || !IsPreviewing || !ReferenceEquals(_approvedIndices, indices) || !VerifyEndpointLabels()) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        IsApplying = true;
        AppliedNotice = "";
        Status = Text.Get("DbSyncApplying");
        SetStep(Step.Result);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await _service.ApplyAsync(plan, indices, operation.Token);
            AppliedNotice = Text.Get("DbSyncSuccess");
            Status = Text.Format("DbSyncCompletedSelected", indices.Length, Target.Describe(), Stopwatch.GetElapsedTime(started).TotalSeconds);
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
            _approvedIndices = [];
            _plan = null;
            NotifyCommands();
        }
    }

    // 云同步可能在弹窗期间更新本地实例，旧地址对应的选择及批准不能用于新地址。
    private bool VerifyEndpointLabels()
    {
        try
        {
            var latest = _service.GetInstances();
            bool Current(InstanceSummary? shown) => shown is not null && latest.Any(item => item.Id == shown.Id
                && item.TypeId == shown.TypeId && item.ProviderId == shown.ProviderId
                && item.Name == shown.Name && item.ConnectionAddress == shown.ConnectionAddress);
            if (Current(Source.Instance) && Current(Target.Instance)) return true;
            BackToSetup();
            _instances = latest.ToArray();
            Source.Instance = null;
            Target.Instance = null;
            Source.SetInstances(_instances);
            Target.SetInstances(_instances);
            Status = Text.Get("DbSyncSelectionInvalid");
        }
        catch (Exception error)
        {
            BackToSetup();
            Status = Text.Error(error);
        }
        NotifyCommands();
        return false;
    }

    private void BackToSetup()
    {
        _operation?.Cancel();
        _operation = null;
        ClearPlan();
        SetStep(Step.Setup);
    }

    private void ClearPlan()
    {
        _plan = null;
        _approvedIndices = [];
        DifferenceItems = [];
        PreviewItems = [];
        _eligibleCount = _selectedCount = 0;
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanChoose));
        OnPropertyChanged(nameof(CanSaveProfile));
        NextCommand.NotifyCanExecuteChanged();
        BackCommand.NotifyCanExecuteChanged();
        SwapCommand.NotifyCanExecuteChanged();
        CompareCommand.NotifyCanExecuteChanged();
        ApplyCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        SelectAllCommand.NotifyCanExecuteChanged();
        SelectNoneCommand.NotifyCanExecuteChanged();
        ToggleOptionsCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _disposed = true;
        _operation?.Cancel();
        Source.Dispose();
        Target.Dispose();
        ClearPlan();
    }

    internal sealed record ModeOption(DatabaseSyncMode Value, string Label);
}
