using System.Text;
using System.Text.Json;
using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;
using Xunit;

namespace Kestrel.Core.Tests;

public class RateLimitTests
{
    private sealed class TestUser : IDisposable
    {
        public AccountData Account = null!;
        public StoreData Store = null!;
        public Vault Vault = null!;
        public string Dir = "";

        public void Dispose()
        {
            Vault.Lock();
            try { Directory.Delete(Dir, true); } catch { /* best effort */ }
        }
    }

    private static TestUser NewUser(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "kestrel-rate-tests-" + Guid.NewGuid().ToString("N"));
        var vault = new Vault(Path.Combine(dir, "kestrel.vault"));
        vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
        var account = AccountFactory.NewAccount(name);
        var store = new StoreData { Account = account };
        vault.SaveStoreJson(JsonSerializer.Serialize(store));
        return new TestUser { Account = account, Store = store, Vault = vault, Dir = dir };
    }

    private static Messenger NewMessenger(TestUser user, RelayClient client) =>
        new(user.Store, client, () => user.Vault.SaveStoreJson(JsonSerializer.Serialize(user.Store)));

    private static Contact AddContact(StoreData store, Invite invite, string name)
    {
        var c = Contact.FromInvite(invite, name);
        c.ProfilePending = false;
        store.Contacts.Add(c);
        return c;
    }

    [Fact]
    public void DepositSignText_MatchesServerFormat()
    {
        var id = new string('a', 64);
        const string hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        var packet = Encoding.UTF8.GetBytes("abc");

        var high = Encoding.UTF8.GetString(RelayClient.DepositSignText(id.ToUpperInvariant(), true, packet));
        Assert.Equal("kestrel-deposit-v1\n" + id + "\nhigh\n" + hash, high);

        var normal = Encoding.UTF8.GetString(RelayClient.DepositSignText(id, false, packet));
        Assert.Equal("kestrel-deposit-v1\n" + id + "\nnormal\n" + hash, normal);
    }

    // The same signature vector is checked by the Go server test. It catches
    // a mismatch between the C# and Go signed text or signature format.
    [Fact]
    public void DepositSignText_MatchesServerSignatureVector()
    {
        const string pubHex = "79b5562e8fe654f94078b112e8a98ba7901f853ae695bed7e0e3910bad049664";
        const string wantSig = "1e1e03de4070161d680b2438eaca29a34c63a29370d6e3eb1fe783923835289bebc11257de87f7dffe5c76cc44186aa398389a9b4587512478f11c50758fc30b";
        var secret = new byte[64];
        for (var i = 0; i < 32; i++) secret[i] = (byte)(i + 1);
        Buffer.BlockCopy(Convert.FromHexString(pubHex), 0, secret, 32, 32);
        var id = string.Concat(Enumerable.Repeat("ab", 32));
        var text = RelayClient.DepositSignText(id, true, Encoding.UTF8.GetBytes("abc"));
        var sig = SodiumBox.Sign(text, secret);
        Assert.Equal(wantSig, Convert.ToHexString(sig).ToLowerInvariant());
        Assert.True(SodiumBox.Verify(sig, text, Convert.FromHexString(pubHex)));
    }

    [Fact]
    public void NewAccountHasSeparateRateKey()
    {
        var account = AccountFactory.NewAccount("Alice");
        Assert.True(AccountFactory.HasRateKey(account));
        Assert.Equal(64, account.RateKeyPublic.Length);
        Assert.Equal(128, account.RateKeySecret.Length);
        Assert.NotEqual(account.UserId, account.RateKeyPublic);
        Assert.NotEqual(account.EdSecret, account.RateKeySecret);

        var packet = new byte[] { 1, 2, 3 };
        var text = RelayClient.DepositSignText(account.MailboxId, false, packet);
        var sig = SodiumBox.Sign(text, Convert.FromHexString(account.RateKeySecret));
        var pub = Convert.FromHexString(account.RateKeyPublic);
        Assert.True(SodiumBox.Verify(sig, text, pub));
        Assert.False(SodiumBox.Verify(sig, RelayClient.DepositSignText(account.MailboxId, true, packet), pub));
    }

    [Fact]
    public void CorruptRateKeyIsRepaired()
    {
        var account = AccountFactory.NewAccount("Alice");
        var other = AccountFactory.NewAccount("Bob");
        // A valid-looking public key that does not match the secret key.
        account.RateKeyPublic = other.RateKeyPublic;
        Assert.False(AccountFactory.HasRateKey(account));
        Assert.True(AccountFactory.EnsureRateKey(account));
        Assert.True(AccountFactory.HasRateKey(account));
        Assert.NotEqual(other.RateKeyPublic, account.RateKeyPublic);
        Assert.False(AccountFactory.EnsureRateKey(account));
    }

    [Fact]
    public void OldAccountGetsRateKeyAtFirstLogin()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kestrel-rate-login-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var created = AccountStore.CreateAccount(dir, "Alice", "correct horse", memoryKb: 4096, iterations: 1))
            {
                var acc = created.Store.Account!;
                acc.RateKeyPublic = "";
                acc.RateKeySecret = "";
                created.Vault.SaveStoreJson(JsonSerializer.Serialize(created.Store));
                Assert.False(AccountFactory.HasRateKey(acc));
            }

            string firstPublic, firstSecret;
            using (var opened = AccountStore.Login(dir, "Alice", "correct horse"))
            {
                var acc = opened.Store.Account!;
                Assert.True(AccountFactory.HasRateKey(acc));
                firstPublic = acc.RateKeyPublic;
                firstSecret = acc.RateKeySecret;
            }
            // The new key was saved. A second login keeps the same key.
            using (var again = AccountStore.Login(dir, "Alice", "correct horse"))
            {
                Assert.Equal(firstPublic, again.Store.Account!.RateKeyPublic);
                Assert.Equal(firstSecret, again.Store.Account!.RateKeySecret);
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task MessengerSignsDepositsWithRateKey()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice");
        using var bob = NewUser("Bob");
        using var aliceClient = new RelayClient(relay.BaseUrl);
        var messenger = NewMessenger(alice, aliceClient);
        await messenger.EnsureMailboxAsync();
        await aliceClient.CreateMailboxAsync(bob.Account.MailboxId, bob.Account.ReadKey);
        var bobInAlice = AddContact(alice.Store, AccountFactory.MakeInvite(bob.Account), "Bob");

        await messenger.SendTextAsync(bobInAlice, "Hello Bob");

        Assert.Single(relay.Deposited);
        Assert.Equal(alice.Account.RateKeyPublic, relay.DepositSenders[0]);
        Assert.Equal(128, relay.DepositSignatures[0].Length);
        var text = RelayClient.DepositSignText(bob.Account.MailboxId, true, relay.Deposited[0]);
        Assert.True(SodiumBox.Verify(Convert.FromHexString(relay.DepositSignatures[0]), text,
            Convert.FromHexString(alice.Account.RateKeyPublic)));
    }

    [Fact]
    public async Task MessengerGivesOldAccountARateKeyAndSavesIt()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice");
        using var bob = NewUser("Bob");
        alice.Account.RateKeyPublic = "";
        alice.Account.RateKeySecret = "";
        Assert.False(AccountFactory.HasRateKey(alice.Account));

        using var aliceClient = new RelayClient(relay.BaseUrl);
        var messenger = NewMessenger(alice, aliceClient);
        await messenger.EnsureMailboxAsync();
        await aliceClient.CreateMailboxAsync(bob.Account.MailboxId, bob.Account.ReadKey);
        var bobInAlice = AddContact(alice.Store, AccountFactory.MakeInvite(bob.Account), "Bob");

        await messenger.SendTextAsync(bobInAlice, "Hello Bob");

        Assert.True(AccountFactory.HasRateKey(alice.Account));
        Assert.Contains(alice.Account.RateKeyPublic, alice.Vault.ReadStoreJson());
        Assert.Equal(alice.Account.RateKeyPublic, relay.DepositSenders[0]);
        var text = RelayClient.DepositSignText(bob.Account.MailboxId, true, relay.Deposited[0]);
        Assert.True(SodiumBox.Verify(Convert.FromHexString(relay.DepositSignatures[0]), text,
            Convert.FromHexString(alice.Account.RateKeyPublic)));
    }

    [Fact]
    public async Task ContactRequestIsSigned()
    {
        using var relay = new FakeRelay();
        using var bob = NewUser("Bob");
        using var carol = NewUser("Carol");
        using var relayClient = new RelayClient(relay.BaseUrl);
        var messenger = NewMessenger(bob, relayClient);
        await messenger.EnsureMailboxAsync();
        await relayClient.CreateMailboxAsync(carol.Account.MailboxId, carol.Account.ReadKey);
        var carolInBob = AddContact(bob.Store, AccountFactory.MakeInvite(carol.Account), "Carol");
        carolInBob.ContactRequestPending = true;

        Assert.True(await messenger.SendContactRequestAsync(carolInBob));

        Assert.Single(relay.Deposited);
        Assert.Equal(bob.Account.RateKeyPublic, relay.DepositSenders[0]);
        var text = RelayClient.DepositSignText(carol.Account.MailboxId, true, relay.Deposited[0]);
        Assert.True(SodiumBox.Verify(Convert.FromHexString(relay.DepositSignatures[0]), text,
            Convert.FromHexString(bob.Account.RateKeyPublic)));
    }

    [Fact]
    public async Task UnsignedDepositSendsNoSignatureHeaders()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice");
        using var client = new RelayClient(relay.BaseUrl);
        await client.CreateMailboxAsync(alice.Account.MailboxId, alice.Account.ReadKey);

        await client.DepositAsync(alice.Account.MailboxId, new byte[] { 9 });

        Assert.Single(relay.Deposited);
        Assert.Equal("", relay.DepositSenders[0]);
        Assert.Equal("", relay.DepositSignatures[0]);
    }

    [Fact]
    public async Task DepositWaitsRetryAfterAndRetriesSamePacket()
    {
        using var relay = new FakeRelay { RateLimitDeposits = 2, RateLimitRetryAfterSeconds = 3 };
        var account = AccountFactory.NewAccount("Alice");
        var waits = new List<TimeSpan>();
        using var client = new RelayClient(relay.BaseUrl,
            delay: (span, ct) => { waits.Add(span); return Task.CompletedTask; },
            rateJitter: () => TimeSpan.FromMilliseconds(250));
        await client.CreateMailboxAsync(account.MailboxId, account.ReadKey);

        var packet = new byte[] { 1, 2, 3, 4 };
        await client.DepositAsync(account.MailboxId, packet, true, account.RateKeyPublic, account.RateKeySecret);

        Assert.Equal(2, waits.Count);
        Assert.All(waits, w => Assert.Equal(TimeSpan.FromSeconds(3.25), w));
        Assert.Single(relay.Deposited);
        Assert.Equal(packet, relay.Deposited[0]);
        Assert.Equal(account.RateKeyPublic, relay.DepositSenders[0]);
        var text = RelayClient.DepositSignText(account.MailboxId, true, packet);
        Assert.True(SodiumBox.Verify(Convert.FromHexString(relay.DepositSignatures[0]), text,
            Convert.FromHexString(account.RateKeyPublic)));
    }

    [Fact]
    public async Task DepositGivesUpAfterMaxRateLimitRetries()
    {
        using var relay = new FakeRelay { RateLimitDeposits = 100, RateLimitRetryAfterSeconds = 1 };
        var account = AccountFactory.NewAccount("Alice");
        var waits = new List<TimeSpan>();
        using var client = new RelayClient(relay.BaseUrl,
            delay: (span, ct) => { waits.Add(span); return Task.CompletedTask; },
            rateJitter: () => TimeSpan.Zero);
        await client.CreateMailboxAsync(account.MailboxId, account.ReadKey);

        var ex = await Assert.ThrowsAsync<RelayException>(() =>
            client.DepositAsync(account.MailboxId, new byte[] { 1 }, false,
                account.RateKeyPublic, account.RateKeySecret));

        Assert.Equal(429, ex.StatusCode);
        Assert.Equal(RelayClient.MaxRateLimitRetries, waits.Count);
        Assert.All(waits, w => Assert.Equal(TimeSpan.FromSeconds(1), w));
        Assert.Empty(relay.Deposited);
    }

    [Fact]
    public async Task DepositStopsWhenTheRateLimitWaitIsTooLong()
    {
        using var relay = new FakeRelay { RateLimitDeposits = 5, RateLimitRetryAfterSeconds = 60 };
        var account = AccountFactory.NewAccount("Alice");
        var waits = new List<TimeSpan>();
        using var client = new RelayClient(relay.BaseUrl,
            delay: (span, ct) => { waits.Add(span); return Task.CompletedTask; },
            rateJitter: () => TimeSpan.Zero);
        await client.CreateMailboxAsync(account.MailboxId, account.ReadKey);

        var ex = await Assert.ThrowsAsync<RelayException>(() =>
            client.DepositAsync(account.MailboxId, new byte[] { 1 }, false,
                account.RateKeyPublic, account.RateKeySecret));

        Assert.Equal(429, ex.StatusCode);
        // One 60 second wait fits the 70 second budget. A second would not.
        var wait = Assert.Single(waits);
        Assert.Equal(TimeSpan.FromSeconds(60), wait);
        Assert.Empty(relay.Deposited);
    }

    [Fact]
    public async Task DepositRetryWaitCanBeCancelled()
    {
        using var relay = new FakeRelay { RateLimitDeposits = 1, RateLimitRetryAfterSeconds = 1 };
        var account = AccountFactory.NewAccount("Alice");
        using var cts = new CancellationTokenSource();
        using var client = new RelayClient(relay.BaseUrl,
            delay: (span, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            rateJitter: () => TimeSpan.Zero);
        await client.CreateMailboxAsync(account.MailboxId, account.ReadKey);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.DepositAsync(account.MailboxId, new byte[] { 1 }, false,
                account.RateKeyPublic, account.RateKeySecret, cts.Token));
        Assert.Empty(relay.Deposited);
    }

    [Fact]
    public async Task MessengerSendTextRetriesAfterRateLimit()
    {
        using var relay = new FakeRelay { RateLimitDeposits = 1, RateLimitRetryAfterSeconds = 0 };
        using var alice = NewUser("Alice");
        using var bob = NewUser("Bob");
        var waits = new List<TimeSpan>();
        using var aliceClient = new RelayClient(relay.BaseUrl,
            delay: (span, ct) => { waits.Add(span); return Task.CompletedTask; },
            rateJitter: () => TimeSpan.Zero);
        var messenger = NewMessenger(alice, aliceClient);
        await messenger.EnsureMailboxAsync();
        await aliceClient.CreateMailboxAsync(bob.Account.MailboxId, bob.Account.ReadKey);
        var bobInAlice = AddContact(alice.Store, AccountFactory.MakeInvite(bob.Account), "Bob");

        await messenger.SendTextAsync(bobInAlice, "Still here");

        var wait = Assert.Single(waits);
        Assert.Equal(TimeSpan.Zero, wait);
        Assert.Single(relay.Deposited);
        Assert.Equal("Still here", bobInAlice.Messages.Single().Text);
    }

    [Fact]
    public async Task DisposeCancelsRateLimitWait()
    {
        using var relay = new FakeRelay { RateLimitDeposits = 1, RateLimitRetryAfterSeconds = 30 };
        var account = AccountFactory.NewAccount("Alice");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RelayClient(relay.BaseUrl,
            delay: async (span, ct) =>
            {
                reached.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            rateJitter: () => TimeSpan.Zero);
        await client.CreateMailboxAsync(account.MailboxId, account.ReadKey);
        var task = client.DepositAsync(account.MailboxId, new byte[] { 1 }, false,
            account.RateKeyPublic, account.RateKeySecret);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Empty(relay.Deposited);
    }

    [Fact]
    public async Task MediaRateLimitWaitsOutsideTheSendLock()
    {
        using var relay = new FakeRelay { RateLimitDeposits = 1, RateLimitRetryAfterSeconds = 2 };
        using var alice = NewUser("Alice");
        using var bob = NewUser("Bob");
        using var aliceClient = new RelayClient(relay.BaseUrl, rateJitter: () => TimeSpan.Zero);
        var media = new MediaStore(alice.Dir, alice.Account.ReadKey);
        var messenger = new Messenger(alice.Store, aliceClient,
            () => alice.Vault.SaveStoreJson(JsonSerializer.Serialize(alice.Store)), media);
        await messenger.EnsureMailboxAsync();
        await aliceClient.CreateMailboxAsync(bob.Account.MailboxId, bob.Account.ReadKey);
        var bobInAlice = AddContact(alice.Store, AccountFactory.MakeInvite(bob.Account), "Bob");

        var filePath = Path.Combine(alice.Dir, "photo.jpg");
        File.WriteAllBytes(filePath, new byte[1000]);
        Assert.True(MediaSelection.TryCheck(new[] { filePath }, out var files, out var error), error);

        var lockHeld = false;
        var lockFreeDuringWait = false;
        var waits = new List<TimeSpan>();
        var result = await messenger.SendMediaFilesAsync(bobInAlice, null, files,
            runLocked: async action =>
            {
                lockHeld = true;
                try { await action(); }
                finally { lockHeld = false; }
            },
            delay: span =>
            {
                lockFreeDuringWait = !lockHeld;
                waits.Add(span);
                return Task.CompletedTask;
            });

        Assert.Equal(1, result.SentFiles);
        Assert.Equal(-1, result.FailedIndex);
        var wait = Assert.Single(waits);
        Assert.Equal(TimeSpan.FromSeconds(2), wait);
        Assert.True(lockFreeDuringWait);
        Assert.Single(relay.Deposited);
    }
}
