using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CloudCoreLocalServer.Components;
using CloudCoreLocalServer.Services;
using Microsoft.Win32;

namespace CloudCoreLocalServer;

public partial class MainWindow : Window
{
    private readonly ServerComponents _components;
    private readonly LocalServices _services;
    private readonly MySqlService _mysql;
    private readonly PhpMyAdminService _phpMyAdmin;
    private readonly PhpMyAdminShortcut _phpMyAdminShortcut;
    private readonly Action<Uri> _openPhpMyAdminAddress;
    private readonly string _settingsFile;
    private readonly DispatcherTimer _statusTimer;
    private readonly Queue<string> _log = new();
    private Settings _settings;
    private CancellationTokenSource? _operationCancellation;
    private Task _operation = Task.CompletedTask;
    private bool _operationCanCancel;
    private bool _controlsInitialized;
    private bool _closing;
    private bool _finishedClosing;
    private bool _webWasRunning;
    private bool _databaseWasRunning;
    private Uri? _adminGateway;
    private bool _reportedShortcutError;

    public MainWindow(string dataDirectory) : this(dataDirectory, address => OpenWithShell(address.AbsoluteUri))
    {
    }

    internal MainWindow(string dataDirectory, Action<Uri> openPhpMyAdminAddress)
    {
        InitializeComponent();
        Title = ProductTitle.Text = ProductInfo.Name;
        _openPhpMyAdminAddress = openPhpMyAdminAddress;
        _settingsFile = Path.Combine(dataDirectory, "settings.json");
        _components = new ServerComponents(dataDirectory);
        _services = new LocalServices(dataDirectory, AppendLog);
        _mysql = new MySqlService(dataDirectory, AppendLog);
        _phpMyAdmin = new PhpMyAdminService(dataDirectory, AppendLog);
        _phpMyAdminShortcut = new PhpMyAdminShortcut(() => _phpMyAdmin.Address, AppendLog);
        _settings = Settings.Load(_settingsFile,
            () => PrepareDefaultWebRoot(AppContext.BaseDirectory, dataDirectory), AppendLog);
        FolderPath.Text = _settings.DocumentRoot;
        PhpPort.Text = _settings.PhpPort.ToString(CultureInfo.InvariantCulture);
        WebServerPicker.ItemsSource = new KeyValuePair<WebServerKind, string>[]
        {
            new(WebServerKind.Php, "PHP built-in"),
            new(WebServerKind.Apache, "Apache"),
            new(WebServerKind.Nginx, "Nginx")
        };
        DatabaseServerPicker.ItemsSource = new KeyValuePair<DatabaseServerKind, string>[]
        {
            new(DatabaseServerKind.MariaDb, "MariaDB"),
            new(DatabaseServerKind.MySql, "MySQL Community")
        };
        WebServerPicker.SelectedValue = _settings.WebServer;
        DatabaseServerPicker.SelectedValue = _settings.DatabaseServer;
        DatabasePort.Text = _settings.GetDatabasePort(_settings.DatabaseServer).ToString(CultureInfo.InvariantCulture);
        NetworkAccess.IsChecked = _settings.WebServer != WebServerKind.Php && _settings.AllowNetworkAccess;
        _controlsInitialized = true;
        Feedback.Text = _components.IsReady
            ? "Choose your servers, then start them."
            : "Install the server components to use the full stack.";
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += PollServerStatus;
        _statusTimer.Start();
        Loaded += (_, _) => PrepareLocalShortcut();
        RefreshControls();
    }

    private WebServerKind SelectedWebServer => (WebServerKind)WebServerPicker.SelectedValue;
    private DatabaseServerKind SelectedDatabaseServer => (DatabaseServerKind)DatabaseServerPicker.SelectedValue;
    private bool UseMySql => SelectedDatabaseServer == DatabaseServerKind.MySql;
    private bool DatabaseIsRunning => _mysql.IsRunning || _services.IsDatabaseRunning;
    private string? ActiveDatabasePassword => UseMySql ? _mysql.Password : _services.DatabasePassword;
    private bool PhpMyAdminReady => _components.IsPhpReady && _components.IsPhpMyAdminReady;
    private bool DatabaseComponentReady => UseMySql ? _components.IsMySqlReady : _components.IsMariaDbReady;
    internal bool OwnsShortcutPort80 { get; private set; }
    internal Uri? PhpMyAdminGateway => _adminGateway;

