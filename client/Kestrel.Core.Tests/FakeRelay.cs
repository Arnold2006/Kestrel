using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Kestrel.Core.Net;

namespace Kestrel.Core.Tests;

/// <summary>
/// Small in-memory relay for tests. It speaks the Kestrel Server v1 HTTP API
/// over a plain TCP socket on 127.0.0.1.
/// </summary>
public sealed class FakeRelay : IDisposable
{
    private sealed class Packet
    {
        public bool High;
        public byte[] Data = Array.Empty<byte>();
    }

    private sealed class Mailbox
    {
        public string ReadKeyHash = "";
        public List<Packet> Packets = new();
        public long LastSeen;
    }

    private readonly TcpListener _listener;
    private readonly Dictionary<string, Mailbox> _mailboxes = new();
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    public int MaxPacketBytes = 1048576;
    public int MaxMessagesPerMailbox = 0;
    /// <summary>When positive, a fetch returns this many messages at most, like the real server.</summary>
    public int FetchBatchSize = 0;
    public List<byte[]> Deposited = new();
    /// <summary>High-priority flag for each packet in Deposited, in the same order.</summary>
    public List<bool> DepositPriority = new();
    /// <summary>X-Kestrel-Sender header for each deposit in Deposited, or empty when unsigned.</summary>
    public List<string> DepositSenders = new();
    /// <summary>X-Kestrel-Signature header for each deposit in Deposited, or empty when unsigned.</summary>
    public List<string> DepositSignatures = new();
    /// <summary>When positive, this many deposits get 429 before one is accepted.</summary>
    public int RateLimitDeposits = 0;
    /// <summary>Retry-After value in the 429 answer.</summary>
    public int RateLimitRetryAfterSeconds = 0;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public void SetLastSeen(string mailboxId, long unixSeconds)
    {
        lock (_lock)
        {
            if (_mailboxes.TryGetValue(mailboxId, out var box)) box.LastSeen = unixSeconds;
        }
    }

