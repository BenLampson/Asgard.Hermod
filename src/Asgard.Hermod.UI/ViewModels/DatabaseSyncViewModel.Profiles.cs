namespace Asgard.Hermod.UI.ViewModels;

internal sealed partial class DatabaseSyncViewModel
{
    private bool _installingProfile;

    internal async Task SaveProfileAsync(string path)
    {
        if (!CanSaveProfile || !VerifyEndpointLabels()) return;
        var profile = new DatabaseSyncProfile(1, Source.Endpoint!, Target.Endpoint!, Mode.Value)
        {
            IncludedChanges = _rememberedKeys?.Order(StringComparer.Ordinal).ToArray()
        };
        using var operation = new CancellationTokenSource();
        _operation = operation;
        NotifyCommands();
        try
        {
            await profile.SaveAsync(path, operation.Token);
            if (!_disposed) Status = Text.Get("DbSyncProfileSaved");
        }
        catch (Exception error) { if (!_disposed) Status = Text.Error(error); }
        finally
        {
            _operation = null;
            NotifyCommands();
        }
    }

    internal async Task LoadProfileAsync(string path)
    {
        if (!IsSetup || !CanChoose) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        Status = Text.Get("DbSyncProfileLoading");
        NotifyCommands();
        try
        {
            var profile = await DatabaseSyncProfile.LoadAsync(path, operation.Token);
            var instances = _service.GetInstances().ToArray();
            var source = instances.SingleOrDefault(i => i.Id == profile.Source.InstanceId);
            var target = instances.SingleOrDefault(i => i.Id == profile.Target.InstanceId);
            if (source is null || target is null || source.TypeId != target.TypeId)
                throw Text.Exception("DbSyncProfileMissing");

            // 两端均通过实时目录核验后再一起显示。无效或已删除的库不能替换当前选择。
            var catalogs = await Task.WhenAll(CheckCatalogAsync(profile.Source, operation.Token),
                CheckCatalogAsync(profile.Target, operation.Token));
            operation.Token.ThrowIfCancellationRequested();
            _operation = null;
            _installingProfile = true;
            try
            {
                _instances = instances;
                Source.SetInstances(instances);
                Source.InstallSelection(source, profile.Source, catalogs[0].Databases, catalogs[0].Schemas);
                Target.SetInstances(TargetChoices());
                Target.InstallSelection(target, profile.Target, catalogs[1].Databases, catalogs[1].Schemas);
                Mode = Modes.Single(m => m.Value == profile.Mode);
            }
            finally { _installingProfile = false; }
            ClearPlan();
            _rememberedKeys = profile.IncludedChanges?.ToHashSet(StringComparer.Ordinal);
            Status = Text.Get("DbSyncProfileLoaded");
        }
        catch (Exception error) { if (!_disposed) Status = Text.Error(error); }
        finally
        {
            _operation = null;
            NotifyCommands();
        }
    }

    private async Task<(IReadOnlyList<string> Databases, IReadOnlyList<string> Schemas)> CheckCatalogAsync(
        DatabaseSyncEndpoint endpoint, CancellationToken token)
    {
        var databases = await _service.ListDatabasesAsync(endpoint.InstanceId, token);
        if (!databases.Contains(endpoint.Database, StringComparer.Ordinal)) throw Text.Exception("DbSyncProfileMissing");
        var schemas = await _service.ListSchemasAsync(endpoint.InstanceId, endpoint.Database, token);
        if (!schemas.Contains(endpoint.Schema, StringComparer.Ordinal)) throw Text.Exception("DbSyncProfileMissing");
        return (databases, schemas);
    }
}
