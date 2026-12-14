using System.Globalization;
using System.Windows.Automation;
using Text = Asgard.Hermod.Abstractions.Localization.Text;

namespace Asgard.Hermod.UI.Tests;

/// <summary>共享资源先加载后再应用手动语言，也在打开前得到正确文案；不打开菜单或访问剪贴板。</summary>
[Collection(WpfTestCollection.Name)]
public sealed class TerminalClipboardLocalizationHeadlessTests(WpfTestFixture fixture)
{
    [Theory]
    [InlineData("en")]
    [InlineData("zh-Hans")]
    public Task Menu_ResolvesLanguageAtPreparationAndTargetsSameTerminal(string language) => fixture.RunOffscreenAsync(() =>
    {
        Text.SetApplicationCulture(CultureInfo.GetCultureInfo(language));
        try
        {
            using var session = new TerminalSession(); using var terminal = new TerminalControl { Session = session, IsReadOnly = true };
            var root = new Border { Child = terminal }; root.Resources.MergedDictionaries.Add(Application.Current.Resources);
            root.Measure(new(200, 100)); root.Arrange(new(0, 0, 200, 100));
            var menu = Assert.IsType<TerminalClipboardMenu>(terminal.ContextMenu); menu.PrepareForTarget(terminal);
            var items = menu.Items.OfType<MenuItem>().ToArray();
            string[] keys = ["TerminalCopy", "TerminalPaste", "TerminalSelectAll"];
            for (int index = 0; index < items.Length; index++)
            {
                Assert.Equal(Text.Get(keys[index]), items[index].Header);
                Assert.Equal(items[index].Header, AutomationProperties.GetName(items[index])); Assert.Same(terminal, items[index].CommandTarget);
            }
            Assert.False(menu.IsOpen); Assert.Null(PresentationSource.FromVisual(terminal));
        }
        finally { Text.SetApplicationCulture(null); }
        return Task.CompletedTask;
    });

    /// <summary>离屏布局同一个终端菜单，验证主题切换后的面板和菜单项模板。</summary>
    [Fact]
    public Task Menu_UsesOpaqueThemeSurfaceAndThemedItems() => fixture.RunOffscreenAsync(() =>
    {
        var resources = Application.Current.Resources;
        var themes = new ThemeService(resources);
        UiTheme originalTheme = themes.Theme;
        using var terminal = new TerminalControl();
        var root = new Border { Child = terminal };
        root.Resources.MergedDictionaries.Add(resources);
        root.Measure(new Size(400, 300));
        root.Arrange(new Rect(root.DesiredSize));
        var menu = Assert.IsType<TerminalClipboardMenu>(terminal.ContextMenu);
        // 未打开的菜单没有浮层窗口，通过同一个资源字典接收换肤通知。
        menu.Resources.MergedDictionaries.Add(resources);
        try
        {
            foreach (UiTheme theme in new[] { UiTheme.Dark, UiTheme.Light, UiTheme.Dark })
            {
                themes.SetTheme(theme);
                menu.Measure(new Size(400, 300));
                menu.Arrange(new Rect(menu.DesiredSize));

                var panel = Assert.IsType<Border>(menu.Template.FindName("MenuChrome", menu));
                var surface = Assert.IsType<SolidColorBrush>(panel.Background);
                Assert.Same(resources["SurfaceBrush"], surface);
                Assert.Equal(byte.MaxValue, surface.Color.A);
                Assert.Equal(1d, surface.Opacity);
                Assert.Same(resources["LineBrush"], panel.BorderBrush);
                Assert.All(menu.Items.OfType<MenuItem>(), item =>
                {
                    Assert.Same(resources["TextBodyBrush"], item.Foreground);
                    Assert.IsType<Border>(item.Template.FindName("RowChrome", item));
                });
                var separator = Assert.Single(menu.Items.OfType<Separator>());
                var line = Assert.Single(WindowTestVisuals.Descendants<Border>(separator));
                Assert.Same(resources["LineSoftBrush"], line.Background);
                Assert.False(menu.IsOpen);
                Assert.Null(PresentationSource.FromVisual(menu));
            }
        }
        finally
        {
            menu.Resources.MergedDictionaries.Remove(resources);
            themes.SetTheme(originalTheme);
        }
        return Task.CompletedTask;
    });
}