    public FakeRelay()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => HandleClient(client));
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var buf = new List<byte>();
                var one = new byte[1];
                while (true)
                {
                    var n = await stream.ReadAsync(one, 0, 1);
                    if (n == 0) return;
                    buf.Add(one[0]);
                    var c = buf.Count;
                    if (c >= 4 && buf[c - 4] == '\r' && buf[c - 3] == '\n' && buf[c - 2] == '\r' && buf[c - 1] == '\n')
                        break;
                }
                var head = Encoding.ASCII.GetString(buf.ToArray());
                var lines = head.Split("\r\n");
                var requestLine = lines[0].Split(' ');
                var method = requestLine[0];
                var path = requestLine[1];
                int contentLength = 0;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    if (line.Length == 0) continue;
                    var idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    headers[line[..idx].Trim()] = line[(idx + 1)..].Trim();
                }
                if (headers.TryGetValue("Content-Length", out var cl)) contentLength = int.Parse(cl);
                var body = new byte[contentLength];
                int read = 0;
                while (read < contentLength)
                {
                    var n = await stream.ReadAsync(body, read, contentLength - read);
                    if (n == 0) break;
                    read += n;
                }

                var (status, respBody, contentType) = Route(method, path, headers, body);
                var statusText = status switch
                {
                    200 => "OK", 201 => "Created", 204 => "No Content", 400 => "Bad Request",
                    401 => "Unauthorized", 404 => "Not Found", 409 => "Conflict",
                    413 => "Payload Too Large", 429 => "Too Many Requests",
                    507 => "Insufficient Storage", _ => "Error"
                };
                var retry = status == 429 ? $"Retry-After: {Math.Max(0, RateLimitRetryAfterSeconds)}\r\n" : "";
                var respHead = $"HTTP/1.1 {status} {statusText}\r\nContent-Type: {contentType}\r\nContent-Length: {respBody.Length}\r\n{retry}Connection: close\r\n\r\n";
                var headBytes = Encoding.ASCII.GetBytes(respHead);
                await stream.WriteAsync(headBytes);
                if (respBody.Length > 0) await stream.WriteAsync(respBody);
            }
            catch
            {
                // Test client went away.
            }
        }
    }

    private (int, byte[], string) Route(string method, string path, Dictionary<string, string> headers, byte[] body)
    {
        if (method == "GET" && path == "/healthz")
            return (200, Encoding.ASCII.GetBytes("ok\n"), "text/plain");

        var parts = path.Trim('/').Split('/');
        // v1/mailboxes/{id}[/messages|/heartbeat|/status]
        if (parts.Length < 3 || parts[0] != "v1" || parts[1] != "mailboxes")
            return (404, Json(new { error = "not found" }), "application/json");
        var id = parts[2];
        if (id.Length != 64) return (400, Json(new { error = "id must be 64 hex characters" }), "application/json");

        headers.TryGetValue("X-Kestrel-Read-Key", out var readKey);

        lock (_lock)
        {
            if (method == "PUT" && parts.Length == 3)
            {
                if (_mailboxes.ContainsKey(id))
                    return (409, Json(new { error = "mailbox exists" }), "application/json");
                var doc = JsonDocument.Parse(body);
                var rk = doc.RootElement.GetProperty("read_key").GetString() ?? "";
                if (rk.Length != 64) return (400, Json(new { error = "bad read key" }), "application/json");
                _mailboxes[id] = new Mailbox { ReadKeyHash = Hash(rk) };
                return (201, Json(new { ok = true }), "application/json");
            }

            if (!_mailboxes.TryGetValue(id, out var box))
                return (404, Json(new { error = "mailbox not found" }), "application/json");

            if (method == "POST" && parts.Length == 4 && parts[3] == "messages")
            {
                if (RateLimitDeposits > 0)
                {
                    RateLimitDeposits--;
                    return (429, Json(new { error = "rate limit exceeded" }), "application/json");
                }
                if (body.Length == 0) return (400, Json(new { error = "empty message" }), "application/json");
                if (body.Length > MaxPacketBytes)
                    return (413, Json(new { error = "message too big" }), "application/json");
                if (MaxMessagesPerMailbox > 0 && box.Packets.Count >= MaxMessagesPerMailbox)
                    return (507, Json(new { error = "mailbox is full" }), "application/json");
                var highPriority = headers.TryGetValue(RelayClient.PriorityHeader, out var priority)
                    && string.Equals(priority.Trim(), "high", StringComparison.OrdinalIgnoreCase);
                headers.TryGetValue(RelayClient.SenderHeader, out var senderHeader);
                headers.TryGetValue(RelayClient.SignatureHeader, out var signatureHeader);
                box.Packets.Add(new Packet { High = highPriority, Data = (byte[])body.Clone() });
                Deposited.Add((byte[])body.Clone());
                DepositPriority.Add(highPriority);
                DepositSenders.Add(senderHeader ?? "");
                DepositSignatures.Add(signatureHeader ?? "");
                return (201, Json(new { created = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }), "application/json");
            }

            if (method == "GET" && parts.Length == 4 && parts[3] == "messages")
            {
                if (readKey is null || Hash(readKey) != box.ReadKeyHash)
                    return (401, Json(new { error = "bad read key" }), "application/json");
                var prioritize = headers.TryGetValue(RelayClient.PriorityHeader, out var priority)
                    && string.Equals(priority.Trim(), "high", StringComparison.OrdinalIgnoreCase);
                // New clients ask for high-priority packets first. Older clients keep
                // arrival order. Take a copy before removing the selected packets.
                var ordered = prioritize
                    ? box.Packets.Where(p => p.High).Concat(box.Packets.Where(p => !p.High))
                    : box.Packets;
                var selected = FetchBatchSize > 0
                    ? ordered.Take(FetchBatchSize).ToList()
                    : ordered.ToList();
                foreach (var packet in selected) box.Packets.Remove(packet);
                var messages = selected
                    .Select(p => new { created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), data = Convert.ToBase64String(p.Data) })
                    .ToList();
                return (200, Json(new { messages }), "application/json");
            }

            if (method == "POST" && parts.Length == 4 && parts[3] == "heartbeat")
            {
                if (readKey is null || Hash(readKey) != box.ReadKeyHash)
                    return (401, Json(new { error = "bad read key" }), "application/json");
                box.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                return (204, Array.Empty<byte>(), "application/json");
            }

            if (method == "GET" && parts.Length == 4 && parts[3] == "status")
            {
                var online = box.LastSeen > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - box.LastSeen <= 120;
                return (200, Json(new { online, last_seen = box.LastSeen }), "application/json");
            }
        }
        return (404, Json(new { error = "not found" }), "application/json");
    }

    private static string Hash(string hexKey)
    {
        var key = Convert.FromHexString(hexKey);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key)).ToLowerInvariant();
    }

    private static byte[] Json(object o) => JsonSerializer.SerializeToUtf8Bytes(o);

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
    }
}
