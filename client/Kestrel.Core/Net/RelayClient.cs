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

/// <summary>Client for the Kestral Server API v1.</summary>
public sealed class RelayClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public RelayClient(string baseUrl, string? socksProxyUrl = null, HttpMessageHandler? handler = null)
    {
        _baseUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        if (_baseUrl.Length == 0) throw new ArgumentException("Relay address is empty.");
        if (!_baseUrl.StartsWith("http://") && !_baseUrl.StartsWith("https://"))
            _baseUrl = "http://" + _baseUrl;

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

    public async Task DepositAsync(string mailboxId, byte[] packet, CancellationToken ct = default)
    {
        using var content = new ByteArrayContent(packet);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var resp = await _http.PostAsync($"{_baseUrl}/v1/mailboxes/{mailboxId}/messages", content, ct).ConfigureAwait(false);
        await Check(resp, ct).ConfigureAwait(false);
    }

    public async Task<List<byte[]>> FetchAsync(string mailboxId, string readKeyHex, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/v1/mailboxes/{mailboxId}/messages");
        req.Headers.TryAddWithoutValidation("X-Kestral-Read-Key", readKeyHex);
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
        req.Headers.TryAddWithoutValidation("X-Kestral-Read-Key", readKeyHex);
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
