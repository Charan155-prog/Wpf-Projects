using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SterilizationGenie.ViewModels;
using Telerik.Windows.Controls;

namespace SterilizationGenie;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_OnLoaded;
    }

    private void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_OnLoaded;
        Dispatcher.BeginInvoke(() =>
        {
            DataContext ??= new MainViewModel();
        }, DispatcherPriority.Background);
    }

    private void LoginPasswordBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel && sender is RadPasswordBox passwordBox)
            viewModel.UpdateLoginPassword(passwordBox.Password);
    }

    private void LoginPasswordBox_OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        if (DataContext is MainViewModel viewModel && sender is RadPasswordBox passwordBox && viewModel.LoginCommand.CanExecute(null))
        {
            viewModel.UpdateLoginPassword(passwordBox.Password);
            viewModel.LoginCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void LoginPasswordBox_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not RadPasswordBox passwordBox || e.NewValue is not true)
            return;

        passwordBox.Password = string.Empty;
        if (DataContext is MainViewModel viewModel)
            viewModel.UpdateLoginPassword(string.Empty);
    }
}
