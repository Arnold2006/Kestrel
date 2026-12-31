using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Kestrel.Core.Net;

public sealed class RelayException : Exception
{
    public int StatusCode { get; }
    public RelayException(string message, int statusCode = 0) : base(message) { StatusCode = statusCode; }
}

public sealed class FetchedPacket
{
    public long Created { get; set; }
    public string Data { get; set; } = "";
}

/// <summary>Client for the Kestrel Server API v1.</summary>
public sealed class RelayClient : IDisposable
{
    public const string PriorityHeader = "X-Kestrel-Priority";
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    /// <summary>
    /// Check and clean a server address. Only https:// and .onion addresses
    /// are safe for the mailbox read key. Plain http:// is allowed only for
    /// a .onion address (or this computer), because Tor encrypts it.
    /// </summary>
    public static string NormalizeBaseUrl(string? baseUrl)
    {
        var text = (baseUrl ?? "").Trim();
        if (text.Length == 0) throw new ArgumentException("Relay address is empty.");
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate("http://" + text, UriKind.Absolute, out var bare) ||
                string.IsNullOrEmpty(bare.Host))
                throw new ArgumentException("Write a valid server address.");
            var useHttp = IsOnionHost(bare.Host) || IsLoopbackHost(bare.Host);
            text = (useHttp ? "http://" : "https://") + text;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            throw new ArgumentException("Write a valid server address.");
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("The server address must start with http:// or https://.");
        if (string.IsNullOrEmpty(uri.Host))
            throw new ArgumentException("Write a valid server address.");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("The server address must not have a user name or password.");
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException("The server address must not have a query or fragment.");

        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            if (IsOnionHost(uri.Host))
            {
                if (!IsValidOnionHost(uri.Host))
                    throw new ArgumentException("Write a valid .onion server address.");
            }
            else if (!IsLoopbackHost(uri.Host))
            {
                throw new ArgumentException("Use https:// for a server address that is not .onion.");
            }
        }
        else if (IsOnionHost(uri.Host) && !IsValidOnionHost(uri.Host))
        {
            throw new ArgumentException("Write a valid .onion server address.");
        }
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static bool IsOnionHost(string host) =>
        host.TrimEnd('.').EndsWith(".onion", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidOnionHost(string host)
    {
        var name = host.TrimEnd('.').ToLowerInvariant();
        if (!name.EndsWith(".onion", StringComparison.Ordinal)) return false;
        name = name[..^6];
        if (name.Length != 56) return false;
        foreach (var c in name)
        {
            if (!((c >= 'a' && c <= 'z') || (c >= '2' && c <= '7'))) return false;
        }
        return true;
    }

    private static bool IsLoopbackHost(string host)
    {
        host = host.Trim('[', ']');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    public RelayClient(string baseUrl, string? socksProxyUrl = null, HttpMessageHandler? handler = null)
    {
        _baseUrl = NormalizeBaseUrl(baseUrl);

        if (handler is null)
        {
            var s = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            if (!string.IsNullOrWhiteSpace(socksProxyUrl))
            {
                s.Proxy = new WebProxy(socksProxyUrl.Trim());
                s.UseProxy = true;
            }
            handler = s;
        }
        // A large media transfer can return several chunks in one fetch over Tor.
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(180) };
    }

    public async Task CreateMailboxAsync(string mailboxId, string readKeyHex, CancellationToken ct = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["read_key"] = readKeyHex });
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var resp = await _http.PutAsync($"{_baseUrl}/v1/mailboxes/{mailboxId}", content, ct).ConfigureAwait(false);
        await Check(resp, ct).ConfigureAwait(false);
    }

    public Task DepositAsync(string mailboxId, byte[] packet, CancellationToken ct = default) =>
        DepositAsync(mailboxId, packet, false, ct);

    /// <summary>Deposit one packet. The server fetches a high-priority packet before normal packets.</summary>
    public async Task DepositAsync(string mailboxId, byte[] packet, bool highPriority, CancellationToken ct = default)
    {
        using var content = new ByteArrayContent(packet);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (highPriority) content.Headers.TryAddWithoutValidation(PriorityHeader, "high");
        using var resp = await _http.PostAsync($"{_baseUrl}/v1/mailboxes/{mailboxId}/messages", content, ct).ConfigureAwait(false);
        await Check(resp, ct).ConfigureAwait(false);
    }

    public async Task<List<byte[]>> FetchAsync(string mailboxId, string readKeyHex, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/v1/mailboxes/{mailboxId}/messages");
        req.Headers.TryAddWithoutValidation("X-Kestrel-Read-Key", readKeyHex);
        // Ask the server to send high-priority packets first. Older servers ignore this header.
        req.Headers.TryAddWithoutValidation(PriorityHeader, "high");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var bytes = await Check(resp, ct).ConfigureAwait(false);
        var doc = JsonSerializer.Deserialize<FetchResponse>(bytes, JsonOpts);
        var list = new List<byte[]>();
        if (doc?.Messages is null) return list;
        foreach (var m in doc.Messages)
        {
            list.Add(Convert.FromBase64String(m.Data));
        }
        return list;
    }

    public async Task HeartbeatAsync(string mailboxId, string readKeyHex, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/mailboxes/{mailboxId}/heartbeat");
        req.Headers.TryAddWithoutValidation("X-Kestrel-Read-Key", readKeyHex);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await Check(resp, ct).ConfigureAwait(false);
    }

    public async Task<(bool Online, long? LastSeen)> StatusAsync(string mailboxId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"{_baseUrl}/v1/mailboxes/{mailboxId}/status", ct).ConfigureAwait(false);
        var bytes = await Check(resp, ct).ConfigureAwait(false);
        var status = JsonSerializer.Deserialize<StatusResponse>(bytes, JsonOpts);
        return (status?.Online ?? false, status?.LastSeen);
    }

    private static async Task<byte[]> Check(HttpResponseMessage resp, CancellationToken ct)
    {
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode) return bytes;
        string message = $"Server error {(int)resp.StatusCode}";
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                message = e.GetString() ?? message;
        }
        catch { /* keep the generic message */ }
        throw new RelayException(message, (int)resp.StatusCode);
    }

    public void Dispose() => _http.Dispose();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private sealed class FetchResponse
    {
        public List<FetchedPacket>? Messages { get; set; }
    }

    private sealed class StatusResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("online")]
        public bool Online { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("last_seen")]
        public long? LastSeen { get; set; }
    }
}
