namespace Asgard.Hermod.UI.ViewModels;

/// <summary>复选框标记执行意图；查看行详情和选择写入是两个独立操作。</summary>
internal sealed class DatabaseSyncDifferenceItem(int index, DatabaseSyncDifference difference, bool selected,
    Func<bool> canSelect, Action changed) : ObservableObject
{
    internal int Index { get; } = index;
    internal DatabaseSyncDifference Difference { get; } = difference;
    public string Table => Difference.Table;
    public string Description => Difference.Description;
    public string Detail => Difference.Detail;
    public bool Actionable => Difference.Actionable;
    public bool IsChecked
    {
        get;
        set
        {
            if (Actionable && canSelect() && SetProperty(ref field, value)) changed();
        }
    } = selected && difference.Actionable;
}
