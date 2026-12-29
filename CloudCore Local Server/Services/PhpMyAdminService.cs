using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace CloudCoreLocalServer.Services;

public sealed class PhpMyAdminService(string dataDirectory, Action<string> log)
{
    internal const string StateDirectoryName = "phpmyadmin-state";
    private const string AdminHost = "127.0.0.2";
    private const string ConfigVariable = "CLOUDCORE_PHPMYADMIN_CONFIG";
    private const string HostVariable = "CLOUDCORE_PHPMYADMIN_HOST";

    private const string ConfigLoader = """
        <?php
        if (!defined('PHPMYADMIN')) {
            http_response_code(404);
            exit;
        }
        $cloudCoreConfig = getenv('CLOUDCORE_PHPMYADMIN_CONFIG', true);
        if ($cloudCoreConfig === false || !is_file($cloudCoreConfig)) {
            http_response_code(503);
            exit;
        }
        require $cloudCoreConfig;
        """;

    private const string Router = """
        <?php
        if (($_SERVER['HTTP_HOST'] ?? '') !== getenv('CLOUDCORE_PHPMYADMIN_HOST', true)) {
            http_response_code(400);
            return;
        }

        $rawPath = parse_url($_SERVER['REQUEST_URI'], PHP_URL_PATH);
        if (!is_string($rawPath) || !str_starts_with($rawPath, '/')) {
            http_response_code(400);
            return;
        }
        $path = rawurldecode($rawPath);
        if (str_contains($path, '\\') || str_contains($path, ':') || preg_match('/[\x00-\x1f\x7f]/', $path)) {
            http_response_code(400);
            return;
        }
        foreach (explode('/', $path) as $part) {
            if (str_starts_with($part, '.') || str_ends_with($part, '.') || str_ends_with($part, ' ')) {
                http_response_code(404);
                return;
            }
        }

        if (preg_match('~^/(?:config[^/]*\.php|setup|vendor|libraries|templates|sql)(?:/|$)~i', $path)) {
            http_response_code(404);
            return;
        }
        session_save_path(__DIR__ . '/sessions');
        return false;
        """;

    private readonly string stateRoot = Path.GetFullPath(Path.Combine(dataDirectory, StateDirectoryName));
    private readonly SemaphoreSlim operations = new(1, 1);
    private ManagedProcess? php;
    private Uri? activeAddress;
    private int activeDatabasePort;
    private string? activeState;

    public bool IsRunning => php?.IsRunning == true;
    public Uri? Address => IsRunning ? Volatile.Read(ref activeAddress) : null;

    public async Task<Uri> StartAsync(string phpDirectory, string phpMyAdminDirectory, int databasePort,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(databasePort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(databasePort, 65535);
        await operations.WaitAsync(cancellationToken);
        try
        {
            if (IsRunning && activeDatabasePort == databasePort && activeAddress is not null)
                return activeAddress;

            await StopProcessAsync();
            string documentRoot = Path.GetFullPath(phpMyAdminDirectory);
            if (!File.Exists(Path.Combine(documentRoot, "index.php")) ||
                !File.Exists(Path.Combine(documentRoot, "vendor", "autoload.php")))
            {
                throw new InvalidOperationException("phpMyAdmin files are missing. Install the server components and try again.");
            }

            string executable = LocalServices.FindExecutable(phpDirectory, "php.exe");
            if (!File.Exists(Path.Combine(phpDirectory, "ext", "php_sodium.dll")))
                throw new InvalidOperationException("The bundled PHP Sodium extension is missing. Reinstall the PHP components and try again.");

            await InstallConfigLoaderAsync(documentRoot, cancellationToken);
            Uri address = FindAddress();
            string sessionState = Path.Combine(stateRoot, Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(sessionState, "sessions"));
                string temp = Directory.CreateDirectory(Path.Combine(sessionState, "temp")).FullName;
                string router = Path.Combine(sessionState, "router.php");
                string configuration = Path.Combine(sessionState, "settings.php");
                await File.WriteAllTextAsync(router, Router, cancellationToken);
                await File.WriteAllTextAsync(configuration, BuildConfiguration(databasePort, address), cancellationToken);

                var startInfo = LocalServices.CreateStartInfo(executable, documentRoot,
                    [.. LocalServices.PhpOptions(phpDirectory), "-d", "extension=sodium",
                        "-d", "session.use_strict_mode=1", "-d", "session.cookie_httponly=1", "-d", "session.cookie_samesite=Strict",
                        "-S", address.Authority, "-t", documentRoot, router]);
                startInfo.Environment.Remove("PHP_CLI_SERVER_WORKERS");
                startInfo.Environment[ConfigVariable] = configuration;
                startInfo.Environment[HostVariable] = address.Authority;
                startInfo.Environment["TMP"] = temp;
                startInfo.Environment["TEMP"] = temp;

                // phpMyAdmin requests can contain SQL and session tokens. Keep HTTP access messages out of Activity.
                var process = ManagedProcess.Start(startInfo);
                try
                {
                    await WaitForLoginAsync(process, address, cancellationToken);
                    activeAddress = address;
                    activeDatabasePort = databasePort;
                    activeState = sessionState;
                    php = process;
                    log($"phpMyAdmin is listening at {address}");
                    return address;
                }
                catch
                {
                    process.Dispose();
                    throw;
                }
            }
            catch
            {
                RemoveSessionState(sessionState);
                throw;
            }
        }
        finally
        {
            operations.Release();
        }
    }

