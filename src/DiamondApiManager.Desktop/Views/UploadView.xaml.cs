using System.Windows;
using DiamondApiManager.Desktop.ViewModels;

namespace DiamondApiManager.Desktop.Views;

public partial class UploadView
{
    public UploadView() => InitializeComponent();

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (DataContext is not UploadViewModel vm) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            await vm.LoadFileAsync(files[0]);
    }
}
