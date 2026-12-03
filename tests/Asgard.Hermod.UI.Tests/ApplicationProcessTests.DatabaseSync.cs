using System.Windows.Automation;

namespace Asgard.Hermod.UI.Tests;

public sealed partial class ApplicationProcessTests
{
    /// <summary>真实宿主从数据库导航打开同步窗口，验证 DI、可调整尺寸及初始只读状态。</summary>
    private static async Task InspectDatabaseSyncAsync(int processId, AutomationElement main)
    {
        async Task SelectNavigationAsync(string name)
        {
            var tab = await WaitReadyAsync(processId, () => main.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.NameProperty, name))), SelectionItemPattern.Pattern);
            ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        }

        await SelectNavigationAsync("Databases");
        await InvokeReadyAsync(processId, () => main.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "DatabaseSyncButton")));
        AutomationElement? FindDialog() => Windows(processId).FirstOrDefault(window => window.Current.Name == "Compare and sync databases");
        var dialog = await WaitReadyAsync(processId, FindDialog, TransformPattern.Pattern);
        var transform = (TransformPattern)dialog.GetCurrentPattern(TransformPattern.Pattern);
        Assert.True(transform.Current.CanResize);
        double previousWidth = dialog.Current.BoundingRectangle.Width;
        transform.Resize(previousWidth * 0.9, dialog.Current.BoundingRectangle.Height);
        await UntilAsync(() => dialog.Current.BoundingRectangle.Width < previousWidth, "数据库同步窗口接受尺寸调整");
        AutomationElement? FindAction(string name) => dialog.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, name));
        await UntilAsync(() => FindAction("CompareButton") is { } button && !button.Current.IsOffscreen, "选择端点页面显示对比操作");
        Assert.False(FindAction("CompareButton")!.Current.IsEnabled);
        Assert.True(FindAction("LoadProfileButton") is { } load && !load.Current.IsOffscreen);
        var next = FindAction("NextButton");
        Assert.True(next is null || next.Current.IsOffscreen);
        var apply = FindAction("ApplyButton");
        Assert.True(apply is null || apply.Current.IsOffscreen);
        ((WindowPattern)dialog.GetCurrentPattern(WindowPattern.Pattern)).Close();
        await UntilAsync(() => FindDialog() is null, "关闭同步窗口");
        await SelectNavigationAsync("Overview");
    }
}
