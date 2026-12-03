using System.IO;
using System.Text.Json;
using Asgard.Hermod.UI.Models;
using Text = Asgard.Hermod.Abstractions.Localization.Text;

namespace Asgard.Hermod.UI.Tests;

/// <summary>配置文件只恢复连接、比较选项与曾勾选的对象；读取文件不会代替执行确认。</summary>
[Collection(WpfTestCollection.Name)]
public sealed class DatabaseSyncProfileTests(WpfTestFixture fixture)
{
    [Fact]
    public Task ReloadRestoresPairAndCheckedObjectsButRequiresAFreshComparison() => fixture.RunOffscreenAsync(async () =>
    {
        var service = new ProfilesService();
        using var setup = new DatabaseSyncViewModel(service, _ => true);
        setup.Source.Instance = service.Instances[0];
        setup.Source.Database = "left";
        setup.Target.Instance = service.Instances[1];
        setup.Target.Database = "right";
        setup.Mode = setup.Modes.Single(item => item.Value == DatabaseSyncMode.Data);
        setup.CompareCommand.Execute(null);
        setup.DifferenceItems[1].IsChecked = false;
        setup.BackCommand.Execute(null);

        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".hermod-sync.json");
        try
        {
            await setup.SaveProfileAsync(path);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
            Assert.Equal(["one"], json.RootElement.GetProperty("IncludedChanges").EnumerateArray().Select(e => e.GetString()));
            Assert.DoesNotContain("private.example", json.RootElement.GetRawText());
            Assert.DoesNotContain("ALTER TABLE", json.RootElement.GetRawText());
            using var restored = new DatabaseSyncViewModel(service, _ => true);
            await restored.LoadProfileAsync(path);
            Assert.True(restored.IsSetup);
            Assert.Equal(setup.Source.Endpoint, restored.Source.Endpoint);
            Assert.Equal(setup.Target.Endpoint, restored.Target.Endpoint);
            Assert.Equal(DatabaseSyncMode.Data, restored.Mode.Value);
            Assert.Equal(1, service.Comparisons);
            Assert.Equal(0, service.Writes);
            Assert.False(restored.ApplyCommand.CanExecute(null));
            restored.CompareCommand.Execute(null);
            Assert.Equal(2, service.Comparisons);
            Assert.Equal([true, false], restored.DifferenceItems.Select(item => item.IsChecked));
            Assert.Equal(0, service.Writes);

            restored.BackCommand.Execute(null);
            var invalid = new DatabaseSyncProfile(1, setup.Source.Endpoint!, setup.Target.Endpoint! with { Database = "removed" }, setup.Mode.Value);
            await invalid.SaveAsync(path, TestContext.Current.CancellationToken);
            await restored.LoadProfileAsync(path);
            Assert.Equal(Text.Get("DbSyncProfileMissing"), restored.Status);
            Assert.Equal(setup.Target.Endpoint, restored.Target.Endpoint);
            Assert.Equal(2, service.Comparisons);
        }
        finally { File.Delete(path); }
    });

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Version\":12,\"Source\":null,\"Target\":null,\"Mode\":\"Structure\"}")]
    [InlineData("password=do-not-display")]
    public async Task MalformedProfilesReturnLocalizedValidationErrors(string content)
    {
        string path = Path.GetTempFileName();
        var token = TestContext.Current.CancellationToken;
        try
        {
            await File.WriteAllTextAsync(path, content, token);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseSyncProfile.LoadAsync(path, token));
            Assert.Equal("DbSyncProfileInvalid", error.Data["Hermod.ResourceKey"]);
            Assert.DoesNotContain("password", Text.Error(error));
        }
        finally { File.Delete(path); }
    }

    private sealed class ProfilesService : IDatabaseSyncService
    {
        internal InstanceSummary[] Instances { get; } = [new("a", "QA", "", "", [], TypeId: "mysql") { ConnectionAddress = "private.example:3306" },
            new("b", "Stage", "", "", [], TypeId: "mysql")];
        internal int Comparisons { get; private set; }
        internal int Writes { get; private set; }
        public IReadOnlyList<InstanceSummary> GetInstances() => Instances;
        public Task<IReadOnlyList<string>> ListDatabasesAsync(string instanceId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(["left", "right"]);
        public Task<IReadOnlyList<string>> ListSchemasAsync(string instanceId, string database, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>([database]);
        public Task<DatabaseSyncPlan> CompareAsync(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target, DatabaseSyncMode mode, CancellationToken token)
        {
            Comparisons++;
            return Task.FromResult(new DatabaseSyncPlan(source, target, mode,
                [new("orders", "", true) { ChangeKey = "one" }, new("items", "", true) { ChangeKey = "two" }]));
        }
        public Task ApplyAsync(DatabaseSyncPlan plan, CancellationToken token) => throw new NotSupportedException();
        public Task ApplyAsync(DatabaseSyncPlan plan, IReadOnlyList<int> selectedIndices, CancellationToken token)
        {
            Writes++;
            return Task.CompletedTask;
        }
    }
}
