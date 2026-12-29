using System.IO;
using System.Windows;

namespace CloudCoreLocalServer;

public partial class App : Application
{
    private FileStream? _instanceLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (MainWindow is not null)
            return;

        try
        {
            string dataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                ProductInfo.Publisher,
                "LocalServer");

            Directory.CreateDirectory(dataDirectory);
            try
            {
                _instanceLock = new FileStream(Path.Combine(dataDirectory, "app.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
            {
                MessageBox.Show("CloudCore Local Server is already open for this Windows account.",
                    ProductInfo.Name, MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            MainWindow = new MainWindow(dataDirectory);
            MainWindow.Show();
        }
        catch (Exception error)
        {
            MessageBox.Show($"CloudCore Local Server could not open.\n\n{error.Message}",
                ProductInfo.Name, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceLock?.Dispose();
        base.OnExit(e);
    }
}
