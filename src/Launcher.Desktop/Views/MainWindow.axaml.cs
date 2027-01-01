using Avalonia.Controls;
using Avalonia.Input;
using Launcher.Desktop.ViewModels;

namespace Launcher.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    /// <summary>Escape dismisses Settings (reverting unsaved edits) or an idle Build from Source
    /// sheet. Deliberately ignores FirstRun and a running build.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MainWindowViewModel vm)
        {
            if (vm.Settings.IsOpen && vm.Settings.CancelCommand.CanExecute(null))
            {
                vm.Settings.CancelCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (vm.SourceBuild.IsOpen && vm.SourceBuild.CloseCommand.CanExecute(null))
            {
                vm.SourceBuild.CloseCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        base.OnKeyDown(e);
    }

    private void OnSettingsBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, SettingsBackdrop))
            return;

        if (DataContext is MainWindowViewModel { Settings: { } settings }
            && settings.CancelCommand.CanExecute(null))
            settings.CancelCommand.Execute(null);

        e.Handled = true;
    }
}
