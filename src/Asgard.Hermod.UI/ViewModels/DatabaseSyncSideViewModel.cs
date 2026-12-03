namespace Asgard.Hermod.UI.ViewModels;

/// <summary>独立管理同步一侧的实例、库及模式。目录读取使用独立的取消令牌，切换选择会丢弃旧结果。</summary>
internal sealed class DatabaseSyncSideViewModel : ObservableObject, IDisposable
{
    private readonly IDatabaseSyncService _service;
    private readonly Action _changed;
    private readonly Func<bool> _canChange;
    private CancellationTokenSource? _loading;
    private bool _disposed;
    private bool _installingCatalog;

    internal DatabaseSyncSideViewModel(IDatabaseSyncService service, Action changed, Func<bool> canChange)
    {
        _service = service;
        _changed = changed;
        _canChange = canChange;
        ReloadCommand = new AsyncRelayCommand(_ => LoadAsync());
    }

    public IReadOnlyList<InstanceSummary> Instances { get; private set; } = [];
    public IReadOnlyList<string> Databases { get; private set; } = [];
    public IReadOnlyList<string> Schemas { get; private set; } = [];
    public AsyncRelayCommand ReloadCommand { get; }
    public bool ShowRetry { get; private set => SetProperty(ref field, value); }
    public string Status { get; private set => SetProperty(ref field, value); } = "";
    public bool ShowSchemas => Instance?.TypeId == "postgresql";
    public string EngineName => Instance?.TypeId switch
    {
        "postgresql" => Text.Get("DatabaseEnginePostgreSql"),
        "mysql" => Text.Get("DatabaseEngineMySql"),
        _ => ""
    };
    public string ConnectionAddress => Instance?.ConnectionAddress ?? "";
    public string ConnectionLabel => Instance?.Name is { Length: > 0 } name ? name : Text.Get("DbSyncChooseConnection");
    public string DatabaseLabel => Database is not { } database ? Text.Get("DbSyncChooseDatabase")
        : ShowSchemas && Schema is { } schema ? Text.Format("DbSyncDatabaseSchema", database, schema) : database;
    internal DatabaseSyncEndpoint? Endpoint => Instance is { } instance && Database is { } database && Schema is { } schema
        ? new(instance.Id, database, schema) : null;

    public InstanceSummary? Instance
    {
        get;
        set
        {
            if (_disposed || !_canChange() || (value is not null && !Instances.Contains(value)) || !SetProperty(ref field, value)) return;
            CancelLoad();
            Databases = [];
            Database = null;
            OnPropertyChanged(nameof(Databases));
            OnPropertyChanged(nameof(ShowSchemas));
            OnPropertyChanged(nameof(EngineName));
            OnPropertyChanged(nameof(ConnectionAddress));
            OnPropertyChanged(nameof(ConnectionLabel));
            OnPropertyChanged(nameof(DatabaseLabel));
            _changed();
            if (value is not null && !_installingCatalog) _ = LoadAsync();
        }
    }

    public string? Database
    {
        get;
        set
        {
            if (_disposed || !_canChange() || (value is not null && !Databases.Contains(value)) || !SetProperty(ref field, value)) return;
            CancelLoad();
            Schemas = [];
            Schema = null;
            OnPropertyChanged(nameof(Schemas));
            OnPropertyChanged(nameof(DatabaseLabel));
            _changed();
            if (value is not null && !_installingCatalog) _ = LoadAsync();
        }
    }

    public string? Schema
    {
        get;
        set
        {
            if (_disposed || !_canChange() || (value is not null && !Schemas.Contains(value)) || !SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(DatabaseLabel));
            _changed();
        }
    }

    internal void SetInstances(IReadOnlyList<InstanceSummary> choices)
    {
        if (Instances.SequenceEqual(choices)) return;
        Instances = choices;
        if (Instance is not null && !Instances.Contains(Instance)) Instance = null;
        OnPropertyChanged(nameof(Instances));
    }

    internal void InstallSelection(InstanceSummary instance, DatabaseSyncEndpoint endpoint, IReadOnlyList<string> databases, IReadOnlyList<string> schemas)
    {
        CancelLoad();
        _installingCatalog = true;
        try
        {
            Instance = instance;
            Databases = databases;
            OnPropertyChanged(nameof(Databases));
            Database = endpoint.Database;
            Schemas = schemas;
            OnPropertyChanged(nameof(Schemas));
            Schema = endpoint.Schema;
        }
        finally { _installingCatalog = false; }
    }

    internal string Describe()
    {
        var instance = Instance!;
        var address = string.IsNullOrEmpty(instance.ConnectionAddress) ? Text.Get("MainAddressUnavailable") : instance.ConnectionAddress;
        return ShowSchemas ? Text.Format("DbSyncScopeFormat", instance.Name, address, Database, Schema)
            : Text.Format("DbSyncDatabaseScopeFormat", instance.Name, address, Database);
    }

    private async Task LoadAsync()
    {
        if (_disposed || Instance is not { } instance) return;
        CancelLoad();
        using var loading = new CancellationTokenSource();
        _loading = loading;
        Status = Text.Get("DbSyncLoading");
        try
        {
            var database = Database;
            var choices = database is null
                ? await _service.ListDatabasesAsync(instance.Id, loading.Token)
                : await _service.ListSchemasAsync(instance.Id, database, loading.Token);
            if (loading.IsCancellationRequested) return;
            Status = choices.Count == 0 ? Text.Get(database is null ? "DbSyncNoDatabases" : "DbSyncNoSchemas") : "";
            ShowRetry = choices.Count == 0;
            if (database is null)
            {
                Databases = choices;
                OnPropertyChanged(nameof(Databases));
                if (choices.Count == 1) Database = choices[0];
            }
            else
            {
                Schemas = choices;
                OnPropertyChanged(nameof(Schemas));
                if (choices.Count == 1) Schema = choices[0];
            }
        }
        catch (Exception error)
        {
            if (loading.IsCancellationRequested) return;
            Status = Text.Error(error);
            ShowRetry = true;
        }
        finally
        {
            if (ReferenceEquals(_loading, loading)) _loading = null;
        }
    }

    private void CancelLoad()
    {
        _loading?.Cancel();
        _loading = null;
        Status = "";
        ShowRetry = false;
    }

    public void Dispose()
    {
        _disposed = true;
        CancelLoad();
    }
}