    public async Task StopAsync()
    {
        await operations.WaitAsync();
        try
        {
            await StopProcessAsync();
        }
        finally
        {
            operations.Release();
        }
    }

    private async Task StopProcessAsync()
    {
        if (php is not { } process)
            return;

        php = null;
        activeAddress = null;
        activeDatabasePort = 0;
        string? state = activeState;
        activeState = null;
        try
        {
            using (process)
                await process.TerminateAsync();
        }
        finally
        {
            if (state is not null)
                RemoveSessionState(state);
        }
        log("phpMyAdmin stopped.");
    }

    private static async Task InstallConfigLoaderAsync(string documentRoot, CancellationToken cancellationToken)
    {
        string destination = Path.Combine(documentRoot, "config.inc.php");
        if (File.Exists(destination))
        {
            if (await File.ReadAllTextAsync(destination, cancellationToken) != ConfigLoader)
                throw new InvalidOperationException("phpMyAdmin has a custom config.inc.php. Move it out of the managed component folder before starting phpMyAdmin.");
            return;
        }

        string temporary = Path.Combine(documentRoot, $".cloudcore-config-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllTextAsync(temporary, ConfigLoader, cancellationToken);
            File.Move(temporary, destination);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string BuildConfiguration(int databasePort, Uri address)
    {
        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return $$"""
            <?php
            $cfg['blowfish_secret'] = sodium_hex2bin('{{key}}');
            $cfg['PmaAbsoluteUri'] = '{{address.AbsoluteUri}}';
            $cfg['AllowArbitraryServer'] = false;
            $cfg['CookieSameSite'] = 'Strict';
            $cfg['LoginCookieRecall'] = false;
            $cfg['VersionCheck'] = false;
            $cfg['TempDir'] = __DIR__ . '/temp';
            $cfg['Servers'][1]['auth_type'] = 'cookie';
            $cfg['Servers'][1]['host'] = '127.0.0.1';
            $cfg['Servers'][1]['port'] = {{LocalServices.FormatPort(databasePort)}};
            $cfg['Servers'][1]['AllowNoPassword'] = false;
            """;
    }

    private static Uri FindAddress()
    {
        using var listener = new TcpListener(IPAddress.Parse(AdminHost), 0) { ExclusiveAddressUse = true };
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return new Uri($"http://{AdminHost}:{LocalServices.FormatPort(port)}/");
    }

    private static async Task WaitForLoginAsync(ManagedProcess process, Uri address, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(15) && process.IsRunning)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await client.GetAsync(address, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    string page = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (page.Contains("name=\"pma_password\"", StringComparison.Ordinal) && process.IsRunning)
                        return;
                }
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            await Task.Delay(200, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw LocalServices.LaunchError("phpMyAdmin did not display its login page.", process);
    }

    private void RemoveSessionState(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log($"Could not remove the phpMyAdmin session files at {directory}.");
        }
    }
}
