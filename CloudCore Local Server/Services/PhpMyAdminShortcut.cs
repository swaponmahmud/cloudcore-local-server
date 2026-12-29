using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CloudCoreLocalServer.Services;

public sealed class PhpMyAdminShortcut(Func<Uri?> activePhpMyAdminAddress, Action<string> log) : IAsyncDisposable
{
    private const string ShortcutPath = "/phpmyadmin";
    private const int StandardHttpPort = 80;
    private readonly object gate = new();
    private RedirectListener? gateway;
    private RedirectListener? port80;
    private Task port80Stop = Task.CompletedTask;
    private Task? disposal;

    public Uri StartGateway()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            gateway ??= new RedirectListener(0, activePhpMyAdminAddress, log);
            return gateway.Address;
        }
    }

    public bool TryStartPort80()
    {
        lock (gate)
        {
            if (port80 is not null)
                return true;
            if (disposal is not null || !port80Stop.IsCompleted)
                return false;

            try
            {
                port80 = new RedirectListener(StandardHttpPort, activePhpMyAdminAddress, log);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }
    }

    public Task StopPort80Async()
    {
        lock (gate)
        {
            if (port80 is not null)
            {
                port80Stop = port80.StopAsync();
                port80 = null;
            }
            return port80Stop;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            disposal ??= Task.WhenAll(StopPort80Async(), gateway?.StopAsync() ?? Task.CompletedTask);
            return new ValueTask(disposal);
        }
    }

    private sealed class RedirectListener
    {
        private const int MaximumHeaderBytes = 8192;
        private const int ConcurrentRequests = 8;
        private readonly TcpListener listener;
        private readonly CancellationTokenSource shutdown = new();
        private readonly Task[] workers;
        private readonly Func<Uri?> activeAddress;
        private readonly Action<string> log;
        private readonly string portSuffix;
        private readonly bool standardHttpPort;

        internal RedirectListener(int requestedPort, Func<Uri?> activeAddress, Action<string> log)
        {
            listener = new TcpListener(IPAddress.Loopback, requestedPort);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start(ConcurrentRequests);
            }
            catch
            {
                listener.Stop();
                shutdown.Dispose();
                throw;
            }

            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            portSuffix = ":" + port.ToString(CultureInfo.InvariantCulture);
            standardHttpPort = port == StandardHttpPort;
            Address = new Uri($"http://127.0.0.1{portSuffix}{ShortcutPath}");
            this.activeAddress = activeAddress;
            this.log = log;
            workers = Enumerable.Range(0, ConcurrentRequests).Select(_ => ServeAsync(shutdown.Token)).ToArray();
        }

        internal Uri Address { get; }

        internal async Task StopAsync()
        {
            shutdown.Cancel();
            listener.Stop();
            try { await Task.WhenAll(workers).ConfigureAwait(false); }
            finally { shutdown.Dispose(); }
        }

        private async Task ServeAsync(CancellationToken stopping)
        {
            while (!stopping.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stopping).ConfigureAwait(false);
                }
                catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    if (!stopping.IsCancellationRequested)
                        log($"The phpMyAdmin shortcut could not accept a local connection on {Address.Authority}.");
                    return;
                }

                using (client)
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    try
                    {
                        NetworkStream stream = client.GetStream();
                        await RespondAsync(stream, timeout.Token).ConfigureAwait(false);
                        // Finish the TCP exchange before releasing a socket on the exclusive port.
                        client.Client.Shutdown(SocketShutdown.Send);
                        byte[] discard = new byte[256];
                        while (await stream.ReadAsync(discard, timeout.Token).ConfigureAwait(false) != 0) { }
                    }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                    {
                        // A peer that never finishes cannot hold the port while the project starts.
                        try { client.LingerState = new LingerOption(true, 0); }
                        catch (SocketException) { }
                    }
                    catch (Exception error) when (error is IOException or SocketException) { }
                }
            }
        }

        private async Task RespondAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            string? request = await ReadHeaderAsync(stream, cancellationToken).ConfigureAwait(false);
            if (request is null)
                return;

            string[] lines = request.Split("\r\n");
            string[] requestLine = lines[0].Split(' ');
            bool head = requestLine[0] == "HEAD";
            if (requestLine.Length != 3 || requestLine[2] is not ("HTTP/1.0" or "HTTP/1.1") || !HasLocalHost(lines))
            {
                await SendAsync(stream, "400 Bad Request", "Use the local phpMyAdmin address.\n", head, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (requestLine[1] is not (ShortcutPath or "/phpmyadmin/"))
            {
                await SendAsync(stream, "404 Not Found", "Not found.\n", head, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!head && requestLine[0] != "GET")
            {
                await SendAsync(stream, "405 Method Not Allowed", "Use GET or HEAD.\n", false, cancellationToken,
                    "Allow: GET, HEAD\r\n").ConfigureAwait(false);
                return;
            }

            Uri? destination = activeAddress();
            if (destination?.IsAbsoluteUri == true && destination.Scheme == Uri.UriSchemeHttp &&
                destination.Host is ("localhost" or "127.0.0.1" or "127.0.0.2") && destination.UserInfo.Length == 0)
            {
                await SendAsync(stream, "302 Found", "Opening phpMyAdmin.\n", head, cancellationToken,
                    $"Location: {destination.AbsoluteUri}\r\n").ConfigureAwait(false);
                return;
            }

            await SendAsync(stream, "503 Service Unavailable",
                "Start a database and select phpMyAdmin in CloudCore Local Server, then reload this page.\n",
                head, cancellationToken).ConfigureAwait(false);
        }

        private bool HasLocalHost(string[] lines)
        {
            string? host = null;
            for (int index = 1; index < lines.Length; index++)
            {
                string line = lines[index];
                int separator = line.IndexOf(':');
                if (separator < 1 || line[0] is ' ' or '\t' || line[separator - 1] is ' ' or '\t')
                    return false;
                if (!line.AsSpan(0, separator).Equals("Host", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (host is not null)
                    return false;
                host = line[(separator + 1)..].Trim(' ', '\t');
            }

            return string.Equals(host, "localhost" + portSuffix, StringComparison.OrdinalIgnoreCase) ||
                host == "127.0.0.1" + portSuffix ||
                (standardHttpPort && (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1"));
        }

        private static async Task<string?> ReadHeaderAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[MaximumHeaderBytes];
            int length = 0;
            while (length < buffer.Length)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (count == 0)
                    return null;

                int start = Math.Max(0, length - 3);
                length += count;
                int end = buffer.AsSpan(start, length - start).IndexOf("\r\n\r\n"u8);
                if (end >= 0)
                    return Encoding.ASCII.GetString(buffer, 0, start + end);
            }
            return null;
        }

        private static async Task SendAsync(NetworkStream stream, string status, string message, bool head,
            CancellationToken cancellationToken, string extraHeader = "")
        {
            byte[] body = Encoding.UTF8.GetBytes(message);
            byte[] headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{extraHeader}Cache-Control: no-store\r\n" +
                $"Content-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n" +
                "X-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, cancellationToken).ConfigureAwait(false);
            if (!head)
                await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }
    }
}
