using System.ComponentModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using static CloudCoreLocalServer.Services.LocalServices;

namespace CloudCoreLocalServer.Services;

public sealed class MySqlService(string dataDirectory, Action<string> log)
{
    private const string Loopback = "127.0.0.1";
    private const string PasswordFile = "root-password.txt";
    private readonly string databaseDirectory = Path.GetFullPath(Path.Combine(dataDirectory, "mysql-database"));
    private readonly string setupDirectory = Path.GetFullPath(Path.Combine(dataDirectory, "mysql-setup"));
    private readonly SemaphoreSlim operations = new(1, 1);
    private ManagedProcess? database;
    private ProcessStartInfo? shutdownCommand;

    public bool IsRunning => database?.IsRunning == true;
    public string? Password { get; private set; }

    public async Task StartAsync(string mysqlDirectory, int port, CancellationToken cancellationToken = default)
    {
        await operations.WaitAsync(cancellationToken);
        try
        {
            if (IsRunning)
                return;

            database?.Dispose();
            database = null;
            shutdownCommand = null;
            Password = null;
            VerifyPortAvailable(port, "MySQL");

            string root = Path.GetFullPath(mysqlDirectory);
            string bin = Path.Combine(root, "bin");
            string server = FindExecutable(bin, "mysqld.exe");
            string admin = FindExecutable(bin, "mysqladmin.exe");
            string password = await LoadOrInitializeAsync(root, server, admin, cancellationToken);

            string[] transport = TcpOptions(port);
            var start = ServerCommand(server, root, databaseDirectory,
                [$"--bind-address={Loopback}", $"--port={FormatPort(port)}", "--shared-memory=OFF"]);
            var process = ManagedProcess.Start(start, LogOutput, password);
            try
            {
                var status = AdminCommand(admin, transport, password, "status");
                await WaitForReadyAsync(process, status, password, $"MySQL did not start on port {FormatPort(port)}.", cancellationToken);
                shutdownCommand = AdminCommand(admin, transport, password, "shutdown");
                Password = password;
                database = process;
                log($"MySQL is listening at {Loopback}:{FormatPort(port)}.");
            }
            catch
            {
                using (process)
                    await StopProcessAsync(process, AdminCommand(admin, transport, password, "shutdown"), password);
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
            if (database is not { } process)
                return;

            database = null;
            using (process)
            {
                await StopProcessAsync(process, shutdownCommand!, Password!);
            }
            shutdownCommand = null;
            log("MySQL stopped.");
        }
        finally
        {
            operations.Release();
        }
    }

    public static ProcessStartInfo CreateConsole(string mysqlDirectory, int port)
    {
        string bin = Path.Combine(Path.GetFullPath(mysqlDirectory), "bin");
        string executable = FindExecutable(bin, "mysql.exe");
        var command = CreateStartInfo(executable, bin,
            ["--no-defaults", "--no-login-paths", .. TcpOptions(port), "--user=root", "--password"]);
        command.Environment.Remove("MYSQL_PWD");
        return command;
    }

    private async Task<string> LoadOrInitializeAsync(string root, string server, string admin, CancellationToken cancellationToken)
    {
        if (Directory.Exists(databaseDirectory))
        {
            string path = Path.Combine(databaseDirectory, PasswordFile);
            string existing;
            try
            {
                existing = (await File.ReadAllTextAsync(path, cancellationToken)).Trim();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"MySQL could not read its saved password file. Restore access or recover the file from a backup: {path}", error);
            }
            if (existing.Length != 48 || existing.Any(character => !Uri.IsHexDigit(character)))
                throw new InvalidOperationException($"MySQL's saved password file is invalid. Restore it from a backup: {path}");

            return existing;
        }

        string id = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(setupDirectory, id);
        string initFile = Path.Combine(stage, "set-password.sql");
        string stageData = Path.Combine(stage, "data");
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        Directory.CreateDirectory(stage);
        try
        {
            log("Initializing MySQL data. This is required on the first start.");
            await InitializeDataAsync(root, server, stageData, cancellationToken);

            // Set the permanent credential before the data is eligible for a TCP listener.
            // The temporary SQL file stays outside the live data and every supported web root.
            await File.WriteAllTextAsync(initFile, $"ALTER USER 'root'@'localhost' IDENTIFIED BY '{password}';\r\n", cancellationToken);
            string memoryName = $"CloudCoreMySql{id}";
            var bootstrap = ServerCommand(server, root, stageData,
                ["--skip-networking", "--shared-memory=ON", $"--shared-memory-base-name={memoryName}", $"--init-file={initFile}"]);
            string[] memory = ["--protocol=MEMORY", $"--shared-memory-base-name={memoryName}"];
            using (var process = ManagedProcess.Start(bootstrap, LogOutput, password))
            {
                try
                {
                    var status = AdminCommand(admin, memory, password, "status");
                    await WaitForReadyAsync(process, status, password, "MySQL could not finish setting its initial password.", cancellationToken);
                    var shutdown = AdminCommand(admin, memory, password, "shutdown");
                    if (!await StopProcessAsync(process, shutdown, password))
                        throw new InvalidOperationException("MySQL could not shut down after initial setup. Start MySQL again to retry.");
                }
                finally
                {
                    if (process.IsRunning)
                        await TerminateAsync(process);
                }
            }

            File.Delete(initFile);
            await File.WriteAllTextAsync(Path.Combine(stageData, PasswordFile), password, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(stageData, databaseDirectory);
            return password;
        }
        finally
        {
            CleanupStage(stage, initFile);
        }
    }

    private async Task InitializeDataAsync(string root, string server, string directory, CancellationToken cancellationToken)
    {
        var command = CreateStartInfo(server, root,
            ["--no-defaults", "--initialize", "--console", $"--basedir={root}", $"--datadir={directory}"]);
        var diagnostics = new ConcurrentQueue<string>();
        using var process = ManagedProcess.Start(command, line =>
        {
            // MySQL reports its generated, expiring password in its initialization diagnostics.
            if (line.Contains("MY-010454", StringComparison.Ordinal) || line.Contains("temporary password", StringComparison.OrdinalIgnoreCase))
                return;

            diagnostics.Enqueue(line);
            while (diagnostics.Count > 8)
                diagnostics.TryDequeue(out _);
            LogOutput(line);
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            await TerminateAsync(process);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("MySQL did not finish initializing within two minutes.");
        }

        if (process.ExitCode != 0 || !File.Exists(Path.Combine(directory, "mysql.ibd")))
        {
            string failure = "MySQL could not initialize its data directory.";
            if (process.ExitCode == unchecked((int)0xC0000135))
                throw new InvalidOperationException(failure + " A required DLL could not be loaded. Run Setup again to repair the Microsoft Visual C++ Runtime.");
            throw new InvalidOperationException($"{failure}{Environment.NewLine}{string.Join(Environment.NewLine, diagnostics)}");
        }
    }

    private async Task<bool> StopProcessAsync(ManagedProcess process, ProcessStartInfo shutdown, string password)
    {
        if (!process.IsRunning)
            return process.ExitCode == 0;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            using var client = ManagedProcess.Start(shutdown, secret: password);
            await client.WaitForExitAsync(timeout.Token);
            if (client.ExitCode == 0)
            {
                await process.WaitForExitAsync(timeout.Token);
                if (process.ExitCode == 0)
                    return true;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or Win32Exception) { }

        log("MySQL did not complete a graceful shutdown. Closing its process.");
        await TerminateAsync(process);
        return false;
    }

    private async Task TerminateAsync(ManagedProcess process)
    {
        try { await process.TerminateAsync(); }
        catch (OperationCanceledException) { log("MySQL did not close promptly."); }
    }

    private static async Task WaitForReadyAsync(ManagedProcess process, ProcessStartInfo status, string password,
        string failure, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(35))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.IsRunning)
            {
                await process.WaitForExitAsync(cancellationToken);
                break;
            }

            using var client = ManagedProcess.Start(status, secret: password);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await client.WaitForExitAsync(timeout.Token);
                if (client.ExitCode == 0 && process.IsRunning)
                    return;
                if (client.RecentOutput.Contains("Access denied for user", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{failure} MySQL refused the application's root password.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }

            await Task.Delay(250, cancellationToken);
        }

        throw LaunchError(failure, process);
    }

    private void CleanupStage(string stage, string initFile)
    {
        try
        {
            File.Delete(initFile);
            if (Directory.Exists(stage))
                Directory.Delete(stage, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log($"Could not remove incomplete MySQL setup files from {stage}.");
        }
    }

    private void LogOutput(string line) => log($"[MySQL] {line}");

    private static ProcessStartInfo ServerCommand(string executable, string root, string directory, string[] options) =>
        CreateStartInfo(executable, root,
            ["--no-defaults", "--console", $"--basedir={root}", $"--datadir={directory}", "--mysqlx=OFF",
                "--named-pipe=OFF", "--no-monitor", "--persisted-globals-load=OFF", "--local-infile=OFF", "--skip-log-bin", .. options]);

    private static string[] TcpOptions(int port) =>
        ["--protocol=TCP", $"--host={Loopback}", $"--port={FormatPort(port)}"];

    private static ProcessStartInfo AdminCommand(string executable, string[] transport, string password, string operation)
    {
        var command = CreateStartInfo(executable, Path.GetDirectoryName(executable)!,
            ["--no-defaults", "--no-login-paths", .. transport, "--user=root", "--connect-timeout=2", operation]);
        command.Environment["MYSQL_PWD"] = password;
        return command;
    }
}
