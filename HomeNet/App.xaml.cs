using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace HomeNet
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        private DateTime _lastErrorDialog = DateTime.MinValue;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // A bug in one page's rendering or one event handler must not take every open tab down with it
            DispatcherUnhandledException += OnDispatcherUnhandledException;

            // Faulted fire-and-forget tasks (image loads, "_ = SomethingAsync()") are logged instead of lost
            TaskScheduler.UnobservedTaskException += (sender, args) =>
            {
                Debug.WriteLine($"[HomeNet] Unobserved task exception: {args.Exception}");
                args.SetObserved();
            };

            // Exceptions on other threads can't be recovered from; at least leave a trace in the Output window
            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
                Debug.WriteLine($"[HomeNet] Fatal exception: {args.ExceptionObject}");
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Debug.WriteLine($"[HomeNet] Unhandled UI exception: {e.Exception}");
            e.Handled = true;

            // At most one dialog every few seconds, so a handler that throws on every layout pass can't lock the user out
            if (DateTime.UtcNow - _lastErrorDialog < TimeSpan.FromSeconds(5)) return;
            _lastErrorDialog = DateTime.UtcNow;

            string message = $"Something went wrong, but HomeNet kept running.\n\n{e.Exception.GetType().Name}: {e.Exception.Message}";
            if (MainWindow != null && MainWindow.IsLoaded)
            {
                MessageBox.Show(MainWindow, message, "HomeNet", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show(message, "HomeNet", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
