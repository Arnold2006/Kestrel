using Kestrel.Core.Net;
using Xunit;

namespace Kestrel.Core.Tests;

public class RelayClientTests
{
    [Fact]
    public async Task Ensure_mailbox_creates_and_accepts_existing_mailbox()
    {
        using var relay = new FakeRelay();
        using var client = new RelayClient(relay.BaseUrl);
        var id = new string('a', 64);
        var readKey = new string('b', 64);
        await client.EnsureMailboxAsync(id, readKey);
        await client.EnsureMailboxAsync(id, readKey);
    }

    [Fact]
    public async Task Ensure_mailbox_fails_when_relay_is_offline()
    {
        var relay = new FakeRelay();
        var url = relay.BaseUrl;
        relay.Dispose();
        using var client = new RelayClient(url);
        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.EnsureMailboxAsync(new string('a', 64), new string('b', 64)));
    }

    [Fact]
    public async Task Ensure_mailbox_throws_for_a_bad_read_key()
    {
        using var relay = new FakeRelay();
        using var client = new RelayClient(relay.BaseUrl);
        var e = await Assert.ThrowsAsync<RelayException>(
            () => client.EnsureMailboxAsync(new string('a', 64), "bad"));
        Assert.Equal(400, e.StatusCode);
    }
}
