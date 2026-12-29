using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace CloudCoreLocalServer.Components;

public sealed class ServerComponents(string dataDirectory)
{
    public const string PhpVersion = "8.4.28";
    public const string MariaDbVersion = "11.4.14";
    public const string ApacheVersion = "2.4.71";
    public const string NginxVersion = "1.30.8";
    public const string MySqlVersion = "8.4.13.1";
    public const string PhpMyAdminVersion = "5.2.3";

    private const string InstallReceipt = ".archive-sha256";
    private static readonly string BundledArchiveDirectory = Path.Combine(AppContext.BaseDirectory, "component-archives");
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(30)
    });

    // The archives and hashes are published by their respective projects.
    // https://www.php.net/downloads.php?os=windows&osvariant=windows-downloads&version=8.4
    // https://archive.mariadb.org/mariadb-11.4.14/winx64-packages/sha256sums.txt
    private static readonly Component Php = new(
        $"PHP {PhpVersion}",
        $"php-{PhpVersion}",
        "",
        new Uri($"https://downloads.php.net/~windows/releases/archives/php-{PhpVersion}-nts-Win32-vs17-x64.zip"),
        "c1f9280588b7b6ad7b518969022f0b0175f106fab9d0639ad0e4ce7cd47ac1ed",
        35_384_096,
        ["php.exe", "php-cgi.exe", "php8.dll", "php.ini-development", "license.txt", "ext/php_mysqli.dll", "ext/php_pdo_mysql.dll"]);

    private static readonly Component MariaDb = new(
        $"MariaDB {MariaDbVersion}",
        $"mariadb-{MariaDbVersion}",
        $"mariadb-{MariaDbVersion}-winx64",
        new Uri($"https://archive.mariadb.org/mariadb-{MariaDbVersion}/winx64-packages/mariadb-{MariaDbVersion}-winx64.zip"),
        "9d9b410eb7b65f6616f29d933d76ee90cf7af4ba179a2d437e0f09f5bf6650df",
        97_165_882,
        ["bin/mariadbd.exe", "bin/mariadb.exe", "bin/mariadb-admin.exe", "bin/mariadb-install-db.exe", "COPYING"]);

    // Matches the official Apache Lounge .zip.txt SHA-256.
    private static readonly Component Apache = new(
        $"Apache {ApacheVersion}",
        $"apache-{ApacheVersion}",
        "Apache24",
        new Uri($"https://www.apachelounge.com/download/VS18/binaries/httpd-{ApacheVersion}-261112-Win64-VS18.zip"),
        "44961a929dff16b767b3adbcea55760a942a00239b2891dc55806be34029e1fc",
        14_518_924,
        ["bin/httpd.exe", "modules/mod_proxy.so", "modules/mod_proxy_fcgi.so", "modules/mod_rewrite.so", "LICENSE.txt", "NOTICE.txt"]);

    // SHA-256 calculated after verifying the detached signature with nginx.org/keys/pluknet.key.
    // Release signing key fingerprint D6786CE303D9A9022998DC6CC8464D549AF75C0A.
    private static readonly Component Nginx = new(
        $"Nginx {NginxVersion}",
        $"nginx-{NginxVersion}",
        $"nginx-{NginxVersion}",
        new Uri($"https://nginx.org/download/nginx-{NginxVersion}.zip"),
        "ccd0c03ff665d4534e6595e455624ededc9eeb11a81a6a128920fcc928be1151",
        2_775_867,
        ["nginx.exe", "conf/mime.types", "conf/fastcgi_params", "docs/LICENSE"]);

    // SHA-256 calculated after verifying the published MD5 and detached Oracle release signature.
    // repo.mysql.com/RPM-GPG-KEY-mysql-2025 fingerprint BCA43417C3B485DD128EC6D4B7B3B788A8D3785C.
    private static readonly Component MySql = new(
        $"MySQL {MySqlVersion}",
        $"mysql-{MySqlVersion}",
        $"mysql-{MySqlVersion}-winx64",
        new Uri($"https://cdn.mysql.com/Downloads/MySQL-8.4/mysql-{MySqlVersion}-winx64.zip"),
        "b96b13299bd0e74deaf543ae77d7aea5dac57bfae24ae30902d8899912a43382",
        281_355_352,
        ["bin/mysqld.exe", "bin/mysql.exe", "bin/mysqladmin.exe", "LICENSE"]);

    // The official release page publishes the detached SHA-256 file.
    // https://www.phpmyadmin.net/files/5.2.3/
    private static readonly Component PhpMyAdmin = new(
        $"phpMyAdmin {PhpMyAdminVersion}",
        $"phpmyadmin-{PhpMyAdminVersion}",
        $"phpMyAdmin-{PhpMyAdminVersion}-all-languages",
        new Uri($"https://files.phpmyadmin.net/phpMyAdmin/{PhpMyAdminVersion}/phpMyAdmin-{PhpMyAdminVersion}-all-languages.zip"),
        "2d2e13c735366d318425c78e4ee2cc8fc648d77faba3ddea2cd516e43885733f",
        16_431_330,
        ["index.php", "config.sample.inc.php", "vendor/autoload.php", "locale/bn/LC_MESSAGES/phpmyadmin.mo", "LICENSE"]);

    private static readonly Component[] Catalog = [Php, MariaDb, Apache, Nginx, MySql, PhpMyAdmin];
    internal static IReadOnlyList<(string FileName, string Sha256, long Length)> ArchiveManifest { get; } =
        Array.AsReadOnly(Catalog.Select(component => (component.ArchiveFileName, component.Sha256, component.ArchiveSize)).ToArray());

    private readonly string componentsDirectory = Path.GetFullPath(Path.Combine(dataDirectory, "components"));

    public string PhpDirectory => GetInstallDirectory(Php);
    public string MariaDbDirectory => GetInstallDirectory(MariaDb);
    public string ApacheDirectory => GetInstallDirectory(Apache);
    public string NginxDirectory => GetInstallDirectory(Nginx);
    public string MySqlDirectory => GetInstallDirectory(MySql);
    public string PhpMyAdminDirectory => GetInstallDirectory(PhpMyAdmin);
    public bool IsPhpReady => IsInstalled(Php, PhpDirectory);
    public bool IsMariaDbReady => IsInstalled(MariaDb, MariaDbDirectory);
    public bool IsApacheReady => IsInstalled(Apache, ApacheDirectory);
    public bool IsNginxReady => IsInstalled(Nginx, NginxDirectory);
    public bool IsMySqlReady => IsInstalled(MySql, MySqlDirectory);
    public bool IsPhpMyAdminReady => IsInstalled(PhpMyAdmin, PhpMyAdminDirectory);
    public bool IsReady => Catalog.All(component => IsInstalled(component, GetInstallDirectory(component)));
    public bool HasBundledArchives => Catalog.All(component => File.Exists(GetBundledArchivePath(component)));

    public Task InstallAsync(IProgress<string>? progress, CancellationToken cancellationToken = default) =>
        InstallComponentsAsync(Catalog, "All server components are ready.", progress, cancellationToken);

    public Task InstallForPhpMyAdminAsync(
        bool useMySql,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default) =>
        InstallComponentsAsync([Php, useMySql ? MySql : MariaDb, PhpMyAdmin],
            "phpMyAdmin and its required components are ready.", progress, cancellationToken);

    private async Task InstallComponentsAsync(
        IReadOnlyList<Component> components,
        string completedMessage,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(componentsDirectory);
        await using FileStream installLock = await AcquireInstallLockAsync(progress, cancellationToken).ConfigureAwait(false);

        foreach (Component component in components)
        {
            await InstallComponentAsync(component, GetInstallDirectory(component), progress, cancellationToken)
                .ConfigureAwait(false);
        }

        progress?.Report(completedMessage);
    }

    private string GetInstallDirectory(Component component) => Path.Combine(componentsDirectory, component.DirectoryName);

    private static string GetBundledArchivePath(Component component) =>
        Path.Combine(BundledArchiveDirectory, component.ArchiveFileName);

    private async Task<FileStream> AcquireInstallLockAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        string lockPath = Path.Combine(componentsDirectory, ".install.lock");
        bool reported = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (WindowsErrorCode(error) is 32 or 33)
            {
                if (!reported)
                {
                    progress?.Report("Waiting for the other component installation to finish…");
                    reported = true;
                }

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task InstallComponentAsync(
        Component component,
        string destination,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsInstalled(component, destination))
        {
            return;
        }

        string stagingDirectory = Path.Combine(componentsDirectory, $".staging-{component.DirectoryName}-{Guid.NewGuid():N}");
        string extractedPath = Path.Combine(stagingDirectory, "extracted");
        bool preserveStaging = false;
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            await ExtractArchiveAsync(component, stagingDirectory, extractedPath, progress, cancellationToken)
                .ConfigureAwait(false);

            string payload = Path.Combine(extractedPath, component.ArchiveDirectory);
            if (!HasExpectedFiles(component, payload))
            {
                throw new InvalidDataException($"The verified {component.DisplayName} archive lacks its required files.");
            }

            await File.WriteAllTextAsync(Path.Combine(payload, InstallReceipt), component.Sha256, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // Keep the previous directory until the replacement has been moved into place.
            string previous = Path.Combine(stagingDirectory, "previous");
            bool destinationExists = Directory.Exists(destination);
            if (destinationExists)
            {
                await MoveDirectoryAsync(destination, previous).ConfigureAwait(false);
            }

            try
            {
                await MoveDirectoryAsync(payload, destination).ConfigureAwait(false);
            }
            catch (Exception error) when (destinationExists && (error is IOException or UnauthorizedAccessException))
            {
                try
                {
                    await MoveDirectoryAsync(previous, destination).ConfigureAwait(false);
                }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
                {
                    preserveStaging = true;
                    throw new IOException($"Could not restore {component.DisplayName}. Its previous files are at {previous}.",
                        new AggregateException(error, restoreError));
                }

                throw;
            }

            progress?.Report($"{component.DisplayName} is ready.");
        }
        finally
        {
            if (!preserveStaging)
            {
                TryRemoveStaging(stagingDirectory);
            }
        }
    }

    private static async Task ExtractArchiveAsync(
        Component component,
        string stagingDirectory,
        string extractedPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        string archivePath = GetBundledArchivePath(component);
        bool bundled = File.Exists(archivePath);
        if (!bundled)
        {
            archivePath = Path.Combine(stagingDirectory, "download.zip");
            await DownloadArchiveAsync(component, archivePath, progress, cancellationToken).ConfigureAwait(false);
        }

        await using var archive = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131_072,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (bundled)
        {
            progress?.Report($"Verifying the bundled {component.DisplayName} archive…");
            if (archive.Length != component.ArchiveSize ||
                !HashMatches(component, await SHA256.HashDataAsync(archive, cancellationToken).ConfigureAwait(false)))
            {
                throw new InvalidDataException($"The bundled {component.DisplayName} archive failed verification. Reinstall the app using a verified Setup.exe.");
            }

            archive.Position = 0;
        }

        progress?.Report($"Extracting {component.DisplayName}…");
        await ZipFile.ExtractToDirectoryAsync(archive, extractedPath, cancellationToken).ConfigureAwait(false);
    }

    private static async Task DownloadArchiveAsync(
        Component component,
        string archivePath,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report($"Downloading {component.DisplayName}…");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        CancellationToken downloadToken = timeout.Token;

        try
        {
            using HttpResponseMessage response = await Client.GetAsync(
                component.Url, HttpCompletionOption.ResponseHeadersRead, downloadToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long contentLength && contentLength != component.ArchiveSize)
            {
                throw new InvalidDataException($"{component.DisplayName} download size did not match the published archive. Try downloading again.");
            }

            await using Stream remote = await response.Content.ReadAsStreamAsync(downloadToken).ConfigureAwait(false);
            await using var local = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131_072, useAsync: true);
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[131_072];
            long received = 0;
            int lastReported = 0;

            while (true)
            {
                int bytesRead = await remote.ReadAsync(buffer, downloadToken).ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    break;
                }

                received += bytesRead;
                if (received > component.ArchiveSize)
                {
                    throw new InvalidDataException($"{component.DisplayName} download exceeded the published archive size. Try downloading again.");
                }

                sha256.AppendData(buffer, 0, bytesRead);
                await local.WriteAsync(buffer.AsMemory(0, bytesRead), downloadToken).ConfigureAwait(false);

                int percent = (int)(received * 100 / component.ArchiveSize);
                if (percent >= lastReported + 5 || percent == 100)
                {
                    lastReported = percent;
                    progress?.Report($"Downloading {component.DisplayName} · {percent}%");
                }
            }

            if (received != component.ArchiveSize || !HashMatches(component, sha256.GetHashAndReset()))
            {
                throw new InvalidDataException($"{component.DisplayName} failed its SHA-256 check. Try downloading again.");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The {component.DisplayName} download timed out. Check your connection and try again.");
        }
        catch (Exception error) when (error is HttpRequestException or HttpIOException)
        {
            throw new IOException($"Could not download {component.DisplayName} from {component.Url.Host}. Check your connection and try again.", error);
        }
    }

    private static bool HashMatches(Component component, byte[] hash) =>
        Convert.ToHexString(hash).Equals(component.Sha256, StringComparison.OrdinalIgnoreCase);

    private static bool IsInstalled(Component component, string directory)
    {
        if (!HasExpectedFiles(component, directory))
        {
            return false;
        }

        try
        {
            string receipt = File.ReadAllText(Path.Combine(directory, InstallReceipt));
            return receipt.Equals(component.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasExpectedFiles(Component component, string directory) =>
        component.RequiredFiles.All(relativePath => File.Exists(Path.Combine(directory, relativePath)));

    private static async Task MoveDirectoryAsync(string source, string destination)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception error) when (attempt < 12 && (error is IOException or UnauthorizedAccessException)
                && WindowsErrorCode(error) is 5 or 32 or 33)
            {
                // Windows antivirus can briefly hold files just extracted from an archive.
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }

    private static int WindowsErrorCode(Exception error) => error.HResult & 0xffff;

    private static void TryRemoveStaging(string stagingDirectory)
    {
        try
        {
            Directory.Delete(stagingDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Cleanup can be delayed by another process, such as antivirus.
        }
        catch (UnauthorizedAccessException)
        {
            // Preserve the outcome of the install when temporary cleanup is denied.
        }
    }

    private sealed record Component(
        string DisplayName,
        string DirectoryName,
        string ArchiveDirectory,
        Uri Url,
        string Sha256,
        long ArchiveSize,
        string[] RequiredFiles)
    {
        internal string ArchiveFileName => Path.GetFileName(Url.AbsolutePath);
    }
}
