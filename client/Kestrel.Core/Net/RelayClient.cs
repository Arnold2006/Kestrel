using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kestrel.Core.Crypto;

namespace Kestrel.Core.Net;

public sealed class RelayException : Exception
{
    public int StatusCode { get; }
    /// <summary>Wait time from a 429 Retry-After header, when the server sent one.</summary>
    public TimeSpan? RetryAfter { get; }
    public RelayException(string message, int statusCode = 0, TimeSpan? retryAfter = null) : base(message)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }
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
    public const string SenderHeader = "X-Kestrel-Sender";
    public const string SignatureHeader = "X-Kestrel-Signature";
    /// <summary>How many times a deposit is retried after a 429 rate-limit answer.</summary>
    public const int MaxRateLimitRetries = 10;
    /// <summary>Longest total wait for rate-limit retries of one deposit.</summary>
    public static readonly TimeSpan MaxRateLimitWait = TimeSpan.FromSeconds(70);
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<TimeSpan> _rateJitter;
    private readonly CancellationTokenSource _disposeCts = new();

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

    public RelayClient(string baseUrl, string? socksProxyUrl = null, HttpMessageHandler? handler = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<TimeSpan>? rateJitter = null)
    {
        _baseUrl = NormalizeBaseUrl(baseUrl);
        _delay = delay ?? ((span, ct) => Task.Delay(span, ct));
        _rateJitter = rateJitter ?? (() => TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1001)));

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

    /// <summary>Create the mailbox on the relay if it does not exist yet. Throws on a network or server error.</summary>
    public async Task EnsureMailboxAsync(string mailboxId, string readKeyHex, CancellationToken ct = default)
    {
        try
        {
            await CreateMailboxAsync(mailboxId, readKeyHex, ct).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.StatusCode == 409)
        {
            // The mailbox already exists. That is fine.
        }
    }

    public Task DepositAsync(string mailboxId, byte[] packet, CancellationToken ct = default) =>
        DepositAsync(mailboxId, packet, false, ct);

    /// <summary>Deposit one packet. The server fetches a high-priority packet before normal packets.</summary>
    public Task DepositAsync(string mailboxId, byte[] packet, bool highPriority, CancellationToken ct = default) =>
        DepositCoreAsync(mailboxId, packet, highPriority, null, null, true, ct);

    /// <summary>
    /// Deposit one packet signed with the account rate key. The server uses
    /// the key for its per-sender rate limit. After a 429 answer the client
    /// waits the Retry-After time plus up to 1 second of jitter and sends the
    /// same packet again. With <paramref name="waitOnRateLimit"/> false the
    /// 429 answer is thrown as a <see cref="RelayException"/> instead, so a
    /// caller can wait outside its own send lock.
    /// </summary>
    public Task DepositAsync(string mailboxId, byte[] packet, bool highPriority,
        string senderKeyPublicHex, string senderKeySecretHex, CancellationToken ct = default,
        bool waitOnRateLimit = true) =>
        DepositCoreAsync(mailboxId, packet, highPriority, senderKeyPublicHex, senderKeySecretHex, waitOnRateLimit, ct);

    /// <summary>The exact text signed for one deposit, as UTF-8 bytes.</summary>
    public static byte[] DepositSignText(string mailboxId, bool highPriority, byte[] packet)
    {
        var priority = highPriority ? "high" : "normal";
        var hash = Convert.ToHexString(SHA256.HashData(packet)).ToLowerInvariant();
        var text = $"kestrel-deposit-v1\n{mailboxId.ToLowerInvariant()}\n{priority}\n{hash}";
        return Encoding.UTF8.GetBytes(text);
    }

    private async Task DepositCoreAsync(string mailboxId, byte[] packet, bool highPriority,
        string? senderKeyPublicHex, string? senderKeySecretHex, bool waitOnRateLimit, CancellationToken ct)
    {
        var senderHex = "";
        var signatureHex = "";
        if (senderKeyPublicHex is not null || senderKeySecretHex is not null)
        {
            if (string.IsNullOrEmpty(senderKeyPublicHex) || string.IsNullOrEmpty(senderKeySecretHex))
                throw new ArgumentException("Sender rate key is not complete.");
            var secret = Bytes.HexToBytes(senderKeySecretHex);
            var signature = SodiumBox.Sign(DepositSignText(mailboxId, highPriority, packet), secret);
            senderHex = senderKeyPublicHex.ToLowerInvariant();
            signatureHex = Convert.ToHexString(signature).ToLowerInvariant();
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var token = linked.Token;
        var url = $"{_baseUrl}/v1/mailboxes/{mailboxId}/messages";
        var waited = TimeSpan.Zero;
        for (var attempt = 0; ; attempt++)
        {
            using var resp = await SendDepositOnceAsync(url, packet, highPriority, senderHex, signatureHex, token)
                .ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests && waitOnRateLimit &&
                attempt < MaxRateLimitRetries)
            {
                var wait = RateLimitWait(resp);
                if (waited + wait <= MaxRateLimitWait)
                {
                    await _delay(wait, token).ConfigureAwait(false);
                    waited += wait;
                    continue;
                }
            }
            await Check(resp, token).ConfigureAwait(false);
            return;
        }
    }

    private async Task<HttpResponseMessage> SendDepositOnceAsync(string url, byte[] packet, bool highPriority,
        string senderHex, string signatureHex, CancellationToken ct)
    {
        var content = new ByteArrayContent(packet);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (highPriority) content.Headers.TryAddWithoutValidation(PriorityHeader, "high");
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        if (senderHex.Length > 0)
        {
            req.Headers.TryAddWithoutValidation(SenderHeader, senderHex);
            req.Headers.TryAddWithoutValidation(SignatureHeader, signatureHex);
        }
        try
        {
            return await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        finally
        {
            req.Dispose();
        }
    }

    /// <summary>Wait time for one 429 answer: Retry-After (1 s when missing) plus jitter.</summary>
    public TimeSpan RateLimitWait(TimeSpan? retryAfter)
    {
        var wait = retryAfter ?? TimeSpan.FromSeconds(1);
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        if (wait > TimeSpan.FromSeconds(60)) wait = TimeSpan.FromSeconds(60);
        var jitter = _rateJitter();
        if (jitter < TimeSpan.Zero) jitter = TimeSpan.Zero;
        return wait + jitter;
    }

    private static TimeSpan? RetryAfterFrom(HttpResponseMessage resp)
    {
        if (resp.StatusCode != HttpStatusCode.TooManyRequests) return null;
        var retryAfter = resp.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta) return delta;
        if (retryAfter?.Date is DateTimeOffset date) return date - DateTimeOffset.UtcNow;
        return TimeSpan.FromSeconds(1);
    }

    private TimeSpan RateLimitWait(HttpResponseMessage resp) => RateLimitWait(RetryAfterFrom(resp));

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
        throw new RelayException(message, (int)resp.StatusCode, RetryAfterFrom(resp));
    }

    public void Dispose()
    {
        try { _disposeCts.Cancel(); } catch { /* already gone */ }
        _http.Dispose();
    }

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
