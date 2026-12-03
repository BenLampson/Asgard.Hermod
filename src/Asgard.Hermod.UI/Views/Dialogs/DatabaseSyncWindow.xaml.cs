using Asgard.Hermod.UI.Controls;

namespace Asgard.Hermod.UI.Views.Dialogs;

/// <summary>允许预览时切换范围，写入期间保留窗口直至结果确定。</summary>
public partial class DatabaseSyncWindow : HermodDialog
{
    private readonly DatabaseSyncViewModel _model;

    /// <summary>为当前窗口创建一次性比较状态，不共享数据库会话或凭据。</summary>
    public DatabaseSyncWindow(IDatabaseSyncService service, string? sourceId = null)
    {
        _model = new DatabaseSyncViewModel(service, Confirm, sourceId);
        InitializeComponent();
        DataContext = _model;
        Closing += (_, args) => args.Cancel = _model.IsApplying;
        Closed += (_, _) => _model.Dispose();
    }

    private bool Confirm(string message) => new ConfirmationDialog(Text.Get("DbSyncTitle"), message,
        Text.Get("DbSyncApply"), danger: true)
    { Owner = this }.ShowDialog() == true;

    private void OnCloseClick(object sender, RoutedEventArgs args) => Close();
}
