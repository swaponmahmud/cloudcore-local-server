using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudCoreLocalServer;
using CloudCoreLocalServer.Components;
using CloudCoreLocalServer.Services;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--stage-components", var source, var destination])
        {
            try
            {
                StageComponents(source, destination);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        if (args.Length is < 3 or > 4 || (args.Length == 4 && args[3] != "--with-servers"))
        {
            Console.Error.WriteLine("Usage: CloudCoreLocalServer.Smoke <test data folder> <publish folder> <image folder> [--with-servers]");
            return 2;
        }

        string data = Path.GetFullPath(args[0]);
        string publish = Path.GetFullPath(args[1]);
        string images = Path.GetFullPath(args[2]);
        bool withServers = args.Length == 4;
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(images);
        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Uri? openedPhpMyAdmin = null;
        var main = new MainWindow(data, address => openedPhpMyAdmin = address)
        {
            ShowInTaskbar = false, ShowActivated = false
        };
        app.MainWindow = main;
        int result = 1;

        main.Loaded += async (_, _) =>
        {
            try
            {
                CheckPackage(publish);
                CheckWebRoot(data);
                CheckAbout(main, images);
                if (withServers)
                    await CheckServers(main, data, () => openedPhpMyAdmin);
                Render(main, Path.Combine(images, "Dashboard.png"));
                Console.WriteLine("CloudCore Local Server smoke checks passed.");
                result = 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Console.Error.WriteLine(main.ActivityLog.Text);
            }
            finally
            {
                main.Close();
            }
        };
        main.Closed += (_, _) => app.Shutdown();
        app.Run(main);
        return result;
    }

    private static void StageComponents(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var (fileName, expectedHash, length) in ServerComponents.ArchiveManifest)
        {
            using var input = File.OpenRead(Path.Combine(source, fileName));
            Check(input.Length == length, $"{fileName} has the wrong length.");
            using var output = new FileStream(Path.Combine(destination, fileName), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None);
            input.CopyTo(output);
            output.Position = 0;
            string hash = Convert.ToHexString(SHA256.HashData(output));
            Check(hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase), $"{fileName} failed its SHA-256 check.");
            Console.WriteLine($"Verified {fileName}");
        }
    }

    private static void CheckPackage(string publish)
    {
        var metadata = FileVersionInfo.GetVersionInfo(Path.Combine(publish, "CloudCoreLocalServer.exe"));
        Check(metadata.CompanyName == "CloudCoreSoft", $"Unexpected EXE publisher {metadata.CompanyName}");
        Check(metadata.ProductName == ProductInfo.Name, $"Unexpected EXE product {metadata.ProductName}");
        Check(metadata.FileVersion == ProductInfo.Version + ".0", $"Unexpected EXE version {metadata.FileVersion}");

        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(publish, "CloudCoreLocalServer.runtimeconfig.json")));
        JsonElement options = config.RootElement.GetProperty("runtimeOptions");
        Check(options.GetProperty("rollForward").GetString() == "LatestPatch", "Unexpected patch roll-forward policy.");
        var desktop = options.GetProperty("frameworks").EnumerateArray()
            .Single(framework => framework.GetProperty("name").GetString() == "Microsoft.WindowsDesktop.App");
        Check(desktop.GetProperty("version").GetString() == "10.0.0", "Unexpected desktop runtime floor.");
    }

    private static void CheckWebRoot(string data)
    {
        string scratch = Path.Combine(data, $"www-smoke-{Guid.NewGuid():N}");
        string installed = Path.Combine(scratch, "installed");
        string www = Path.Combine(installed, "www");
        string profile = Path.Combine(scratch, "profile");
        try
        {
            Directory.CreateDirectory(www);
            Check(MainWindow.PrepareDefaultWebRoot(installed, profile) == www &&
                File.Exists(Path.Combine(www, "index.php")), "Fresh installs should serve the bundled layout's www folder.");

            File.Delete(Path.Combine(www, "index.php"));
            string index = Path.Combine(www, "index.html");
            File.WriteAllText(index, "Existing project");
            Check(MainWindow.PrepareDefaultWebRoot(installed, profile) == www &&
                File.ReadAllText(index) == "Existing project" && !File.Exists(Path.Combine(www, "index.php")),
                "Preparing www changed an existing project.");

            string savedRoot = Path.Combine(scratch, "custom");
            var settings = new Settings(savedRoot);
            string savedSettings = Path.Combine(scratch, "settings.json");
            settings.Save(savedSettings);
            Check(Settings.Load(savedSettings, () => throw new InvalidOperationException("Unexpected starter site"), _ => { })
                == settings, "A previously selected web root was replaced by the installation default.");

            string archives = Path.Combine(installed, "component-archives");
            Directory.CreateDirectory(archives);
            Check(LocalServices.IsPrivateInstallationFolder(installed, installed) &&
                LocalServices.IsPrivateInstallationFolder(scratch, installed) &&
                LocalServices.IsPrivateInstallationFolder(archives, installed) &&
                !LocalServices.IsPrivateInstallationFolder(www, installed) &&
                !LocalServices.IsPrivateInstallationFolder(Path.Combine(www, "example"), installed) &&
                !LocalServices.IsPrivateInstallationFolder(savedRoot, installed),
                "The installed layout did not isolate the application files from user projects.");

            string portable = Path.Combine(scratch, "portable");
            string fallback = Path.Combine(profile, "Site");
            Check(MainWindow.PrepareDefaultWebRoot(portable, profile) == fallback &&
                File.Exists(Path.Combine(fallback, "index.php")), "An install without www should prepare the per-user starter site.");
        }
        finally
        {
            if (Directory.Exists(scratch))
                Directory.Delete(scratch, recursive: true);
        }
    }

    private static void CheckAbout(MainWindow owner, string images)
    {
        Exception? failure = null;
        bool visible = false;
        _ = owner.Dispatcher.BeginInvoke(() =>
        {
            var about = Application.Current.Windows.OfType<AboutWindow>().SingleOrDefault();
            try
            {
                Check(about is { IsVisible: true }, "The About button did not open a visible About window.");
                Check(about!.PublisherLabel.IsVisible && about.PublisherLabel.Text == "Publisher: CloudCoreSoft",
                    "The About window publisher text is missing.");
                Check(about.WebsiteLink.NavigateUri.AbsoluteUri == "https://cloudcoresoft.com/", "The About link is incorrect.");
                Render(about, Path.Combine(images, "About.png"));
                visible = true;
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                about?.Close();
            }
        }, DispatcherPriority.Background);

        Click(owner.AboutButton);
        if (failure is not null)
            throw new InvalidOperationException("About verification failed.", failure);
        Check(visible, "About dialog did not open.");
    }

    private static async Task CheckServers(MainWindow main, string data, Func<Uri?> openedPhpMyAdmin)
    {
        var components = new ServerComponents(data);
        Check(components.IsPhpReady && components.IsApacheReady && components.IsNginxReady &&
            components.IsMariaDbReady && components.IsMySqlReady,
            "Install the web and database components into the test data folder before this check.");
        Check(main.ChooseFolder.IsEnabled && main.OpenFolder.IsEnabled, "The starter web root is unavailable.");
        Check(main.OpenPhpMyAdminButton.IsEnabled, "The dashboard cannot start phpMyAdmin with components installed.");
        Uri gateway = main.PhpMyAdminGateway ?? throw new InvalidOperationException("The phpMyAdmin shortcut did not start.");
        bool ownsPort80 = main.OwnsShortcutPort80;
        Uri shortcut = ownsPort80 ? new Uri("http://localhost/phpmyadmin") : gateway;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using (HttpResponseMessage unavailable = await client.GetAsync(shortcut))
            Check(unavailable.StatusCode == HttpStatusCode.ServiceUnavailable, "The admin shortcut did not explain that the database is stopped.");
        string firstFolder = main.FolderPath.Text;
        Check(Directory.Exists(firstFolder), "The test project folder is unavailable.");

        main.WebServerPicker.SelectedValue = WebServerKind.Php;
        main.DatabaseServerPicker.SelectedValue = DatabaseServerKind.MariaDb;
        main.PhpPort.Text = "80";
        Check(main.SiteAddress.Text == "http://127.0.0.1/", "The dashboard did not accept HTTP port 80.");

        (int webPort, int mariaDbPort, int mysqlPort) = ReserveTestPorts(ownsPort80);
        main.PhpPort.Text = webPort.ToString();
        main.DatabasePort.Text = "0";
        string address = main.SiteAddress.Text;
        await StartPhp(main);
        await CheckPhpPage(client, address, WebServerKind.Php);
        Check(!main.ChooseFolder.IsEnabled && !main.WebServerPicker.IsEnabled,
            "The project or web server can change while PHP is running.");
        main.DatabasePort.Text = mariaDbPort.ToString();
        await StartDatabase(main);
        if (!components.IsPhpMyAdminReady)
        {
            Check(!main.InstallComponents.IsEnabled, "The regression must start with the website and database running.");
            Click(main.OpenPhpMyAdminButton);
            await WaitForAsync(() => openedPhpMyAdmin() is not null && main.OpenPhpMyAdminButton.IsEnabled, main);
            Check(components.IsPhpMyAdminReady && main.PhpStatus.Text == "Running" && main.DatabaseStatus.Text == "Running",
                "The phpMyAdmin button did not install the missing component while keeping both servers running.");
            Console.WriteLine("Verified first-click phpMyAdmin extraction while the website and database were running.");
        }
        await CheckPhpMyAdmin(shortcut, data, "database", ServerComponents.MariaDbVersion);
        await CheckDatabase(main, client, address, firstFolder, Path.Combine(data, "database", "root-password.txt"), "MariaDB");

        Click(main.TogglePhp);
        await WaitForAsync(() => main.PhpStatus.Text == "Stopped" && main.TogglePhp.IsEnabled, main);
        main.DatabaseServerPicker.SelectedValue = DatabaseServerKind.MySql;
        main.PhpPort.Text = "0";
        main.DatabasePort.Text = mysqlPort.ToString();
        Uri? previousAddress = openedPhpMyAdmin();
        Click(main.OpenPhpMyAdminButton);
        await WaitForAsync(() => main.OpenPhpMyAdminButton.IsEnabled &&
            openedPhpMyAdmin() is Uri address && address != previousAddress, main);
        Check(main.DatabaseStatus.Text == "Running", "The phpMyAdmin button did not start the selected MySQL database.");
        await CheckPhpMyAdmin(openedPhpMyAdmin()!, data, "mysql-database", MySqlServerVersion());
        await CheckPhpMyAdmin(shortcut, data, "mysql-database", MySqlServerVersion());
        main.PhpPort.Text = webPort.ToString();
        await StartPhp(main);
        await CheckDatabase(main, client, address, firstFolder, Path.Combine(data, "mysql-database", "root-password.txt"), "MySQL");

        Click(main.TogglePhp);
        await WaitForAsync(() => main.PhpStatus.Text == "Stopped" && main.TogglePhp.IsEnabled, main);
        Check(!main.OpenSite.IsEnabled && main.ChooseFolder.IsEnabled, "The dashboard did not reset after stopping PHP.");
        Check(main.Feedback.Text == "PHP stopped.", "A normal stop was reported as an unexpected server exit.");

        using (TcpListener occupied = StartTestListener(0))
        {
            int occupiedPort = PortOf(occupied);
            main.PhpPort.Text = occupiedPort.ToString();
            Click(main.TogglePhp);
            await WaitForAsync(() => main.Feedback.Text.Contains($"cannot use port {occupiedPort}.", StringComparison.Ordinal), main);
            Check(!main.OpenSite.IsEnabled, "The dashboard opened a port owned by another service.");
        }
        main.PhpPort.Text = webPort.ToString();

        foreach (WebServerKind server in new[] { WebServerKind.Apache, WebServerKind.Nginx })
        {
            main.WebServerPicker.SelectedValue = server;
            main.NetworkAccess.IsChecked = false;
            await StartPhp(main);
            await CheckPhpPage(client, address, server);
            using (HttpResponseMessage unavailable = await client.GetAsync(new Uri(new Uri(address), "phpmyadmin")))
                Check(unavailable.StatusCode == HttpStatusCode.ServiceUnavailable, $"{server} did not route its local phpMyAdmin shortcut.");
            Click(main.TogglePhp);
            await WaitForAsync(() => main.PhpStatus.Text == "Stopped" && main.TogglePhp.IsEnabled, main);
        }

        var saved = Settings.Load(Path.Combine(data, "settings.json"), () => "", _ => { });
        Check(saved == new Settings(firstFolder, webPort, mariaDbPort, mysqlPort,
            WebServerKind.Nginx, DatabaseServerKind.MySql), "The project, engines and ports did not persist.");
        await CheckNetworkAccess(main, client);
        Console.WriteLine($"Verified PHP, Apache and Nginx on TCP {webPort}, MariaDB on {mariaDbPort}, and MySQL on {mysqlPort}.");
        Console.WriteLine($"Verified phpMyAdmin dashboard and login through {(ownsPort80 ? "http://localhost/phpmyadmin" : "the private shortcut gateway")}, including button-started MySQL.");
    }

    private static async Task CheckNetworkAccess(MainWindow main, HttpClient client)
    {
        IPAddress? networkAddress = NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up && network.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        if (networkAddress is null)
        {
            Console.WriteLine("Network access smoke skipped because the test host had no other IPv4 interface.");
            return;
        }

        foreach (WebServerKind server in new[] { WebServerKind.Apache, WebServerKind.Nginx })
        {
            int port;
            using (var reserved = StartTestListener(0))
                port = PortOf(reserved);
            main.WebServerPicker.SelectedValue = server;
            main.NetworkAccess.IsChecked = true;
            main.PhpPort.Text = port.ToString();
            await StartPhp(main);

            string address = $"http://{networkAddress}:{port}/";
            await CheckPhpPage(client, address, server);
            using (var request = new HttpRequestMessage(HttpMethod.Get, address + "phpmyadmin"))
            {
                request.Headers.Host = $"localhost:{port}";
                using var response = await client.SendAsync(request);
                Check(response.StatusCode == HttpStatusCode.NotFound, $"{server} exposed the phpMyAdmin shortcut on a network interface.");
            }

            Click(main.TogglePhp);
            await WaitForAsync(() => main.PhpStatus.Text == "Stopped" && main.TogglePhp.IsEnabled, main);
        }
        Console.WriteLine("Verified Apache and Nginx project HTTP over the test host's LAN IPv4 with the local admin route isolated.");
    }

    private static async Task CheckPhpMyAdmin(Uri shortcut, string data, string databaseFolder, string expectedVersion)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
        using var response = await client.GetAsync(shortcut);
        response.EnsureSuccessStatusCode();
        Uri address = response.RequestMessage!.RequestUri!;
        Check(address.IsLoopback, "The phpMyAdmin shortcut redirected outside loopback.");
        string login = await response.Content.ReadAsStringAsync();
        Check(login.Contains("name=\"pma_username\"", StringComparison.Ordinal) &&
            login.Contains("name=\"pma_password\"", StringComparison.Ordinal) &&
            !login.Contains("name=\"pma_servername\"", StringComparison.Ordinal),
            "phpMyAdmin did not show a login for the configured local database.");

        string password = (await File.ReadAllTextAsync(Path.Combine(data, databaseFolder, "root-password.txt"))).Trim();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["pma_username"] = "root",
            ["pma_password"] = password,
            ["server"] = "1",
            ["set_session"] = ReadLoginField(login, "set_session"),
            ["token"] = ReadLoginField(login, "token"),
            ["lang"] = "en"
        });
        using var signedIn = await client.PostAsync(new Uri(address, "index.php?route=/"), form);
        signedIn.EnsureSuccessStatusCode();
        string dashboard = await signedIn.Content.ReadAsStringAsync();
        Check(dashboard.Contains(expectedVersion, StringComparison.OrdinalIgnoreCase) &&
            !dashboard.Contains("name=\"pma_username\"", StringComparison.Ordinal),
            "phpMyAdmin did not sign into the selected local database.");
    }

    private static string ReadLoginField(string login, string field)
    {
        Match match = Regex.Match(login, $"name=\"{Regex.Escape(field)}\"\\s+value=\"([^\"]+)\"");
        Check(match.Success, $"phpMyAdmin did not supply the {field} field.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static async Task StartPhp(MainWindow main)
    {
        Click(main.TogglePhp);
        await WaitForAsync(() => main.PhpStatus.Text == "Running" && main.OpenSite.IsEnabled, main);
    }

    private static async Task StartDatabase(MainWindow main)
    {
        Click(main.ToggleDatabase);
        await WaitForAsync(() => main.DatabaseStatus.Text == "Running" && main.CopyPassword.IsEnabled &&
            main.ToggleDatabase.IsEnabled, main);
    }

    private static async Task CheckPhpPage(HttpClient client, string address, WebServerKind server)
    {
        using var response = await client.GetAsync(address);
        response.EnsureSuccessStatusCode();
        string page = await response.Content.ReadAsStringAsync();
        Check(page.Contains("PHP is running", StringComparison.Ordinal) &&
              page.Contains(ServerComponents.PhpVersion, StringComparison.Ordinal), $"{server} did not render the starter site.");
        if (server != WebServerKind.Php)
            Check(response.Headers.Server.ToString().Contains(server.ToString(), StringComparison.OrdinalIgnoreCase),
                $"Expected a response from {server}.");
    }

    private static async Task CheckDatabase(MainWindow main, HttpClient client, string address, string webRoot,
        string passwordPath, string name)
    {
        Check(!main.DatabaseServerPicker.IsEnabled, "The database engine can change while the database is running.");
        string password = (await File.ReadAllTextAsync(passwordPath)).Trim();
        string queryFile = $"database-smoke-{Guid.NewGuid():N}.php";
        string queryPath = Path.Combine(webRoot, queryFile);
        try
        {
            await File.WriteAllTextAsync(queryPath, $$"""
                <?php
                $db = new mysqli('127.0.0.1', 'root', file_get_contents('php://input'), '', {{int.Parse(main.DatabasePort.Text)}});
                $row = $db->query('SELECT @@default_storage_engine, VERSION()')->fetch_row();
                echo implode('|', $row);
                """);
            await CheckInnoDb(client, address + queryFile, name, password);
            Click(main.ToggleDatabase);
            await WaitForAsync(() => main.DatabaseStatus.Text == "Stopped" && main.ToggleDatabase.IsEnabled, main);
            await StartDatabase(main);
            await CheckInnoDb(client, address + queryFile, name, password);
            Click(main.ToggleDatabase);
            await WaitForAsync(() => main.DatabaseStatus.Text == "Stopped" && main.ToggleDatabase.IsEnabled, main);
        }
        finally
        {
            File.Delete(queryPath);
        }
    }

    private static async Task CheckInnoDb(HttpClient client, string url, string name, string password)
    {
        using var body = new StringContent(password);
        using var response = await client.PostAsync(url, body);
        response.EnsureSuccessStatusCode();
        string result = await response.Content.ReadAsStringAsync();
        string expected = name == "MariaDB" ? ServerComponents.MariaDbVersion : MySqlServerVersion();
        Check(result.StartsWith($"InnoDB|{expected}", StringComparison.OrdinalIgnoreCase),
            $"PHP did not connect to {name} or its default storage engine was not InnoDB.");
    }

    private static string MySqlServerVersion() => string.Join('.', ServerComponents.MySqlVersion.Split('.').Take(3));

    private static (int, int, int) ReserveTestPorts(bool useShortcutPort)
    {
        using var http = useShortcutPort ? null : StartTestListener(0);
        using var mySql = StartTestListener(3306);
        using var mariaDb = StartTestListener(0);
        return (http is null ? 80 : PortOf(http), PortOf(mariaDb), PortOf(mySql));
    }

    private static TcpListener StartTestListener(int preferredPort)
    {
        var listener = new TcpListener(IPAddress.Loopback, preferredPort) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
            return listener;
        }
        catch (SocketException) when (preferredPort != 0)
        {
            listener.Stop();
            return StartTestListener(0);
        }
    }

    private static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static async Task WaitForAsync(Func<bool> ready, MainWindow main)
    {
        var time = Stopwatch.StartNew();
        while (!ready())
        {
            if (time.Elapsed > TimeSpan.FromSeconds(45))
                throw new TimeoutException(main.Feedback.Text);
            await Task.Delay(80);
        }
    }

    private static void Click(Button button)
    {
        Check(button.IsEnabled && button.IsVisible, $"Cannot invoke {button.Name}.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static void Render(Window window, string output)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX,
            dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var width = Math.Min(bitmap.PixelWidth, (int)Math.Ceiling(
            (content.ActualWidth + content.Margin.Left + content.Margin.Right) * dpi.DpiScaleX));
        var height = Math.Min(bitmap.PixelHeight, (int)Math.Ceiling(
            (content.ActualHeight + content.Margin.Top + content.Margin.Bottom) * dpi.DpiScaleY));
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(new CroppedBitmap(bitmap, new Int32Rect(0, 0, width, height))));
        using var stream = File.Create(output);
        png.Save(stream);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
