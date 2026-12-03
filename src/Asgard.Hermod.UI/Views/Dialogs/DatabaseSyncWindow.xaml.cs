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
        Loaded += (_, _) => FocusCurrentStep();
        _model.PropertyChanged += OnModelChanged;
        Closing += (_, args) => args.Cancel = _model.IsApplying;
        Closed += (_, _) =>
        {
            _model.PropertyChanged -= OnModelChanged;
            _model.Dispose();
        };
    }

    // 页脚的“下一步”和“上一步”切换后会折叠，将键盘焦点交给新页面。
    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DatabaseSyncViewModel.IsReviewing))
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusCurrentStep));
    }

    private void FocusCurrentStep()
    {
        if (!IsVisible) return;
        if (_model.IsReviewing) ReviewHeading.Focus();
        else SourceFields.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private bool Confirm(string message) => new ConfirmationDialog(Text.Get("DbSyncTitle"), message,
        Text.Get("DbSyncApply"), danger: true)
    { Owner = this }.ShowDialog() == true;

    private void OnCloseClick(object sender, RoutedEventArgs args) => Close();
}
