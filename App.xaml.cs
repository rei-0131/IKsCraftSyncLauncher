using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace IKsCraftSyncLauncher;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private int _handlingUnhandledException;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        base.OnStartup(e);
    }

    private void App_DispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (Interlocked.Exchange(ref _handlingUnhandledException, 1) != 0)
        {
            System.Windows.MessageBox.Show(
                $"連続してエラーが発生しました。\n{e.Exception}",
                "重大なエラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
            return;
        }

        try
        {
            if (MainWindow is IKsCraftSyncLauncher.MainWindow mainWindow)
            {
                mainWindow.HandleUnhandledUiException(e.Exception);
            }
            else
            {
                System.Windows.MessageBox.Show(
                    $"ランチャーの初期化中にエラーが発生しました。\n\n{e.Exception}",
                    "起動エラー",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _handlingUnhandledException, 0);
        }
    }
}
