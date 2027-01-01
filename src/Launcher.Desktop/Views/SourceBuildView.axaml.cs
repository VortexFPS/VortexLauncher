using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Launcher.Desktop.ViewModels;

namespace Launcher.Desktop.Views;

public partial class SourceBuildView : UserControl
{
    private SourceBuildViewModel? _watching;

    public SourceBuildView()
    {
        InitializeComponent();

        DataContextChanged += (_, _) =>
        {
            if (_watching is not null)
                _watching.PropertyChanged -= OnViewModelChanged;

            _watching = DataContext as SourceBuildViewModel;

            if (_watching is null)
                return;

            _watching.PropertyChanged += OnViewModelChanged;
            _watching.CopyToClipboard = CopyAsync;
            _watching.PickGodotFileAsync = PickGodotFileAsync;
        };
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SourceBuildViewModel.LogText))
            return;

        Dispatcher.UIThread.Post(() => LogScroller.ScrollToEnd(), DispatcherPriority.Background);
    }

    private async Task CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }

    private async Task<string?> PickGodotFileAsync(string? currentPath)
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return null;

        var options = new FilePickerOpenOptions
        {
            Title = "Select Godot editor binary",
            AllowMultiple = false,
        };

        var startDir = !string.IsNullOrWhiteSpace(currentPath)
            ? Path.GetDirectoryName(currentPath)
            : null;
        if (!string.IsNullOrWhiteSpace(startDir) && Directory.Exists(startDir))
            options.SuggestedStartLocation = await top.StorageProvider.TryGetFolderFromPathAsync(startDir);

        var picked = await top.StorageProvider.OpenFilePickerAsync(options);
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }
}
