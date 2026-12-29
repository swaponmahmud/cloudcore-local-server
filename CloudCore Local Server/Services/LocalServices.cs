using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace CloudCoreLocalServer.Services;

public sealed class LocalServices
{
    private const string LoopbackHost = "127.0.0.1";
    private const string PasswordFileName = "root-password.txt";
    private static readonly string[] PhpExtensions =
        ["curl", "fileinfo", "gd", "intl", "mbstring", "mysqli", "openssl", "pdo_mysql", "zip"];

    // Keep project requests on loopback hosts and prevent direct requests for dotfiles.
    // Existing scripts and files use PHP's normal routing. Other paths use the project's index.php.
    private const string PhpRouter = """
        <?php
        $host = strtolower($_SERVER['HTTP_HOST'] ?? '');
        $port = $_SERVER['SERVER_PORT'];
        if ($host !== "127.0.0.1:$port" && $host !== "localhost:$port"
            && !($port == 80 && ($host === '127.0.0.1' || $host === 'localhost'))) {
            http_response_code(400);
            return;
        }

        $rawPath = parse_url($_SERVER['REQUEST_URI'], PHP_URL_PATH);
        if (!is_string($rawPath) || !str_starts_with($rawPath, '/')) {
            http_response_code(400);
            return;
        }
        if ($rawPath === getenv('CLOUDCORE_LOCALSERVER_READY', true)) {
            http_response_code(204);
            return;
        }

        $path = rawurldecode($rawPath);
        if (str_contains($path, '\\') || str_contains($path, ':') || preg_match('/[\x00-\x1f\x7f]/', $path)) {
            http_response_code(400);
            return;
        }
        $phpMyAdmin = getenv('CLOUDCORE_LOCALSERVER_PHPMYADMIN', true);
        if ($phpMyAdmin !== false && ($path === '/phpmyadmin' || $path === '/phpmyadmin/')) {
            if (($_SERVER['REMOTE_ADDR'] ?? '') !== '127.0.0.1') {
                http_response_code(404);
                return;
            }
            header('Location: ' . $phpMyAdmin, true, 302);
            return;
        }

        foreach (explode('/', $path) as $part) {
            if (str_starts_with($part, '.') || str_ends_with($part, '.') || str_ends_with($part, ' ')) {
                http_response_code(404);
                return;
            }
        }

        $root = $_SERVER['DOCUMENT_ROOT'];
        $target = $root . $path;
        $index = $root . '/index.php';
        if (is_file($target) || is_dir($target) || !is_file($index)) {
            return false;
        }

        $_SERVER['SCRIPT_FILENAME'] = $index;
        $_SERVER['SCRIPT_NAME'] = '/index.php';
        $_SERVER['PHP_SELF'] = '/index.php';
        unset($_SERVER['PATH_INFO']);
        require $index;
        """;

    private readonly string dataDirectory;
    private readonly string databaseDirectory;
    private readonly Action<string> log;
    private readonly SemaphoreSlim webOperations = new(1, 1);
    private readonly SemaphoreSlim databaseOperations = new(1, 1);
    private ManagedProcess? web;
    private ManagedProcess? fastCgi;
    private string? webErrorLog;
    private WebServerKind activeWebServer;
    private ManagedProcess? database;
    private string? databaseAdmin;
    private int databasePort;

    public LocalServices(string dataDirectory, Action<string> log)
    {
        this.dataDirectory = Path.GetFullPath(dataDirectory);
        this.log = log;
        databaseDirectory = Path.Combine(this.dataDirectory, "database");
    }

    public bool IsWebRunning => web?.IsRunning == true && (fastCgi?.IsRunning ?? true);
    public bool IsDatabaseRunning => database?.IsRunning == true;
    public string? DatabasePassword { get; private set; }

