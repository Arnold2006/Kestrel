using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Kestrel.App;

/// <summary>
/// Serves one decrypted video from memory to the app's own media player.
/// It listens on 127.0.0.1 with a random port and a random path token.
/// No file is written to disk, and nothing uses the Windows temp folder.
/// </summary>
public sealed class LoopbackMediaServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly byte[] _data;
    private readonly string _contentType;
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public Uri Uri { get; }

    public LoopbackMediaServer(byte[] data, string contentType)
    {
        _data = data;
        _contentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Uri = new Uri($"http://127.0.0.1:{port}/{_token}");
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClient(client));
            }
            catch
            {
                return;
            }
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var head = await ReadHeaders(stream).ConfigureAwait(false);
                if (head is null) return;
                var lines = head.Split("\r\n");
                var request = lines[0].Split(' ');
                if (request.Length < 2) return;
                var method = request[0];
                var path = request[1];
                if (path != "/" + _token)
                {
                    await WriteHead(stream, "404 Not Found", "text/plain", 0, null).ConfigureAwait(false);
                    return;
                }

                string? range = null;
                foreach (var line in lines.Skip(1))
                {
                    var idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    if (line[..idx].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase))
                    {
                        range = line[(idx + 1)..].Trim();
                        break;
                    }
                }

                var total = _data.Length;
                long start = 0, end = total - 1;
                var partial = false;
                if (!string.IsNullOrEmpty(range) && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    partial = true;
                    var spec = range["bytes=".Length..].Split(',')[0].Trim();
                    var dash = spec.IndexOf('-');
                    if (dash < 0) { await WriteRangeNotSatisfiable(stream, total).ConfigureAwait(false); return; }
                    var startText = spec[..dash].Trim();
                    var endText = spec[(dash + 1)..].Trim();
                    if (startText.Length == 0)
                    {
                        // Suffix range: last N bytes.
                        if (!long.TryParse(endText, out var suffix) || suffix <= 0)
                        { await WriteRangeNotSatisfiable(stream, total).ConfigureAwait(false); return; }
                        start = Math.Max(0, total - suffix);
                        end = total - 1;
                    }
                    else
                    {
                        if (!long.TryParse(startText, out start) || start < 0)
                        { await WriteRangeNotSatisfiable(stream, total).ConfigureAwait(false); return; }
                        if (endText.Length > 0)
                        {
                            if (!long.TryParse(endText, out end) || end < start)
                            { await WriteRangeNotSatisfiable(stream, total).ConfigureAwait(false); return; }
                            if (end >= total) end = total - 1;
                        }
                        else
                        {
                            end = total - 1;
                        }
                    }
                    if (start >= total || total == 0)
                    { await WriteRangeNotSatisfiable(stream, total).ConfigureAwait(false); return; }
                }

                var count = end - start + 1;
                var status = partial ? "206 Partial Content" : "200 OK";
                var contentRange = partial ? $"bytes {start}-{end}/{total}" : null;
                await WriteHead(stream, status, _contentType, count, contentRange).ConfigureAwait(false);
                if (method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)) return;

                var buffer = new byte[64 * 1024];
                long pos = start;
                while (pos <= end)
                {
                    var take = (int)Math.Min(buffer.Length, end - pos + 1);
                    Buffer.BlockCopy(_data, (int)pos, buffer, 0, take);
                    await stream.WriteAsync(buffer.AsMemory(0, take), _cts.Token).ConfigureAwait(false);
                    pos += take;
                }
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // The player closed the connection or the viewer closed.
            }
        }
    }

    private static async Task<string?> ReadHeaders(Stream stream)
    {
        var buf = new List<byte>();
        var one = new byte[1];
        while (buf.Count < 16384)
        {
            var n = await stream.ReadAsync(one).ConfigureAwait(false);
            if (n == 0) return null;
            buf.Add(one[0]);
            var c = buf.Count;
            if (c >= 4 && buf[c - 4] == '\r' && buf[c - 3] == '\n' && buf[c - 2] == '\r' && buf[c - 1] == '\n')
                return Encoding.ASCII.GetString(buf.ToArray());
        }
        return null;
    }

    private static async Task WriteHead(Stream stream, string status, string contentType, long length, string? contentRange)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(length).Append("\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (contentRange is not null) sb.Append("Content-Range: ").Append(contentRange).Append("\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString())).ConfigureAwait(false);
    }

    private static async Task WriteRangeNotSatisfiable(Stream stream, long total)
    {
        var head = "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */" + total +
                   "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { /* ignore */ }
        try { _listener.Stop(); } catch { /* ignore */ }
        try { _cts.Dispose(); } catch { /* ignore */ }
    }
}
