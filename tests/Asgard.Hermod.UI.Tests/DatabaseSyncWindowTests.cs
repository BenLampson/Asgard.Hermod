using System.Globalization;
using System.Windows.Input;
using Asgard.Hermod.UI.Views.Dialogs;
using Text = Asgard.Hermod.Abstractions.Localization.Text;

namespace Asgard.Hermod.UI.Tests;

/// <summary>验证双端选择、确认、重新比较、晚到结果及真实窗口的键盘入口。</summary>
[Collection(WpfTestCollection.Name)]
public sealed class DatabaseSyncWindowTests(WpfTestFixture fixture)
{
    [Theory]
    [InlineData("en", 680)]
    [InlineData("zh-Hans", 880)]
    public Task Window_PreviewsSelectedPairAndRequiresConfirmation(string language, int width) => fixture.RunAsync(async () =>
    {
        Text.SetApplicationCulture(CultureInfo.GetCultureInfo(language));
        var service = new SyncService();
        var window = new DatabaseSyncWindow(service) { Width = width, Height = 600 };
        WindowPreviewCapture.Show(window);
        try
        {
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var model = Assert.IsType<DatabaseSyncViewModel>(window.DataContext);
            var source = WindowTestVisuals.Descendants<ComboBox>(window).Where(item => ReferenceEquals(item.DataContext, model.Source)).ToArray();
            var target = WindowTestVisuals.Descendants<ComboBox>(window).Where(item => ReferenceEquals(item.DataContext, model.Target)).ToArray();
            Assert.Equal(3, source.Length);
            Assert.Equal(3, target.Length);
            Assert.Equal(Text.Get("DbSyncTitle"), window.Title);
            Assert.True(source[0].Focusable);
            Assert.True(source[0].Focus());
            Assert.True(source[0].MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(source[1], Keyboard.FocusedElement);
            var apply = Assert.IsType<Button>(window.FindName("ApplyButton"));
            Assert.False(apply.IsEnabled);
            source[0].SelectedItem = service.Instances[0];
            source[1].SelectedItem = "dev";
            Assert.Equal(new[] { "public", "audit" }, model.Source.Schemas);
            source[2].SelectedItem = "public";
            Assert.Equal(2, target[0].Items.Count);
            target[0].SelectedItem = service.Instances[0];
            target[1].SelectedItem = "dev";
            target[2].SelectedItem = "public";
            Assert.Equal(Text.Get("DbSyncSameEndpoint"), model.Status);
            Assert.False(apply.IsEnabled);
            target[1].SelectedItem = "stage";
            target[2].SelectedItem = "public";
            Assert.Single(service.Previews);
            Assert.Empty(service.Applied);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.True(apply.IsEnabled);
            Assert.Contains(WindowTestVisuals.Descendants<TextBlock>(window), block => block.Text == "inventory");
            var reviewed = service.Previews.Single();
            var canceled = RespondToConfirmation(window, false, reviewed);
            WindowTestVisuals.Invoke(apply);
            await canceled;
            Assert.Empty(service.Applied);
            var approved = RespondToConfirmation(window, true, reviewed);
            WindowTestVisuals.Invoke(apply);
            await approved;
            Assert.Same(reviewed, Assert.Single(service.Applied));
            Assert.Equal(2, service.Previews.Count);
            Assert.False(apply.IsEnabled);
            Assert.Equal(Text.Get("DbSyncNoChanges"), model.Status);
            await WindowPreviewCapture.VerifyAsync(window, "database-sync-" + language);
        }
        finally { window.Close(); Text.SetApplicationCulture(null); }
    });

    [Fact]
    public Task SelectedDifferenceShowsCopyableDetailsAtMinimumSize() => fixture.RunAsync(async () =>
    {
        const string statement = "ALTER TABLE \"audit\".\"inventory\"\r\nADD COLUMN \"数量\" integer";
        var service = new SyncService
        {
            Differences = [new("inventory", "数量", true) { Detail = statement }, new("inventory", "id", false)]
        };
        var window = new DatabaseSyncWindow(service);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        WindowPreviewCapture.Show(window);
        try
        {
            var model = Assert.IsType<DatabaseSyncViewModel>(window.DataContext);
            SelectPostgres(model, service);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var list = Assert.IsType<ListBox>(window.FindName("DifferenceList"));
            var detail = Assert.IsType<TextBox>(window.FindName("DifferenceDetail"));
            Assert.False(detail.IsVisible);
            var item = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.True(item.Focus());
            list.SelectedIndex = 0;
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.True(detail.IsVisible);
            Assert.True(detail.IsReadOnly);
            Assert.True(item.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(detail, Keyboard.FocusedElement);
            detail.SelectAll();
            Assert.Equal(statement, detail.SelectedText);
            await WpfTestFixture.DrainDispatcherAsync();
            var frame = WindowTestVisuals.Frame(window);
            var position = detail.TranslatePoint(new Point(), frame);
            Assert.InRange(position.Y, window.CaptionHeight, window.Height - 56 - detail.ActualHeight + 1);
            Assert.InRange(position.X + detail.ActualWidth, 1, frame.ActualWidth);
            list.SelectedIndex = 1;
            Assert.False(detail.IsVisible);
            Assert.Empty(detail.Text);
            list.SelectedIndex = 0;
            model.Source.Database = null;
            Assert.False(detail.IsVisible);
            Assert.Empty(detail.Text);
        }
        finally { window.Close(); }
    });

    private static Task RespondToConfirmation(Window owner, bool accept, DatabaseSyncPlan reviewed)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = owner.OwnedWindows.OfType<ConfirmationDialog>().Single();
            try
            {
                var message = WindowTestVisuals.Descendants<TextBlock>(dialog).Single(item => item.Text.Contains("pg.example", StringComparison.Ordinal));
                Assert.Contains(reviewed.Source.Database, message.Text);
                Assert.Contains(reviewed.Target.Database, message.Text);
                var expected = Text.Get(accept ? "DbSyncApply" : "Cancel");
                var button = WindowTestVisuals.Descendants<Button>(dialog).Single(item => Equals(item.Content, expected));
                WindowTestVisuals.Invoke(button);
                completion.SetResult();
            }
            catch (Exception error) { dialog.Close(); completion.SetException(error); }
        }));
        return completion.Task;
    }

    [Fact]
    public Task SupersededReadsCannotRestoreOldPlanOrSchemas() => fixture.RunOffscreenAsync(async () =>
    {
        var service = new SyncService();
        using var model = new DatabaseSyncViewModel(service, _ => true);
        var late = new TaskCompletionSource<DatabaseSyncPlan>();
        service.DelayPreview = late;
        SelectPostgres(model, service);
        var old = Assert.Single(service.Previews);
        model.Mode = model.Modes.Single(item => item.Value == DatabaseSyncMode.Data);
        var current = service.Previews.Last();
        Assert.NotSame(old, current);
        late.SetResult(new(old.Source, old.Target, old.Mode, [new("obsolete", "", true)]));
        await WpfTestFixture.DrainDispatcherAsync();
        Assert.DoesNotContain(model.Differences, item => item.Table == "obsolete");
        var schemas = new TaskCompletionSource<IReadOnlyList<string>>();
        service.DelaySchemas = schemas;
        model.Target.Database = "dev";
        Assert.False(model.ApplyCommand.CanExecute(null));
        model.Source.Instance = service.Instances[2];
        Assert.Null(model.Target.Instance);
        Assert.Empty(model.Differences);
        schemas.SetResult(["obsolete"]);
        await WpfTestFixture.DrainDispatcherAsync();
        Assert.Empty(model.Target.Schemas);
        Assert.Equal(service.Instances[2], Assert.Single(model.Target.Instances));
    });

    [Fact]
    public Task FailedWriteRequiresNewPreviewAndHidesSdkDetails() => fixture.RunOffscreenAsync(async () =>
    {
        var service = new SyncService { FailApply = true };
        using var model = new DatabaseSyncViewModel(service, _ => true);
        SelectPostgres(model, service);
        await model.ApplyCommand.ExecuteAsync();
        Assert.Single(service.Applied);
        Assert.False(model.ApplyCommand.CanExecute(null));
        Assert.DoesNotContain("TEST-SECRET", model.Status);
        Assert.NotEmpty(model.AppliedNotice);
        model.CompareCommand.Execute(null);
        Assert.Empty(model.AppliedNotice);
        Assert.Equal(2, service.Previews.Count);
        Assert.True(model.ApplyCommand.CanExecute(null));
    });

    [Fact]
    public Task AddressChangeDuringConfirmationRevokesPreview() => fixture.RunOffscreenAsync(async () =>
    {
        var service = new SyncService();
        using var model = new DatabaseSyncViewModel(service, _ =>
        {
            service.Instances[1] = service.Instances[1] with { ConnectionAddress = "different.example:5432" };
            return true;
        });
        SelectPostgres(model, service);
        await model.ApplyCommand.ExecuteAsync();
        Assert.Empty(service.Applied);
        Assert.Empty(model.Differences);
        Assert.Null(model.Source.Instance);
        Assert.False(model.ApplyCommand.CanExecute(null));
    });

    private static void SelectPostgres(DatabaseSyncViewModel model, SyncService service)
    {
        model.Source.Instance = service.Instances[0];
        model.Source.Database = "dev";
        model.Source.Schema = "public";
        model.Target.Instance = service.Instances[1];
        model.Target.Database = "stage";
        model.Target.Schema = "audit";
    }

    private sealed class SyncService : IDatabaseSyncService
    {
        internal InstanceSummary[] Instances { get; } =
        [
            new("pg1", "Development", "", "", [], TypeId: "postgresql") { ConnectionAddress = "pg.example:5432" },
            new("pg2", "Reports", "", "", [], TypeId: "postgresql") { ConnectionAddress = "pg2.example:5432" },
            new("my", "Store", "", "", [], TypeId: "mysql")
        ];
        internal IReadOnlyList<DatabaseSyncDifference> Differences { get; init; } = [new("inventory", "inventory_id", true)];
        internal List<DatabaseSyncPlan> Previews { get; } = [];
        internal List<DatabaseSyncPlan> Applied { get; } = [];
        internal TaskCompletionSource<DatabaseSyncPlan>? DelayPreview { get; set; }
        internal TaskCompletionSource<IReadOnlyList<string>>? DelaySchemas { get; set; }
        internal bool FailApply { get; init; }
        public IReadOnlyList<InstanceSummary> GetInstances() => Instances;
        public Task<IReadOnlyList<string>> ListDatabasesAsync(string instanceId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(["dev", "stage"]);
        public Task<IReadOnlyList<string>> ListSchemasAsync(string instanceId, string database, CancellationToken token)
        {
            if (DelaySchemas is not { } delay)
                return Task.FromResult<IReadOnlyList<string>>(instanceId == "my" ? [database] : ["public", "audit"]);
            DelaySchemas = null;
            return delay.Task;
        }
        public Task<DatabaseSyncPlan> CompareAsync(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target,
            DatabaseSyncMode mode, CancellationToken token)
        {
            var plan = new DatabaseSyncPlan(source, target, mode, FailApply || Applied.Count == 0 ? Differences : []);
            Previews.Add(plan);
            if (DelayPreview is not { } delay) return Task.FromResult(plan);
            DelayPreview = null;
            return delay.Task;
        }
        public Task ApplyAsync(DatabaseSyncPlan plan, CancellationToken token)
        {
            Applied.Add(plan);
            return FailApply ? Task.FromException(new InvalidOperationException("TEST-SECRET")) : Task.CompletedTask;
        }
    }
}