    public async Task StartWebAsync(string phpDirectory, string documentRoot, int port, CancellationToken token = default,
        WebServerKind webServer = WebServerKind.Php, string? serverDirectory = null,
        bool allowNetworkAccess = false, Uri? phpMyAdminShortcut = null)
    {
        await webOperations.WaitAsync(token);
        try
        {
            if (IsWebRunning)
                return;

            await StopWebProcessesAsync();
            string root = Path.GetFullPath(documentRoot);
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException($"The web folder does not exist: {root}");
            string[] privateFolders =
                ["database", "components", "mysql-database", "mysql-setup", WebEngineConfiguration.DirectoryName, PhpMyAdminService.StateDirectoryName];
            if (ContainsDirectory(root, dataDirectory) ||
                privateFolders.Any(folder => ContainsDirectory(Path.Combine(dataDirectory, folder), root)) ||
                IsPrivateInstallationFolder(root, AppContext.BaseDirectory))
            {
                throw new InvalidOperationException("Choose a project folder that does not overlap the server's runtime or database files.");
            }

            string displayName = WebServerName(webServer);
            if (allowNetworkAccess && webServer == WebServerKind.Php)
                throw new InvalidOperationException("Use Apache or Nginx to accept network requests. PHP built-in runs on this computer only.");

            string? shortcut = ValidatePhpMyAdminShortcut(phpMyAdminShortcut);
            VerifyPortAvailable(port, displayName, allowNetworkAccess ? IPAddress.Any : IPAddress.Loopback);
            if (webServer == WebServerKind.Php)
            {
                await StartPhpWebAsync(phpDirectory, root, port, shortcut, token);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(serverDirectory))
                    throw new InvalidOperationException($"Install {displayName} before starting it.");

                await StartGatewayAsync(phpDirectory, root, port, webServer, Path.GetFullPath(serverDirectory),
                    allowNetworkAccess, shortcut, token);
            }
            activeWebServer = webServer;
            log(allowNetworkAccess
                ? $"{displayName} accepts website requests on all IPv4 interfaces at port {FormatPort(port)}."
                : $"{displayName} is listening at http://{LoopbackHost}:{FormatPort(port)}/");
        }
        finally
        {
            webOperations.Release();
        }
    }

    internal static bool IsPrivateInstallationFolder(string webRoot, string installationDirectory)
    {
        string bundled = Path.Combine(installationDirectory, "component-archives");
        if (Directory.Exists(bundled) &&
            (ContainsDirectory(webRoot, bundled) || ContainsDirectory(bundled, webRoot)))
        {
            return true;
        }

        string www = Path.Combine(installationDirectory, "www");
        return Directory.Exists(www) &&
            (ContainsDirectory(webRoot, installationDirectory) ||
             (ContainsDirectory(installationDirectory, webRoot) && !ContainsDirectory(www, webRoot)));
    }

    private async Task StartPhpWebAsync(string phpDirectory, string root, int port, string? phpMyAdminShortcut, CancellationToken token)
    {
        Directory.CreateDirectory(dataDirectory);
        string router = Path.Combine(dataDirectory, "php-router.php");
        await File.WriteAllTextAsync(router, PhpRouter, token);

        string php = FindExecutable(phpDirectory, "php.exe");
        string healthPath = $"/.cloudcore-ready-{Guid.NewGuid():N}";
        var startInfo = CreateStartInfo(php, root,
            [.. PhpOptions(phpDirectory), "-S", $"{LoopbackHost}:{FormatPort(port)}", "-t", root, router]);
        startInfo.Environment.Remove("PHP_CLI_SERVER_WORKERS");
        startInfo.Environment["CLOUDCORE_LOCALSERVER_READY"] = healthPath;
        if (phpMyAdminShortcut is not null)
            startInfo.Environment["CLOUDCORE_LOCALSERVER_PHPMYADMIN"] = phpMyAdminShortcut;
        else
            startInfo.Environment.Remove("CLOUDCORE_LOCALSERVER_PHPMYADMIN");

        var process = ManagedProcess.Start(startInfo, line => log($"[PHP] {line}"));
        try
        {
            await WaitForWebAsync(process, "PHP", port, healthPath, token);
            web = process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    private async Task StartGatewayAsync(string phpDirectory, string root, int port,
        WebServerKind serverKind, string engineRoot, bool allowNetworkAccess, string? phpMyAdminShortcut,
        CancellationToken token)
    {
        string name = WebServerName(serverKind);
        string stateDirectory = Path.Combine(dataDirectory, WebEngineConfiguration.DirectoryName);
        string reservedSequence = serverKind == WebServerKind.Apache ? "${" : "$";
        if (new[] { root, engineRoot, stateDirectory }.Any(path => path.Contains(reservedSequence, StringComparison.Ordinal)))
            throw new InvalidOperationException($"{name} interprets {reservedSequence} in paths as configuration syntax. Use a folder without that sequence, or switch to the PHP built-in server.");

        Directory.CreateDirectory(stateDirectory);
        string configurationFile = Path.Combine(stateDirectory, $"{name.ToLowerInvariant()}.conf");
        string healthPath = $"/_cloudcore-ready-{Guid.NewGuid():N}";
        string listenPort = FormatPort(port);
        string backendPort = FormatPort(FindAvailableLocalPort(port));
        string gateway = serverKind == WebServerKind.Apache
            ? FindExecutable(Path.Combine(engineRoot, "bin"), "httpd.exe")
            : FindExecutable(engineRoot, "nginx.exe");
        var configuration = serverKind == WebServerKind.Apache
            ? WebEngineConfiguration.Apache(engineRoot, root, stateDirectory, configurationFile,
                listenPort, backendPort, healthPath, allowNetworkAccess, phpMyAdminShortcut)
            : WebEngineConfiguration.Nginx(engineRoot, root, stateDirectory, configurationFile,
                listenPort, backendPort, healthPath, allowNetworkAccess, phpMyAdminShortcut);
        await File.WriteAllTextAsync(configurationFile, configuration.Text, token);
        await File.WriteAllTextAsync(Path.Combine(stateDirectory, "health.php"), "<?php http_response_code(204);", token);
        if (configuration.ErrorLog is string errorLog)
            await File.WriteAllTextAsync(errorLog, "", token);

        string cgiPath = FindExecutable(phpDirectory, "php-cgi.exe");
        var cgiStart = CreateStartInfo(cgiPath, root,
            [.. PhpOptions(phpDirectory), "-d", "cgi.force_redirect=0", "-d", "cgi.fix_pathinfo=0",
                "-b", $"{LoopbackHost}:{backendPort}"]);
        cgiStart.Environment.Remove("PHP_FCGI_CHILDREN");
        cgiStart.Environment["PHP_FCGI_MAX_REQUESTS"] = "0";
        cgiStart.Environment["FCGI_WEB_SERVER_ADDRS"] = LoopbackHost;

        var backend = ManagedProcess.Start(cgiStart, line => log($"[PHP-CGI] {line}"));
        ManagedProcess? frontend = null;
        try
        {
            string workingDirectory = serverKind == WebServerKind.Nginx ? stateDirectory : engineRoot;
            frontend = ManagedProcess.Start(CreateStartInfo(gateway, workingDirectory, configuration.Arguments),
                line => log($"[{name}] {line}"));
            await WaitForWebAsync(frontend, name, port, healthPath, token, backend, configuration.ErrorLog);
            web = frontend;
            fastCgi = backend;
            webErrorLog = configuration.ErrorLog;
            _ = ObserveGatewayExitAsync(frontend, backend, name);
        }
        catch
        {
            frontend?.Dispose();
            backend.Dispose();
            throw;
        }
    }

    private async Task ObserveGatewayExitAsync(ManagedProcess frontend, ManagedProcess backend, string name)
    {
        try
        {
            while (frontend.IsRunning && backend.IsRunning)
                await Task.Delay(500);
            await webOperations.WaitAsync();
            try
            {
                if (!ReferenceEquals(web, frontend))
                    return;

                string details = ReadRecentWebErrors(webErrorLog);
                log($"{name} or its PHP-CGI process stopped unexpectedly.{details}");
                await StopWebProcessesAsync();
            }
            finally
            {
                webOperations.Release();
            }
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
        {
            log($"[{name}] {error.Message}");
        }
    }

    internal static string[] PhpOptions(string phpDirectory)
    {
        string extensions = Path.GetFullPath(Path.Combine(phpDirectory, "ext"));
        var extensionOptions = PhpExtensions.SelectMany(extension => new[] { "-d", $"extension={extension}" });
        return ["-n", "-d", $"extension_dir={extensions}", "-d", "expose_php=0", .. extensionOptions];
    }

    private static string WebServerName(WebServerKind kind) => kind switch
    {
        WebServerKind.Php => "PHP",
        WebServerKind.Apache => "Apache",
        WebServerKind.Nginx => "Nginx",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string? ValidatePhpMyAdminShortcut(Uri? shortcut)
    {
        if (shortcut is null)
            return null;

        if (!shortcut.IsAbsoluteUri || shortcut.Scheme != Uri.UriSchemeHttp ||
            !IPAddress.TryParse(shortcut.Host, out IPAddress? address) ||
            address.AddressFamily != AddressFamily.InterNetwork || !IPAddress.IsLoopback(address) ||
            shortcut.AbsolutePath is not ("/" or "/phpmyadmin") || shortcut.Query.Length != 0 ||
            shortcut.Fragment.Length != 0 || shortcut.UserInfo.Length != 0)
        {
            throw new ArgumentException("The phpMyAdmin shortcut must point to a local HTTP address.", nameof(shortcut));
        }
        return shortcut.AbsoluteUri;
    }

    public async Task StartDatabaseAsync(string mariaDbDirectory, int port, CancellationToken cancellationToken = default)
    {
        await databaseOperations.WaitAsync(cancellationToken);
        try
        {
            if (IsDatabaseRunning)
                return;

            database?.Dispose();
            database = null;
            DatabasePassword = null;
            VerifyPortAvailable(port, "MariaDB");

            string root = Path.GetFullPath(mariaDbDirectory);
            string bin = Path.Combine(root, "bin");
            string server = FindExecutable(bin, "mariadbd.exe", "mysqld.exe");
            string admin = FindExecutable(bin, "mariadb-admin.exe", "mysqladmin.exe");
            string password = await InitializeDatabaseAsync(bin, cancellationToken);

            var startInfo = CreateStartInfo(server, root,
                ["--no-defaults", "--console", $"--basedir={root}", $"--datadir={databaseDirectory}",
                    $"--bind-address={LoopbackHost}", $"--port={FormatPort(port)}"]);
            var process = ManagedProcess.Start(startInfo, line => log($"[MariaDB] {line}"), password);
            try
            {
                await WaitForDatabaseAsync(process, admin, port, password, cancellationToken);
                databaseAdmin = admin;
                databasePort = port;
                DatabasePassword = password;
                database = process;
                log($"MariaDB is listening at {LoopbackHost}:{FormatPort(port)}");
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        finally
        {
            databaseOperations.Release();
        }
    }

    public async Task StopWebAsync()
    {
        await webOperations.WaitAsync();
        try
        {
            if (web is null)
                return;

            await StopWebProcessesAsync();
            log($"{WebServerName(activeWebServer)} stopped.");
        }
        finally
        {
            webOperations.Release();
        }
    }

    private async Task StopWebProcessesAsync()
    {
        using var frontend = web;
        using var backend = fastCgi;
        web = null;
        fastCgi = null;
        webErrorLog = null;
        await Task.WhenAll(frontend?.TerminateAsync() ?? Task.CompletedTask, backend?.TerminateAsync() ?? Task.CompletedTask);
    }

    public async Task StopDatabaseAsync()
    {
        await databaseOperations.WaitAsync();
        try
        {
            if (database is not { } process)
                return;

            database = null;
            using (process)
            {
                if (process.IsRunning)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    try
                    {
                        using var client = ManagedProcess.Start(DatabaseAdminCommand(databaseAdmin!, databasePort, DatabasePassword!, "shutdown"));
                        await client.WaitForExitAsync(timeout.Token);
                        if (client.ExitCode != 0)
                            throw new InvalidOperationException(client.RecentOutput);

                        await process.WaitForExitAsync(timeout.Token);
                    }
                    catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
                    {
                        log("MariaDB did not complete a graceful shutdown. Closing its process.");
                        await process.TerminateAsync();
                    }
                }
            }
            log("MariaDB stopped.");
        }
        finally
        {
            databaseOperations.Release();
        }
    }

    public Task StopAllAsync() => Task.WhenAll(StopWebAsync(), StopDatabaseAsync());

    private async Task<string> InitializeDatabaseAsync(string bin, CancellationToken cancellationToken)
    {
        if (Directory.Exists(databaseDirectory))
        {
            string passwordPath = Path.Combine(databaseDirectory, PasswordFileName);
            string savedPassword;
            try
            {
                savedPassword = (await File.ReadAllTextAsync(passwordPath, cancellationToken)).Trim();
            }
            catch (FileNotFoundException error)
            {
                throw new InvalidOperationException($"MariaDB's saved password file is missing. Restore it from a backup and start MariaDB again: {passwordPath}", error);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"MariaDB could not read its saved password file. Close any program using it or restore access, then try again: {passwordPath}", error);
            }

            if (savedPassword.Length == 0 || savedPassword.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new InvalidOperationException($"MariaDB's saved password file is invalid. Restore it from a backup and start MariaDB again: {passwordPath}");

            return savedPassword;
        }

        string installer = FindExecutable(bin, "mariadb-install-db.exe", "mysql_install_db.exe");
        Directory.CreateDirectory(dataDirectory);
        // Keep staging on the same volume as the live data for atomic directory promotion.
        string stage = Path.Combine(dataDirectory, $".database-init-{Guid.NewGuid():N}");
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        try
        {
            Directory.CreateDirectory(stage);
            log("Initializing MariaDB data. This is required on the first start.");
            var command = CreateStartInfo(installer, bin, [$"--datadir={stage}", $"--password={password}"]);
            using var process = ManagedProcess.Start(command, line => log($"[MariaDB] {line}"), password);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { await process.TerminateAsync(); }
                catch (OperationCanceledException) { log("MariaDB initialization did not close promptly."); }
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("MariaDB did not finish initializing within two minutes.");
            }

            if (process.ExitCode != 0 || !Directory.Exists(Path.Combine(stage, "mysql")))
                throw LaunchError("MariaDB could not initialize its data directory.", process);

            // The bootstrap configuration references the staging path. Startup uses explicit arguments.
            File.Delete(Path.Combine(stage, "my.ini"));
            await File.WriteAllTextAsync(Path.Combine(stage, PasswordFileName), password, cancellationToken);
            Directory.Move(stage, databaseDirectory);
            return password;
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                try { Directory.Delete(stage, recursive: true); }
                catch (IOException) { log($"Could not remove incomplete MariaDB files from {stage}."); }
                catch (UnauthorizedAccessException) { log($"Could not remove incomplete MariaDB files from {stage}."); }
            }
        }
    }

    private static async Task WaitForWebAsync(ManagedProcess process, string service, int port, string healthPath,
        CancellationToken cancellationToken, ManagedProcess? backend = null, string? errorLog = null)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        client.Timeout = TimeSpan.FromMilliseconds(500);
        var endpoint = new Uri($"http://{LoopbackHost}:{FormatPort(port)}{healthPath}");
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(12))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (backend is not null && !backend.IsRunning)
            {
                using var backendOutputTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                backendOutputTimeout.CancelAfter(TimeSpan.FromSeconds(1));
                try { await backend.WaitForExitAsync(backendOutputTimeout.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                throw LaunchError("The bundled PHP-CGI process did not start.", backend);
            }

            if (!process.IsRunning)
            {
                using var frontendOutputTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                frontendOutputTimeout.CancelAfter(TimeSpan.FromSeconds(1));
                try { await process.WaitForExitAsync(frontendOutputTimeout.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                break;
            }

            try
            {
                using var response = await client.GetAsync(endpoint, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NoContent && process.IsRunning && (backend?.IsRunning ?? true))
                    return;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }

            await Task.Delay(150, cancellationToken);
        }

        throw LaunchError($"{service} did not start on port {FormatPort(port)}.{ReadRecentWebErrors(errorLog)}", process);
    }

    private static string ReadRecentWebErrors(string? path)
    {
        if (path is null)
            return "";

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 4096)
                stream.Seek(-4096, SeekOrigin.End);
            using var reader = new StreamReader(stream);
            string text = reader.ReadToEnd().Trim();
            return text.Length == 0 ? "" : $"{Environment.NewLine}{text}";
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    private static async Task WaitForDatabaseAsync(ManagedProcess process, string admin, int port, string password, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(30))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.IsRunning)
            {
                await process.WaitForExitAsync(cancellationToken);
                break;
            }

            using var adminProcess = ManagedProcess.Start(DatabaseAdminCommand(admin, port, password, "status"), secret: password);
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await adminProcess.WaitForExitAsync(probeTimeout.Token);
                if (adminProcess.ExitCode == 0 && process.IsRunning)
                    return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }

            await Task.Delay(250, cancellationToken);
        }

        throw LaunchError($"MariaDB did not start on port {FormatPort(port)}.", process);
    }

    private static ProcessStartInfo DatabaseAdminCommand(string executable, int port, string password, string operation)
    {
        var command = CreateStartInfo(executable, Path.GetDirectoryName(executable)!,
            ["--no-defaults", "--protocol=tcp", $"--host={LoopbackHost}", $"--port={FormatPort(port)}",
                "--user=root", "--connect-timeout=2", "--disable-ssl", operation]);
        command.Environment["MYSQL_PWD"] = password;
        return command;
    }

    internal static ProcessStartInfo CreateStartInfo(string executable, string workingDirectory, IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo(executable) { WorkingDirectory = workingDirectory };
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    internal static string FindExecutable(string directory, params string[] names)
    {
        foreach (string name in names)
        {
            string path = Path.GetFullPath(Path.Combine(directory, name));
            if (File.Exists(path))
                return path;
        }

        throw new FileNotFoundException($"{names[0]} is missing from {directory}. Reinstall the server components.");
    }

    internal static string FormatPort(int port) => port.ToString(CultureInfo.InvariantCulture);

    private static bool ContainsDirectory(string parent, string child)
    {
        string relativePath = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(relativePath) && relativePath != ".." &&
            !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static int FindAvailableLocalPort(int avoidPort)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        listener.Start();
        int candidate = ((IPEndPoint)listener.LocalEndpoint).Port;
        if (candidate != avoidPort)
            return candidate;

        using var second = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        second.Start();
        return ((IPEndPoint)second.LocalEndpoint).Port;
    }

    internal static void VerifyPortAvailable(int port, string service, IPAddress? bindAddress = null)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Enter a port from 1 to 65535.");

        var listener = new TcpListener(bindAddress ?? IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
        }
        catch (SocketException error)
        {
            throw new InvalidOperationException($"{service} cannot use port {FormatPort(port)}. Choose another port or close the process using it.", error);
        }
        finally
        {
            listener.Stop();
        }
    }

    internal static InvalidOperationException LaunchError(string message, ManagedProcess process)
    {
        string output = process.RecentOutput;
        if (!string.IsNullOrWhiteSpace(output))
            return new InvalidOperationException($"{message}{Environment.NewLine}{output}");

        if (!process.IsRunning)
        {
            if (process.ExitCode == unchecked((int)0xC0000135))
                return new InvalidOperationException($"{message} A required DLL could not be loaded. Run Setup again to repair the Microsoft Visual C++ Runtime.");

            return new InvalidOperationException($"{message} The process exited with code 0x{process.ExitCode:X8}.");
        }
        return new InvalidOperationException(message);
    }
}