    private string WebServerName => SelectedWebServer switch
    {
        WebServerKind.Apache => "Apache",
        WebServerKind.Nginx => "Nginx",
        _ => "PHP"
    };

    private string DatabaseServerName => UseMySql ? "MySQL" : "MariaDB";

    internal static string PrepareDefaultWebRoot(string installationDirectory, string dataDirectory)
    {
        string installed = Path.Combine(installationDirectory, "www");
        if (CanEditWebRoot(installed))
        {
            WriteStarterPage(installed);
            return installed;
        }

        string fallback = Path.Combine(dataDirectory, "Site");
        Directory.CreateDirectory(fallback);
        WriteStarterPage(fallback);
        return fallback;
    }

    private static bool CanEditWebRoot(string directory)
    {
        if (!Directory.Exists(directory))
            return false;

        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                return false;

            using var probe = new FileStream(Path.Combine(directory, $".cloudcore-write-{Guid.NewGuid():N}"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void WriteStarterPage(string folder)
    {
        if (!Directory.EnumerateFileSystemEntries(folder).Any())
        {
            using var stream = new FileStream(Path.Combine(folder, "index.php"), FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.Write("""
                <!doctype html>
                <html lang="en">
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <title>CloudCore Local Server</title>
                <style>
                    body { max-width: 42rem; margin: 12vh auto; padding: 0 1.5rem; background: #f2f4f8;
                           color: #162039; font: 1rem/1.55 system-ui, sans-serif; }
                    h1 { line-height: 1.15; }
                    code { background: white; padding: .12rem .35rem; border-radius: .2rem; }
                </style>
                <h1>PHP is running</h1>
                <p>PHP version <code><?= htmlspecialchars(PHP_VERSION, ENT_QUOTES, 'UTF-8') ?></code></p>
                <p>Choose a project folder in CloudCore Local Server to serve your own site.</p>
                </html>
                """);
        }
    }

    private void RefreshControls(bool detectUnexpectedExit = false)
    {
        bool busy = _operationCancellation is not null || _closing;
        bool webRunning = _services.IsWebRunning;
        bool databaseRunning = DatabaseIsRunning;
        bool webReady = _components.IsPhpReady && (SelectedWebServer switch
        {
            WebServerKind.Apache => _components.IsApacheReady,
            WebServerKind.Nginx => _components.IsNginxReady,
            _ => true
        });
        bool databaseReady = DatabaseComponentReady;
        if (detectUnexpectedExit && !busy &&
            ((_webWasRunning && !webRunning) || (_databaseWasRunning && !databaseRunning)))
        {
            Feedback.Text = "A server stopped. Check Activity for details.";
        }
        _webWasRunning = webRunning;
        _databaseWasRunning = databaseRunning;

        PhpDetails.Text = SelectedWebServer switch
        {
            WebServerKind.Apache => $"Apache {ServerComponents.ApacheVersion} · PHP {ServerComponents.PhpVersion}",
            WebServerKind.Nginx => $"Nginx {ServerComponents.NginxVersion} · PHP {ServerComponents.PhpVersion}",
            _ => $"PHP {ServerComponents.PhpVersion} · Loopback only"
        };
        DatabaseDetails.Text = UseMySql
            ? $"MySQL {ServerComponents.MySqlVersion} · InnoDB"
            : $"MariaDB {ServerComponents.MariaDbVersion} · InnoDB";
        PhpStatus.Text = ServerStatus(webRunning, webReady);
        DatabaseStatus.Text = ServerStatus(databaseRunning, databaseReady);
        ChooseFolder.IsEnabled = !busy && !webRunning;
        OpenFolder.IsEnabled = Directory.Exists(_settings.DocumentRoot) && !_closing;
        PhpPort.IsEnabled = !busy && !webRunning;
        DatabasePort.IsEnabled = !busy && !databaseRunning;
        WebServerPicker.IsEnabled = PhpPort.IsEnabled;
        NetworkAccess.IsEnabled = PhpPort.IsEnabled && SelectedWebServer != WebServerKind.Php;
        NetworkAccess.ToolTip = SelectedWebServer == WebServerKind.Php
            ? "Choose Apache or Nginx to accept network connections."
            : "Allow other devices to reach the project website over IPv4.";
        DatabaseServerPicker.IsEnabled = DatabasePort.IsEnabled;
        TogglePhp.Content = $"{(webRunning ? "Stop" : "Start")} _{WebServerName}";
        TogglePhp.IsEnabled = !busy && (webReady || webRunning);
        ToggleDatabase.Content = $"{(databaseRunning ? "Stop" : "Start")} _{DatabaseServerName}";
        ToggleDatabase.IsEnabled = !busy && (databaseReady || databaseRunning);
        OpenSite.IsEnabled = webRunning && !_closing;
        OpenPhpMyAdminButton.IsEnabled = !busy;
        OpenPhpMyAdminButton.ToolTip = PhpMyAdminReady && databaseReady
            ? databaseRunning ? "Open phpMyAdmin in your browser." : "Start the selected database and open phpMyAdmin."
            : "Install the required components and open phpMyAdmin.";
        OpenConsole.IsEnabled = databaseRunning && !_closing;
        CopyPassword.IsEnabled = databaseRunning && ActiveDatabasePassword is not null && !_closing;
        WorkProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelWork.Visibility = _operationCanCancel && !_closing
            ? Visibility.Visible : Visibility.Collapsed;
        CancelWork.IsEnabled = _operationCancellation?.IsCancellationRequested == false;
        bool allInstalled = _components.IsReady;
        InstallComponents.Visibility = allInstalled ? Visibility.Collapsed : Visibility.Visible;
        InstallComponents.IsEnabled = !busy && !webRunning && !databaseRunning;
        ComponentHint.Text = allInstalled ? "Server components are installed."
            : webRunning || databaseRunning ? "Stop the running servers to install the remaining components."
            : _components.HasBundledArchives ? "Extract the server components included with Setup."
            : "Download the server components over HTTPS.";
        UpdateSiteAddress();
    }

    private static string ServerStatus(bool running, bool available) =>
        running ? "Running" : available ? "Stopped" : "Install required";

    private async void PollServerStatus(object? sender, EventArgs e)
    {
        bool projectStopped = _webWasRunning && !_services.IsWebRunning;
        RefreshControls(detectUnexpectedExit: true);
        if (_closing || _operationCancellation is not null)
            return;

        if (projectStopped)
            PrepareLocalShortcut();
        if (DatabaseIsRunning || !_phpMyAdmin.IsRunning)
            return;

        try
        {
            await _phpMyAdmin.StopAsync();
        }
        catch (Exception error)
        {
            AppendLog(error.Message);
        }
    }

    private void PrepareLocalShortcut()
    {
        if (_closing)
            return;

        try
        {
            _adminGateway ??= _phpMyAdminShortcut.StartGateway();
            if (_services.IsWebRunning && _settings.PhpPort == 80)
                return;
            OwnsShortcutPort80 = _phpMyAdminShortcut.TryStartPort80();
            if (!OwnsShortcutPort80 && !_reportedShortcutError)
            {
                AppendLog("The localhost phpMyAdmin shortcut could not use port 80. Open phpMyAdmin from the dashboard.");
                _reportedShortcutError = true;
            }
        }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException)
        {
            if (!_reportedShortcutError)
                AppendLog($"Could not start the localhost phpMyAdmin shortcut. {error.Message}");
            _reportedShortcutError = true;
        }
    }

    private void OnPortChanged(object sender, TextChangedEventArgs e)
    {
        if (_controlsInitialized)
            UpdateSiteAddress();
    }

    private void OnWebServerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_controlsInitialized && WebServerPicker.SelectedValue is WebServerKind server)
        {
            if (server == WebServerKind.Php || _settings.WebServer == WebServerKind.Php)
                NetworkAccess.IsChecked = server != WebServerKind.Php && _settings.AllowNetworkAccess;
            RunLocalAction(() => SaveSettings(_settings with { WebServer = server }));
        }
    }

    private void OnDatabaseServerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_controlsInitialized || DatabaseServerPicker.SelectedValue is not DatabaseServerKind server)
            return;

