using System.Globalization;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using Asgard.Hermod.UI.Views.Dialogs;
using Text = Asgard.Hermod.Abstractions.Localization.Text;

namespace Asgard.Hermod.UI.Tests;

/// <summary>通过真实控件验证显式对比、勾选子集、确认预览及写入结果。</summary>
[Collection(WpfTestCollection.Name)]
public sealed partial class DatabaseSyncWindowTests(WpfTestFixture fixture)
{
    [Theory]
    [InlineData("en", UiTheme.Light)]
    [InlineData("en", UiTheme.Dark)]
    [InlineData("zh-Hans", UiTheme.Light)]
    [InlineData("zh-Hans", UiTheme.Dark)]
    public Task MySqlComparesOnlyOnRequestAndSubmitsThePreviewedSubset(string language, UiTheme theme) => fixture.RunAsync(async () =>
    {
        Text.SetApplicationCulture(CultureInfo.GetCultureInfo(language));
        var themes = new ThemeService(Application.Current.Resources);
        themes.SetTheme(theme);
        var service = SyncService.MySql();
        var window = new DatabaseSyncWindow(service);
        WindowPreviewCapture.Show(window);
        try
        {
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var model = Assert.IsType<DatabaseSyncViewModel>(window.DataContext);
            var source = Pickers(window, model.Source);
            var target = Pickers(window, model.Target);
            var compare = ButtonNamed(window, "CompareButton");
            var next = ButtonNamed(window, "NextButton");
            var back = ButtonNamed(window, "BackButton");
            var apply = ButtonNamed(window, "ApplyButton");
            var options = ButtonNamed(window, "OptionsButton");
            var scope = Assert.IsType<SegmentedSelector>(window.FindName("ScopeSelector"));
            var differences = Assert.IsType<ListBox>(window.FindName("DifferenceList"));
            var preview = Assert.IsType<ListBox>(window.FindName("PreviewList"));
            Assert.True(compare.IsVisible);
            Assert.False(compare.IsEnabled);
            Assert.False(next.IsVisible || apply.IsVisible || differences.IsVisible);
            Assert.True(ButtonNamed(window, "LoadProfileButton").IsVisible);
            Assert.True(ButtonNamed(window, "SaveProfileButton").IsVisible);
            Assert.False(scope.IsVisible);
            WindowTestVisuals.Invoke(options);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.True(scope.IsVisible);
            scope.SelectedItem = model.Modes.Single(item => item.Value == DatabaseSyncMode.Structure);
            WindowTestVisuals.Invoke(options);

            target[0].SelectedItem = service.Instances[1];
            target[1].SelectedItem = SyncService.Staging;
            source[0].SelectedItem = service.Instances[0];
            Assert.True(source[0].Focus());
            Assert.True(source[0].MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(source[1], Keyboard.FocusedElement);
            source[1].SelectedItem = SyncService.Testing;
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.Equal(2, source.Count(item => item.IsVisible));
            Assert.Equal(2, target.Count(item => item.IsVisible));
            Assert.Equal(new DatabaseSyncEndpoint("mysql-qa", SyncService.Testing, SyncService.Testing), model.Source.Endpoint);
            Assert.Equal(new DatabaseSyncEndpoint("mysql-stage", SyncService.Staging, SyncService.Staging), model.Target.Endpoint);
            Assert.True(compare.IsEnabled);
            Assert.Empty(service.Comparisons);
            Assert.False(model.ApplyCommand.CanExecute(null));
            await WindowPreviewCapture.VerifyAsync(window, $"sync-setup-{language}-{theme}");

            WindowTestVisuals.Invoke(compare);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var original = Assert.Single(service.Comparisons);
            Assert.Equal(DatabaseSyncMode.Structure, original.Mode);
            Assert.True(model.IsSelecting && differences.IsVisible);
            Assert.Same(window.FindName("ReviewHeading"), Keyboard.FocusedElement);
            Assert.False(preview.IsVisible || apply.IsVisible);
            Assert.False(model.ApplyCommand.CanExecute(null));
            Assert.Equal(original.Differences.Count, differences.Items.Count);
            Assert.All(model.DifferenceItems, item => Assert.Equal(item.Actionable, item.IsChecked));
            var info = model.DifferenceItems[3];
            Assert.False(info.Actionable);
            info.IsChecked = true;
            Assert.False(info.IsChecked);

            WindowTestVisuals.Invoke(ButtonNamed(window, "SelectNoneButton"));
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.False(next.IsEnabled);
            Assert.All(model.DifferenceItems, item => Assert.False(item.IsChecked));
            WindowTestVisuals.Invoke(ButtonNamed(window, "SelectAllButton"));
            var uncheckedEntry = model.DifferenceItems[1];
            var check = Assert.Single(WindowTestVisuals.Descendants<CheckBox>(differences),
                control => ReferenceEquals(control.DataContext, uncheckedEntry));
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(new CheckBoxAutomationPeer(check).GetPattern(PatternInterface.Toggle));
            toggle.Toggle();
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.False(uncheckedEntry.IsChecked);
            Assert.True(next.IsEnabled);
            differences.SelectedIndex = 0;
            var detail = Assert.IsType<TextBox>(window.FindName("DifferenceDetail"));
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.True(detail.IsReadOnly && detail.IsVisible);
            detail.SelectAll();
            Assert.Equal(original.Differences[0].Detail.Replace("\r\n", "\n"), detail.SelectedText.Replace("\r\n", "\n"));
            await WindowPreviewCapture.VerifyAsync(window, $"sync-choose-{language}-{theme}");

            WindowTestVisuals.Invoke(next);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.True(model.IsPreviewing && preview.IsVisible && apply.IsEnabled);
            Assert.Same(window.FindName("PreviewHeading"), Keyboard.FocusedElement);
            Assert.False(differences.IsVisible);
            var selected = new[] { original.Differences[0], original.Differences[2] };
            Assert.Equal(selected, model.PreviewItems);
            Assert.Equal(selected, preview.Items.Cast<DatabaseSyncDifference>());
            Assert.Empty(service.Applied);
            await WindowPreviewCapture.VerifyAsync(window, $"sync-preview-{language}-{theme}");

            WindowTestVisuals.Invoke(back);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.True(model.IsSelecting);
            Assert.Equal([true, false, true, false], model.DifferenceItems.Select(item => item.IsChecked));
            Assert.Single(service.Comparisons);
            model.DifferenceItems[2].IsChecked = false;
            model.DifferenceItems[1].IsChecked = true;
            Assert.Empty(service.Applied);
            WindowTestVisuals.Invoke(next);
            Assert.Equal([original.Differences[0], original.Differences[1]], model.PreviewItems);
            var canceled = RespondToConfirmation(window, model, selected.Length, false);
            WindowTestVisuals.Invoke(apply);
            await canceled;
            Assert.True(model.IsPreviewing);
            Assert.Empty(service.Applied);
            var approved = RespondToConfirmation(window, model, selected.Length, true);
            WindowTestVisuals.Invoke(apply);
            await approved;
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var submitted = Assert.Single(service.Applied);
            Assert.Same(original, submitted.Plan);
            Assert.Equal([0, 1], submitted.Indices);
            Assert.True(model.IsResult);
            Assert.Same(window.FindName("ResultHeading"), Keyboard.FocusedElement);
            Assert.False(model.ApplyCommand.CanExecute(null));
            Assert.Single(service.Comparisons);
            await WindowPreviewCapture.VerifyAsync(window, $"sync-result-{language}-{theme}");
            WindowTestVisuals.Invoke(ButtonNamed(window, "CompareAgainButton"));
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.True(model.IsSelecting);
            Assert.Equal(2, service.Comparisons.Count);
            Assert.Equal(["payment_methods", "orders_archive"], model.DifferenceItems.Select(item => item.Table));
            Assert.All(model.DifferenceItems, item => Assert.False(item.IsChecked));
            Assert.Single(service.Applied);
        }
        finally { window.Close(); themes.SetTheme(UiTheme.Light); Text.SetApplicationCulture(null); }
    });

    [Fact]
    public Task PostgresReversesFullScopesAndInvalidatesThePriorChoiceAtMinimumSize() => fixture.RunAsync(async () =>
    {
        var service = new SyncService();
        var window = new DatabaseSyncWindow(service);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        WindowPreviewCapture.Show(window);
        try
        {
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var model = Assert.IsType<DatabaseSyncViewModel>(window.DataContext);
            var source = Pickers(window, model.Source);
            var target = Pickers(window, model.Target);
            target[0].SelectedItem = service.Instances[0];
            target[1].SelectedItem = SyncService.Development;
            target[2].SelectedItem = "public";
            source[0].SelectedItem = service.Instances[0];
            source[1].SelectedItem = SyncService.Development;
            source[2].SelectedItem = "public";
            Assert.Equal(Text.Get("DbSyncSameEndpoint"), model.Status);
            var compare = ButtonNamed(window, "CompareButton");
            Assert.False(compare.IsEnabled);
            target[0].SelectedItem = service.Instances[1];
            target[1].SelectedItem = SyncService.Staging;
            target[2].SelectedItem = "audit";
            Assert.Empty(service.Comparisons);
            WindowTestVisuals.Invoke(compare);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var first = Assert.Single(service.Comparisons);
            var next = ButtonNamed(window, "NextButton");
            Assert.True(WindowTestVisuals.ScreenBounds(WindowTestVisuals.Frame(window)).Contains(WindowTestVisuals.ScreenBounds(next)));
            var list = Assert.IsType<ListBox>(window.FindName("DifferenceList"));
            list.SelectedIndex = 0;
            var detail = Assert.IsType<TextBox>(window.FindName("DifferenceDetail"));
            await WindowTestVisuals.UpdateLayoutAsync(window);
            var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.True(row.Focus());
            row.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(row)!, Environment.TickCount, Key.Space)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Assert.False(model.DifferenceItems[0].IsChecked);
            Assert.True(row.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(detail, Keyboard.FocusedElement);
            detail.SelectAll();
            Assert.Contains("orders", detail.SelectedText);
            Assert.True(WindowTestVisuals.ScreenBounds(WindowTestVisuals.Frame(window)).Contains(WindowTestVisuals.ScreenBounds(detail)));
            WindowTestVisuals.Invoke(ButtonNamed(window, "BackButton"));
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.Equal(first.Source, model.Source.Endpoint);
            Assert.Equal(first.Target, model.Target.Endpoint);
            WindowTestVisuals.Invoke(ButtonNamed(window, "SwapButton"));
            Assert.Equal(first.Target, model.Source.Endpoint);
            Assert.Equal(first.Source, model.Target.Endpoint);
            Assert.Single(service.Comparisons);
            WindowTestVisuals.Invoke(compare);
            await WindowTestVisuals.UpdateLayoutAsync(window);
            Assert.Equal(2, service.Comparisons.Count);
            var reversed = service.Comparisons[1];
            Assert.Equal(first.Target, reversed.Source);
            Assert.Equal(first.Source, reversed.Target);
            Assert.All(model.DifferenceItems, item => Assert.Equal(item.Actionable, item.IsChecked));
            Assert.Empty(service.Applied);
        }
        finally { window.Close(); }
    });

    private static Button ButtonNamed(Window window, string name) => Assert.IsType<Button>(window.FindName(name));

    private static ComboBox[] Pickers(Window window, DatabaseSyncSideViewModel side) =>
        WindowTestVisuals.Descendants<ComboBox>(window).Where(box => ReferenceEquals(box.DataContext, side)).ToArray();

    private static Task RespondToConfirmation(Window owner, DatabaseSyncViewModel model, int count, bool accept)
    {
        string prompt = Text.Format("DbSyncConfirmSelected", count, model.Source.Describe(), model.Target.Describe());
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = owner.OwnedWindows.OfType<ConfirmationDialog>().Single();
            try
            {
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
}
