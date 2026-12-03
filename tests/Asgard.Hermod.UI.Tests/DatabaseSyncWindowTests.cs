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
    [InlineData("en", UiTheme.Light)]
    [InlineData("en", UiTheme.Dark)]
    [InlineData("zh-Hans", UiTheme.Light)]
    [InlineData("zh-Hans", UiTheme.Dark)]
    public Task Window_SelectsReviewsAndConfirmsTheDisplayedDirection(string language, UiTheme theme) => fixture.RunAsync(async () =>
    {
        Text.SetApplicationCulture(CultureInfo.GetCultureInfo(language));
        var themes = new ThemeService(Application.Current.Resources);
        themes.SetTheme(theme);
        var service = new SyncService();
        var window = new DatabaseSyncWindow(service);
        WindowPreviewCapture.Show(window);
        try
        {
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var model = Assert.IsType<DatabaseSyncViewModel>(window.DataContext);
            var source = Pickers(window, model.Source);
            var target = Pickers(window, model.Target);
            Assert.Equal(3, source.Length);
            Assert.Equal(3, target.Length);
            Assert.Equal(Text.Get("DbSyncTitle"), window.Title);
            var next = ButtonNamed(window, "NextButton");
            var back = ButtonNamed(window, "BackButton");
            var swap = ButtonNamed(window, "SwapButton");
            var apply = ButtonNamed(window, "ApplyButton");
            var changes = Assert.IsType<ListBox>(window.FindName("DifferenceList"));
            var scope = Assert.IsType<SegmentedSelector>(window.FindName("ScopeSelector"));
            Assert.True(next.IsVisible);
            Assert.False(next.IsEnabled);
            Assert.False(back.IsVisible);
            Assert.False(apply.IsVisible);
            Assert.False(changes.IsVisible);
            Assert.True(swap.IsVisible);

            Assert.True(scope.IsVisible);
            scope.SelectedItem = model.Modes.Single(item => item.Value == DatabaseSyncMode.StructureAndData);
            target[0].SelectedItem = service.Instances[0];
            target[1].SelectedItem = SyncService.Development;
            target[2].SelectedItem = "public";
            source[0].SelectedItem = service.Instances[0];
            Assert.Equal(new DatabaseSyncEndpoint("pg1", SyncService.Development, "public"), model.Target.Endpoint);
            Assert.True(source[0].Focus());
            Assert.True(source[0].MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(source[1], Keyboard.FocusedElement);
            source[1].SelectedItem = SyncService.Development;
            Assert.Equal(new[] { "public", "audit" }, model.Source.Schemas);
            source[2].SelectedItem = "public";
            Assert.Equal(2, target[0].Items.Count);
            Assert.Equal(Text.Get("DbSyncSameEndpoint"), model.Status);
            Assert.False(next.IsEnabled);
            Assert.Empty(service.Previews);

            target[0].SelectedItem = service.Instances[1];
            target[1].SelectedItem = SyncService.Staging;
            target[2].SelectedItem = "audit";
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var original = Assert.Single(service.Previews);
            Assert.Equal(DatabaseSyncMode.StructureAndData, original.Mode);
            Assert.True(next.IsEnabled);
            Assert.False(model.IsReviewing);
            Assert.False(model.ApplyCommand.CanExecute(null));
            Assert.Empty(service.Applied);
            await WindowPreviewCapture.VerifyAsync(window, $"database-sync-setup-{language}-{theme}");

            WindowTestVisuals.Invoke(next);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.True(model.IsReviewing);
            Assert.Same(window.FindName("ReviewHeading"), Keyboard.FocusedElement);
            Assert.True(back.IsVisible);
            Assert.True(apply.IsVisible && apply.IsEnabled);
            Assert.False(next.IsVisible);
            Assert.False(swap.IsVisible);
            Assert.False(scope.IsVisible);
            Assert.False(source[0].IsVisible);
            Assert.False(target[0].IsVisible);
            Assert.True(changes.IsVisible);
            Assert.Equal(original.Differences.Count, changes.Items.Count);
            Assert.Contains(WindowTestVisuals.Descendants<TextBlock>(window), text => text.IsVisible && text.Text.Contains(service.Instances[0].Name, StringComparison.Ordinal));
            Assert.Contains(WindowTestVisuals.Descendants<TextBlock>(window), text => text.IsVisible && text.Text.Contains(service.Instances[1].Name, StringComparison.Ordinal));
            changes.SelectedIndex = 0;
            await WindowPreviewCapture.VerifyAsync(window, $"database-sync-review-{language}-{theme}");
            WindowTestVisuals.Invoke(back);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.Same(source[0], Keyboard.FocusedElement);
            Assert.False(model.IsReviewing);
            Assert.Equal(original.Source, model.Source.Endpoint);
            Assert.Equal(original.Target, model.Target.Endpoint);
            Assert.False(model.ApplyCommand.CanExecute(null));
            Assert.Single(service.Previews);

            WindowTestVisuals.Invoke(swap);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.Equal(2, service.Previews.Count);
            var reversed = service.Previews[1];
            Assert.Equal(original.Target, reversed.Source);
            Assert.Equal(original.Source, reversed.Target);
            Assert.Equal(original.Mode, reversed.Mode);
            Assert.Equal(reversed.Source, model.Source.Endpoint);
            Assert.Equal(reversed.Target, model.Target.Endpoint);
            Assert.False(model.ApplyCommand.CanExecute(null));
            WindowTestVisuals.Invoke(next);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.True(model.IsReviewing);
            Assert.Equal(2, service.Previews.Count);
            var canceled = RespondToConfirmation(window, false, service, reversed);
            WindowTestVisuals.Invoke(apply);
            await canceled;
            Assert.Empty(service.Applied);
            var approved = RespondToConfirmation(window, true, service, reversed);
            WindowTestVisuals.Invoke(apply);
            await approved;
            Assert.Same(reversed, Assert.Single(service.Applied));
            Assert.Equal(3, service.Previews.Count);
            Assert.False(apply.IsEnabled);
            Assert.Equal(Text.Get("DbSyncNoChanges"), model.Status);
        }
        finally { window.Close(); themes.SetTheme(UiTheme.Light); Text.SetApplicationCulture(null); }
    });

    private static Button ButtonNamed(Window window, string name) => Assert.IsType<Button>(window.FindName(name));

    private static ComboBox[] Pickers(Window window, DatabaseSyncSideViewModel side) =>
        WindowTestVisuals.Descendants<ComboBox>(window).Where(box => ReferenceEquals(box.DataContext, side)).ToArray();

    [Fact]
    public Task MySqlUsesEachSelectedDatabaseWithoutASchemaPicker() => fixture.RunAsync(async () =>
    {
        Text.SetApplicationCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        var themes = new ThemeService(Application.Current.Resources);
        themes.SetTheme(UiTheme.Light);
        var service = new SyncService
        {
            Instances =
            [
                new("mysql-qa", "订单测试库", "", "", [], TypeId: "mysql", ProviderId: "mysql.direct") { ConnectionAddress = "mysql-qa.internal:3306" },
                new("mysql-stage", "订单预发布库", "", "", [], TypeId: "mysql", ProviderId: "mysql.direct") { ConnectionAddress = "mysql-stage.internal:3306" }
            ]
        };
        var window = new DatabaseSyncWindow(service);
        WindowPreviewCapture.Show(window);
        try
        {
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var model = Assert.IsType<DatabaseSyncViewModel>(window.DataContext);
            var source = Pickers(window, model.Source);
            var target = Pickers(window, model.Target);
            source[0].SelectedItem = service.Instances[0];
            target[0].SelectedItem = service.Instances[1];
            var scope = Assert.IsType<SegmentedSelector>(window.FindName("ScopeSelector"));
            scope.SelectedItem = model.Modes.Single(item => item.Value == DatabaseSyncMode.StructureAndData);
            source[1].SelectedItem = "orders_qa";
            target[1].SelectedItem = SyncService.Staging;
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.Equal(2, source.Count(item => item.IsVisible));
            Assert.Equal(2, target.Count(item => item.IsVisible));
            var plan = Assert.Single(service.Previews);
            Assert.Equal(new DatabaseSyncEndpoint("mysql-qa", "orders_qa", "orders_qa"), plan.Source);
            Assert.Equal(new DatabaseSyncEndpoint("mysql-stage", SyncService.Staging, SyncService.Staging), plan.Target);
            foreach (var instance in service.Instances)
                Assert.Contains(WindowTestVisuals.Descendants<TextBlock>(window), block => block.IsVisible && block.Text == instance.ConnectionAddress);
            var next = ButtonNamed(window, "NextButton");
            Assert.True(next.IsEnabled && next.IsVisible);
            Assert.False(ButtonNamed(window, "ApplyButton").IsVisible);
            await WindowPreviewCapture.VerifyAsync(window, "database-sync-mysql-zh-Hans-Light");
            WindowTestVisuals.Invoke(next);
            Assert.True(model.IsReviewing);
            Assert.Same(plan.Differences, model.Differences);
            Assert.Empty(service.Applied);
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
            var next = ButtonNamed(window, "NextButton");
            Assert.True(next.Focus());
            Assert.True(WindowTestVisuals.ScreenBounds(WindowTestVisuals.Frame(window)).Contains(WindowTestVisuals.ScreenBounds(next)));
            WindowTestVisuals.Invoke(next);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var list = Assert.IsType<ListBox>(window.FindName("DifferenceList"));
            var detail = Assert.IsType<TextBox>(window.FindName("DifferenceDetail"));
            list.SelectedIndex = -1;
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
            WindowTestVisuals.Invoke(ButtonNamed(window, "BackButton"));
            model.Source.Database = null;
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.False(list.IsVisible);
            Assert.Empty(detail.Text);
        }
        finally { window.Close(); }
    });

    private static Task RespondToConfirmation(Window owner, bool accept, SyncService service, DatabaseSyncPlan reviewed)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = owner.OwnedWindows.OfType<ConfirmationDialog>().Single();
            try
            {
                string Scope(DatabaseSyncEndpoint endpoint)
                {
                    var instance = service.Instances.Single(item => item.Id == endpoint.InstanceId);
                    return Text.Format("DbSyncScopeFormat", instance.Name, instance.ConnectionAddress, endpoint.Database, endpoint.Schema);
                }
                string prompt = Text.Format("DbSyncConfirm", Scope(reviewed.Source), Scope(reviewed.Target));
                Assert.Contains(WindowTestVisuals.Descendants<TextBlock>(dialog), message => message.Text == prompt);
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
        model.Target.Database = SyncService.Development;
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
    public Task SwappingWhileComparingDiscardsTheLateOriginalDirection() => fixture.RunOffscreenAsync(async () =>
    {
        var pending = new TaskCompletionSource<DatabaseSyncPlan>();
        var service = new SyncService { DelayPreview = pending };
        using var model = new DatabaseSyncViewModel(service, _ => true);
        SelectPostgres(model, service);
        var original = Assert.Single(service.Previews);
        Assert.True(model.SwapCommand.CanExecute(null));
        model.SwapCommand.Execute(null);
        var reversed = Assert.Single(service.Previews, plan => plan.Source == original.Target && plan.Target == original.Source);
        Assert.Equal(2, service.Previews.Count);
        pending.SetResult(new(original.Source, original.Target, original.Mode, [new("obsolete", "", true)]));
        await WpfTestFixture.DrainDispatcherAsync();
        Assert.DoesNotContain(model.Differences, difference => difference.Table == "obsolete");
        model.NextCommand.Execute(null);
        await model.ApplyCommand.ExecuteAsync();
        Assert.Same(reversed, Assert.Single(service.Applied));
    });

    [Fact]
    public Task FailedWriteRequiresNewPreviewAndHidesSdkDetails() => fixture.RunOffscreenAsync(async () =>
    {
        var service = new SyncService { FailApply = true };
        using var model = new DatabaseSyncViewModel(service, _ => true);
        SelectPostgres(model, service);
        model.NextCommand.Execute(null);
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
        model.NextCommand.Execute(null);
        await model.ApplyCommand.ExecuteAsync();
        Assert.Empty(service.Applied);
        Assert.Empty(model.Differences);
        Assert.Null(model.Source.Instance);
        Assert.False(model.ApplyCommand.CanExecute(null));
    });

    private static void SelectPostgres(DatabaseSyncViewModel model, SyncService service)
    {
        model.Source.Instance = service.Instances[0];
        model.Source.Database = SyncService.Development;
        model.Source.Schema = "public";
        model.Target.Instance = service.Instances[1];
        model.Target.Database = SyncService.Staging;
        model.Target.Schema = "audit";
    }

    private sealed class SyncService : IDatabaseSyncService
    {
        internal const string Development = "orders_dev";
        internal const string Staging = "orders_stage";
        internal InstanceSummary[] Instances { get; init; } =
        [
            new("pg1", "订单开发库", "", "", [], TypeId: "postgresql") { ConnectionAddress = "pg-dev.example:5432" },
            new("pg2", "订单预发布库", "", "", [], TypeId: "postgresql") { ConnectionAddress = "pg-stage.example:5432" },
            new("my", "Store", "", "", [], TypeId: "mysql")
        ];
        internal IReadOnlyList<DatabaseSyncDifference>? Differences { get; init; }
        internal List<DatabaseSyncPlan> Previews { get; } = [];
        internal List<DatabaseSyncPlan> Applied { get; } = [];
        internal TaskCompletionSource<DatabaseSyncPlan>? DelayPreview { get; set; }
        internal TaskCompletionSource<IReadOnlyList<string>>? DelaySchemas { get; set; }
        internal bool FailApply { get; init; }
        public IReadOnlyList<InstanceSummary> GetInstances() => Instances;
        public Task<IReadOnlyList<string>> ListDatabasesAsync(string instanceId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(IsMySql(instanceId) ? ["orders_qa", Staging] : [Development, Staging]);
        private bool IsMySql(string instanceId) => Instances.Single(item => item.Id == instanceId).TypeId == "mysql";
        public Task<IReadOnlyList<string>> ListSchemasAsync(string instanceId, string database, CancellationToken token)
        {
            if (DelaySchemas is not { } delay)
                return Task.FromResult<IReadOnlyList<string>>(IsMySql(instanceId) ? [database] : ["public", "audit"]);
            DelaySchemas = null;
            return delay.Task;
        }
        public Task<DatabaseSyncPlan> CompareAsync(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target,
            DatabaseSyncMode mode, CancellationToken token)
        {
            IReadOnlyList<DatabaseSyncDifference> differences = Differences ??
            [
                new("orders", Text.Format("DbSyncAddColumn", "shipped_at"), true)
                { Detail = $"ALTER TABLE \"{target.Schema}\".\"orders\"\nADD COLUMN \"shipped_at\" timestamp with time zone;" },
                new("products", Text.Format("DbSyncRowCounts", 12, 3), true),
                new("retired_skus", Text.Get("DbSyncTargetTable"), false)
            ];
            var plan = new DatabaseSyncPlan(source, target, mode, FailApply || Applied.Count == 0 ? differences : []);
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