        DatabasePort.Text = _settings.GetDatabasePort(server).ToString(CultureInfo.InvariantCulture);
        RunLocalAction(() => SaveSettings(_settings with { DatabaseServer = server }));
    }

    private void UpdateSiteAddress()
    {
        SiteAddress.Text = TryPort(PhpPort.Text, out int port) ? SiteUrl(port) : "Enter a valid port";
    }

    private static string SiteUrl(int port) => port == 80
        ? "http://127.0.0.1/"
        : $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/";

    private static bool TryPort(string value, out int port) =>
        int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
        Settings.PortIsValid(port);

    private static int ReadServicePort(string value, string serviceName) =>
        TryPort(value, out int port) ? port
            : throw new InvalidOperationException($"Enter a port from 1 to 65535 for {serviceName}.");

    private void SaveSettings(Settings settings)
    {
        if (settings == _settings)
            return;
        settings.Save(_settingsFile);
        _settings = settings;
    }

    private void ChangeProjectFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose the folder to serve" };
        if (Directory.Exists(_settings.DocumentRoot))
            picker.InitialDirectory = _settings.DocumentRoot;

        RunLocalAction(() =>
        {
            if (picker.ShowDialog(this) != true)
                return;

            SaveSettings(_settings with { DocumentRoot = picker.FolderName });
            FolderPath.Text = _settings.DocumentRoot;
            Feedback.Text = "Project folder updated.";
        });
    }

    private async void InstallServerComponents(object sender, RoutedEventArgs e)
    {
        await ExecuteOperation(async token =>
        {
            await _components.InstallAsync(ComponentProgress(token), token);
            AppendLog("PHP, Apache, Nginx, MariaDB, MySQL and phpMyAdmin are installed.");
        }, "Preparing server components…", "Server components installed.");
    }

    private IProgress<string> ComponentProgress(CancellationToken token) => new Progress<string>(message =>
    {
        if (!token.IsCancellationRequested && _operationCancellation?.Token == token && !_closing)
            Feedback.Text = message;
    });

    private async void ToggleWebServer(object sender, RoutedEventArgs e)
    {
        string name = WebServerName;
        if (_services.IsWebRunning)
        {
            await ExecuteOperation(async _ =>
            {
                await _services.StopWebAsync();
                PrepareLocalShortcut();
            }, $"Stopping {name}…", $"{name} stopped.", canCancel: false);
            return;
        }

        string? directory = SelectedWebServer switch
        {
            WebServerKind.Apache => _components.ApacheDirectory,
            WebServerKind.Nginx => _components.NginxDirectory,
            _ => null
        };
        await ExecuteOperation(async token =>
        {
            int port = ReadServicePort(PhpPort.Text, name);
            WebServerKind server = SelectedWebServer;
            bool allowNetworkAccess = server != WebServerKind.Php && NetworkAccess.IsChecked == true;
            SaveSettings(_settings with
            {
                PhpPort = port,
                WebServer = server,
                AllowNetworkAccess = server == WebServerKind.Php ? _settings.AllowNetworkAccess : allowNetworkAccess
            });
            PrepareLocalShortcut();
            if (port == 80)
            {
                await _phpMyAdminShortcut.StopPort80Async();
                OwnsShortcutPort80 = false;
            }

            try
            {
                await _services.StartWebAsync(_components.PhpDirectory, _settings.DocumentRoot,
                    port, token, server, directory, allowNetworkAccess, _adminGateway);
            }
            catch
            {
                PrepareLocalShortcut();
                throw;
            }
        }, $"Starting {name}…", $"{name} is running.");
    }

    private async void ToggleDatabaseServer(object sender, RoutedEventArgs e)
    {
        string name = DatabaseServerName;
        if (DatabaseIsRunning)
        {
            await ExecuteOperation(_ => Task.WhenAll(_phpMyAdmin.StopAsync(),
                _mysql.IsRunning ? _mysql.StopAsync() : _services.StopDatabaseAsync()),
                $"Stopping {name}…", $"{name} stopped.", canCancel: false);
            return;
        }

        await ExecuteOperation(async token =>
        {
            await StartSelectedDatabaseAsync(token);
            PrepareLocalShortcut();
            if (PhpMyAdminReady)
            {
                try
                {
                    await StartPhpMyAdminAsync(token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    AppendLog($"phpMyAdmin could not start. {error.Message}");
                }
            }
        }, $"Starting {name}…", $"{name} is running.");
    }

    private async Task StartSelectedDatabaseAsync(CancellationToken token)
    {
        int port = ReadServicePort(DatabasePort.Text, DatabaseServerName);
        DatabaseServerKind database = SelectedDatabaseServer;
        SaveSettings(_settings.WithDatabasePort(database, port) with { DatabaseServer = database });
        if (database == DatabaseServerKind.MySql)
            await _mysql.StartAsync(_components.MySqlDirectory, port, token);
        else
            await _services.StartDatabaseAsync(_components.MariaDbDirectory, port, token);
    }

    private async Task ExecuteOperation(Func<CancellationToken, Task> action, string pending, string done,
        bool canCancel = true)
    {
        if (_operationCancellation is not null || _closing)
            return;

        using var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        _operationCanCancel = canCancel;
        Feedback.Text = pending;
        RefreshControls();
        _operation = PerformOperation(action, cancellation.Token, done);
        await _operation;
        _operationCancellation = null;
        _operationCanCancel = false;
        RefreshControls();
    }

    private async Task PerformOperation(Func<CancellationToken, Task> action, CancellationToken token, string done)
    {
        try
        {
            await action(token);
            Feedback.Text = done;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Feedback.Text = "Operation cancelled.";
        }
        catch (Exception error)
        {
            ReportError(error);
        }
    }

    private void CancelOperation(object sender, RoutedEventArgs e)
    {
        _operationCancellation?.Cancel();
        Feedback.Text = "Cancelling…";
        RefreshControls();
    }

    private void OpenProjectFolder(object sender, RoutedEventArgs e) =>
        RunLocalAction(() => OpenWithShell(_settings.DocumentRoot));

    private void OpenProjectSite(object sender, RoutedEventArgs e)
    {
        if (_services.IsWebRunning)
            RunLocalAction(() => OpenWithShell(SiteUrl(_settings.PhpPort)));
    }

    private static void OpenWithShell(string target) =>
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();

    private async void OpenPhpMyAdmin(object sender, RoutedEventArgs e)
    {
        await ExecuteOperation(async token =>
        {
            if (!PhpMyAdminReady || !DatabaseComponentReady)
            {
                if (!_components.IsPhpReady && _services.IsWebRunning)
                    throw new InvalidOperationException("Stop the web server before repairing its PHP components.");
                if (!DatabaseComponentReady && DatabaseIsRunning)
                    throw new InvalidOperationException($"Stop {DatabaseServerName} before repairing its components.");
                if (_phpMyAdmin.IsRunning)
                    await _phpMyAdmin.StopAsync();

                await _components.InstallForPhpMyAdminAsync(UseMySql, ComponentProgress(token), token);
            }

            if (!DatabaseIsRunning)
                await StartSelectedDatabaseAsync(token);
            PrepareLocalShortcut();
            Uri address = await StartPhpMyAdminAsync(token);
            token.ThrowIfCancellationRequested();
            try
            {
                _openPhpMyAdminAddress(address);
            }
            catch (Win32Exception error)
            {
                throw new InvalidOperationException($"Open {address} in your browser. {error.Message}", error);
            }
        }, "Preparing phpMyAdmin…", "phpMyAdmin opened in your browser.");
    }

    private Task<Uri> StartPhpMyAdminAsync(CancellationToken token) =>
        _phpMyAdmin.StartAsync(_components.PhpDirectory, _components.PhpMyAdminDirectory,
            _settings.GetDatabasePort(SelectedDatabaseServer), token);

    private void OpenSqlConsole(object sender, RoutedEventArgs e) => RunLocalAction(() =>
    {
        if (!DatabaseIsRunning)
            return;

        if (UseMySql)
        {
            Process.Start(MySqlService.CreateConsole(_components.MySqlDirectory, _settings.MySqlPort))?.Dispose();
            Feedback.Text = "Enter the database password when the SQL console prompts you.";
            return;
        }

        string bin = Path.Combine(_components.MariaDbDirectory, "bin");
        var start = new ProcessStartInfo(Path.Combine(bin, "mariadb.exe"))
        {
            UseShellExecute = true,
            WorkingDirectory = bin
        };
        start.ArgumentList.Add("--no-defaults");
        start.ArgumentList.Add("--disable-ssl");
        start.ArgumentList.Add("--protocol=tcp");
        start.ArgumentList.Add("--host=127.0.0.1");
        start.ArgumentList.Add($"--port={_settings.DatabasePort}");
        start.ArgumentList.Add("--user=root");
        start.ArgumentList.Add("--password");
        Process.Start(start)?.Dispose();
        Feedback.Text = "Enter the database password when the SQL console prompts you.";
    });

    private void CopyDatabasePassword(object sender, RoutedEventArgs e) => RunLocalAction(() =>
    {
        if (DatabaseIsRunning && ActiveDatabasePassword is string password)
        {
            Clipboard.SetText(password);
            Feedback.Text = "Database password copied.";
        }
    });

    private void CopyActivityLog(object sender, RoutedEventArgs e) => RunLocalAction(() =>
    {
        if (ActivityLog.Text.Length > 0)
        {
            Clipboard.SetText(ActivityLog.Text);
            Feedback.Text = "Activity copied.";
        }
    });

    private void ShowAbout(object sender, RoutedEventArgs e) =>
        new AboutWindow { Owner = this }.ShowDialog();

    private void RunLocalAction(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            ReportError(error);
        }
        RefreshControls();
    }

    private void ReportError(Exception error)
    {
        Feedback.Text = error.Message;
        AppendLog(error.Message);
    }

    private void AppendLog(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() => AppendLog(message));
            return;
        }

        if (_log.Count == 150)
            _log.Dequeue();
        string entry = message.Length <= 2000 ? message : message[..2000] + "…";
        _log.Enqueue($"{DateTime.Now:HH:mm:ss}  {entry}");
        ActivityLog.Text = string.Join(Environment.NewLine, _log);
        ActivityLog.ScrollToEnd();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_finishedClosing)
            return;
        e.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        _operationCancellation?.Cancel();
        Feedback.Text = "Stopping servers…";
        RefreshControls();
        await _operation;
        try
        {
            await Task.WhenAll(_services.StopAllAsync(), _mysql.StopAsync(), _phpMyAdmin.StopAsync(),
                _phpMyAdminShortcut.DisposeAsync().AsTask());
        }
        catch (Exception error)
        {
            ReportError(error);
        }
        _statusTimer.Stop();
        _finishedClosing = true;
        // Queue the final close after WPF finishes the original Closing event.
        _ = Dispatcher.BeginInvoke(Close);
    }
}
