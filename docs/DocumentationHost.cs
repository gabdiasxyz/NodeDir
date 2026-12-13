using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NodeDir.Desktop;

// A single-request HTTP/1 server for bundled docs. Loopback TCP with port 0 needs neither an
// HTTP.sys URL reservation nor a separate web runtime. There is no request-to-filesystem mapping.
internal sealed class DocumentationHost : IDisposable
{
    private const int MaximumHeaderBytes = 8192;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _workers;
    private readonly string _authority;
    private readonly DocumentationCatalog _catalog;
    private int _disposed;
    private IReadOnlyDictionary<string, Asset> _routes = null!;

    internal Uri Address { get; }
    internal sealed record Asset(string ContentType, Func<Stream> Open, string? DownloadName = null)
    {
        internal Asset(string contentType, byte[] bytes, string? downloadName = null)
            : this(contentType, () => new MemoryStream(bytes, writable: false), downloadName) { }
    }

    internal DocumentationHost(DocumentationCatalog catalog, DocumentationTheme theme)
    {
        _catalog = catalog;
        UpdateTheme(theme);
        _listener.ExclusiveAddressUse = true;
        _listener.Start(16);
        _authority = $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        Address = new($"http://{_authority}/");
        _workers = Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Listen(_stop.Token))));
    }

    internal void UpdateTheme(DocumentationTheme theme)
    {
        var routes = new Dictionary<string, Asset>(EmbeddedSite.Value, StringComparer.Ordinal)
        {
            ["/theme.css"] = new("text/css; charset=utf-8", theme.Css)
        };
        _catalog.AddRoutes(routes, theme);
        Volatile.Write(ref _routes, routes);
    }

    private async Task Listen(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(stop).ConfigureAwait(false); }
            catch (Exception error) when (stop.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            catch (SocketException) { return; }

            using (client)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try { await Serve(client.GetStream(), timeout.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
            }
        }
    }

    private async Task Serve(NetworkStream stream, CancellationToken stop)
    {
        var request = await ReadHeader(stream, stop).ConfigureAwait(false);
        if (request is null) return;
        var lines = request.Split("\r\n", StringSplitOptions.None);
        var parts = lines[0].Split(' ');
        var method = parts[0];
        var head = method == "HEAD";
        var hosts = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        var status = "200 OK";
        Asset? asset = null;
        if (parts.Length != 3 || parts[2] is not ("HTTP/1.1" or "HTTP/1.0") ||
            hosts.Length != 1 || hosts[0][5..].Trim() != _authority || !parts[1].StartsWith('/') || parts[1].StartsWith("//", StringComparison.Ordinal))
            status = "400 Bad Request";
        else if (method is not ("GET" or "HEAD"))
            status = "405 Method Not Allowed";
        else if (!Volatile.Read(ref _routes).TryGetValue(parts[1].Split('?', 2)[0], out asset))
            status = "404 Not Found";

        using var body = asset?.Open();
        var headers = $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {body?.Length ?? 0}\r\n" +
            "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n" +
            "Cross-Origin-Resource-Policy: same-origin\r\n" +
            "Content-Security-Policy: default-src 'self'; script-src 'self'; style-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n";
        if (asset is not null)
            headers += $"Content-Type: {asset.ContentType}\r\n";
        if (asset?.DownloadName is { } download)
            headers += $"Content-Disposition: attachment; filename=\"{download}\"\r\n";
        if (status == "405 Method Not Allowed")
            headers += "Allow: GET, HEAD\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers + "\r\n"), stop).ConfigureAwait(false);
        if (!head && body is not null)
            await body.CopyToAsync(stream, stop).ConfigureAwait(false);
    }

    private static async Task<string?> ReadHeader(NetworkStream stream, CancellationToken stop)
    {
        var buffer = new byte[MaximumHeaderBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), stop).ConfigureAwait(false);
            if (read == 0) return null;
            var start = Math.Max(length - 3, 0);
            length += read;
            var end = buffer.AsSpan(start, length - start).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Encoding.ASCII.GetString(buffer, 0, start + end);
        }
        return null;
    }

    private static readonly Lazy<Dictionary<string, Asset>> EmbeddedSite = new(LoadSite);

    private static Dictionary<string, Asset> LoadSite()
    {
        const string prefix = "NodeDir.Documentation.Site/";
        var assembly = typeof(DocumentationHost).Assembly;
        var routes = new Dictionary<string, Asset>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var route = "/" + name[prefix.Length..].Replace('\\', '/');
            var mime = route switch
            {
                "/index.html" => "text/html; charset=utf-8",
                "/nodedir.ico" => "image/x-icon",
                "/styles.css" => "text/css; charset=utf-8",
                "/app.js" => "text/javascript; charset=utf-8",
                "/manual.json" or "/nodes-guide.json" => "application/json; charset=utf-8",
                _ when route.StartsWith("/motion/", StringComparison.Ordinal) && route.EndsWith(".gif", StringComparison.Ordinal) => "image/gif",
                _ => null
            };
            if (mime is null) continue;
            var asset = new Asset(mime, () => assembly.GetManifestResourceStream(name)!);
            routes.Add(route, asset);
            if (mime == "image/gif")
            {
                // Windows filenames cannot contain a colon. A template GIF may use an underscore
                // or hyphen on disk, with the canonical palette ID in the URL.
                const string motion = "/motion/template";
                if (route.StartsWith(motion + "_", StringComparison.Ordinal) ||
                    route.StartsWith(motion + "-", StringComparison.Ordinal))
                    routes.TryAdd(motion + "%3A" + route[(motion.Length + 1)..], asset);
            }
        }
        if (routes.TryGetValue("/index.html", out var index)) routes.Add("/", index);
        return routes;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _listener.Stop();
        _ = _workers.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}
