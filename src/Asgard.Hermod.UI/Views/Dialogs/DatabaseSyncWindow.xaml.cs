using Asgard.Hermod.UI.Controls;

namespace Asgard.Hermod.UI.Views.Dialogs;

/// <summary>呈现选择、对比、预览和执行结果，写入期间保留窗口直至结果确定。</summary>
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

    // 每次切页都会通知全部步骤标志，统一监听一个标志，焦点只移动一次。
    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DatabaseSyncViewModel.IsSetup))
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusCurrentStep));
        if (args.PropertyName == nameof(DatabaseSyncViewModel.ShowOptions) && _model.ShowOptions)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!ScopeSelector.IsVisible) return;
                ScopeSelector.BringIntoView();
                ScopeSelector.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            }));
    }

    private void FocusCurrentStep()
    {
        if (!IsVisible) return;
        if (_model.IsSelecting) ReviewHeading.Focus();
        else if (_model.IsPreviewing) PreviewHeading.Focus();
        else if (_model.IsResult) ResultHeading.Focus();
        else SourceFields.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    // 方向键浏览行和 SQL，空格仅切换当前可执行项，避免焦点挨个进入单元格。
    private void OnDifferenceKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None ||
            DifferenceList.SelectedItem is not DatabaseSyncDifferenceItem { Actionable: true } item) return;
        if (!args.IsRepeat) item.IsChecked = !item.IsChecked;
        args.Handled = true;
    }

    private void OnDifferenceCheckedClick(object sender, RoutedEventArgs args)
    {
        if (sender is CheckBox { DataContext: DatabaseSyncDifferenceItem item }) DifferenceList.SelectedItem = item;
    }

    private bool Confirm(string message) => new ConfirmationDialog(Text.Get("DbSyncTitle"), message,
        Text.Get("DbSyncApply"), danger: true)
    { Owner = this }.ShowDialog() == true;

    private void OnCloseClick(object sender, RoutedEventArgs args) => Close();
}
