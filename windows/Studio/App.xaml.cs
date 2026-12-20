using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using PhoneCam.Core;
using PhoneCam.Studio.ViewModels;

namespace PhoneCam.Studio;

public partial class App
{
    private Mutex? _singleInstance;
    private EventWaitHandle? _activate;
    private MainViewModel? _model;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Режим для деинсталлятора: убрать камеру Windows 11 и выйти без окна.
        if (e.Args.Contains("--unregister-camera"))
        {
            Shutdown(VirtualCamera.Remove() >= 0 ? 0 : 1);
            return;
        }

        var instance = AppSettings.IsIsolated ? @"Local\PhoneCam.Studio.Debug" : @"Local\PhoneCam.Studio";
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Activate");
        _singleInstance = new Mutex(true, instance, out bool first);
        if (!first)
        {
            _activate.Set(); // второе окно писало бы в ту же общую память
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log(args.Exception);
            MessageBox.Show(args.Exception.Message, "PhoneCam", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log(args.ExceptionObject);

        _model = new MainViewModel(Dispatcher);
        var window = new MainWindow(_model);
        MainWindow = window;
        _tray = new TrayIcon(_model, window.Restore, () =>
        {
            window.Exiting = true;
            window.Close();
            Shutdown(); // спрятанное окно само приложение не завершает
        });
        window.HiddenToTray += _tray.ExplainHiding;
        // При выходе из Windows и обновлении окно должно закрыться, а не спрятаться.
        SessionEnding += (_, _) => window.Exiting = true;
        window.Show();
        _model.Start();
        ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) => Dispatcher.BeginInvoke(window.Restore), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _model?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static void Log(object error)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Directory);
            File.AppendAllText(Path.Combine(AppSettings.Directory, "errors.log"), $"{DateTime.Now:s} {error}\n\n");
        }
        catch (IOException) { } // журнал не важнее работы
    }
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
