using Microsoft.Win32;

namespace Asgard.Hermod.UI.Views.Dialogs;

public partial class DatabaseSyncWindow
{
    private async void OnSaveProfileClick(object sender, RoutedEventArgs args)
    {
        var dialog = new SaveFileDialog
        {
            Title = Text.Get("DbSyncSaveProfile"),
            Filter = Text.Get("DbSyncProfileFilter"),
            DefaultExt = ".hermod-sync.json",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) == true) await _model.SaveProfileAsync(dialog.FileName);
    }

    private async void OnLoadProfileClick(object sender, RoutedEventArgs args)
    {
        var dialog = new OpenFileDialog
        {
            Title = Text.Get("DbSyncLoadProfile"),
            Filter = Text.Get("DbSyncProfileFilter"),
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true) await _model.LoadProfileAsync(dialog.FileName);
    }
}
