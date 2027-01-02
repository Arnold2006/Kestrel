using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;
using Xunit;

namespace Kestrel.Core.Tests;

public class VaultTests
{
    private static string NewVaultPath() =>
        Path.Combine(Path.GetTempPath(), "kestrel-test-" + Guid.NewGuid().ToString("N"), "kestrel.vault");

    private static string ReadVaultFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void DeleteVaultDir(string path, params Vault?[] vaults)
    {
        foreach (var vault in vaults) vault?.Lock();
        var dir = Path.GetDirectoryName(path)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public void CreateUnlockSaveAndRead()
    {
        var path = NewVaultPath();
        var vault = new Vault(path);
        Vault? vault2 = null;
        try
        {
            vault.Create("correct horse", Bytes.Random(32), memoryKb: 4096, iterations: 1);
            vault.SaveStoreJson("{\"hello\":\"world\"}");
            vault.Lock();
            Assert.True(vault.Exists);

            vault2 = new Vault(path);
            vault2.Unlock("correct horse");
            Assert.Equal("{\"hello\":\"world\"}", vault2.ReadStoreJson());
        }
        finally { DeleteVaultDir(path, vault, vault2); }
    }

    [Fact]
    public void WrongPassphraseFails()
    {
        var path = NewVaultPath();
        var vault = new Vault(path);
        Vault? vault2 = null;
        try
        {
            vault.Create("right pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
            vault.SaveStoreJson("{\"a\":1}");

            // The open session holds the account lock.
            vault2 = new Vault(path);
            var busy = Assert.Throws<VaultException>(() => vault2.Unlock("right pass"));
            Assert.Contains("another Kestrel window", busy.Message);

            // After Lock, a wrong passphrase fails and releases the lock.
            vault.Lock();
            var e = Assert.Throws<VaultException>(() => vault2.Unlock("wrong pass"));
            Assert.Contains("Wrong passphrase", e.Message);
            Assert.Throws<VaultException>(() => vault2.ReadStoreJson());
            vault2.Unlock("right pass");
            Assert.Equal("{\"a\":1}", vault2.ReadStoreJson());
        }
        finally { DeleteVaultDir(path, vault, vault2); }
    }

    [Fact]
    public void SecondSessionCannotUnlockOrOverwriteAnOpenVault()
    {
        var path = NewVaultPath();
        var first = new Vault(path);
        var second = new Vault(path);
        try
        {
            first.Create("right pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
            first.SaveStoreJson("{\"value\":\"first\"}");
            var before = ReadVaultFile(path);

            var unlock = Assert.Throws<VaultException>(() => second.Unlock("right pass"));
            Assert.Contains("another Kestrel window", unlock.Message);
            var create = Assert.Throws<VaultException>(() =>
                second.Create("other pass", Bytes.Random(32), memoryKb: 4096, iterations: 1));
            Assert.Contains("another Kestrel window", create.Message);

            // The second session changed nothing. The first session still reads its data.
            Assert.Equal(before, ReadVaultFile(path));
            Assert.Equal("{\"value\":\"first\"}", first.ReadStoreJson());

            first.Lock();
            second.Unlock("right pass");
            Assert.Equal("{\"value\":\"first\"}", second.ReadStoreJson());
        }
        finally { DeleteVaultDir(path, first, second); }
    }

    [Fact]
    public void OpenVaultFileCannotBeOverwrittenOrDeleted()
    {
        var path = NewVaultPath();
        var other = path + ".other";
        var vault = new Vault(path);
        try
        {
            vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
            vault.SaveStoreJson("{\"value\":\"safe\"}");

            // The open session holds the vault file with FileShare.Read.
            Assert.Throws<IOException>(() => File.WriteAllText(path, "tampered"));
            Assert.Throws<IOException>(() => File.Delete(path));
            File.WriteAllText(other, "other");
            var move = Record.Exception(() => File.Move(other, path, overwrite: true));
            Assert.True(move is IOException or UnauthorizedAccessException, move?.GetType().Name ?? "no error");
            Assert.True(File.Exists(other));
            Assert.Equal("{\"value\":\"safe\"}", vault.ReadStoreJson());
        }
        finally
        {
            vault.Lock();
            if (File.Exists(other)) File.Delete(other);
            DeleteVaultDir(path, vault);
        }
    }

    [Fact]
    public void SaveWritesInPlaceAndLeavesNoTempFile()
    {
        var path = NewVaultPath();
        var vault = new Vault(path);
        Vault? vault2 = null;
        try
        {
            vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
            vault.SaveStoreJson("{\"value\":1}");
            vault.SaveStoreJson("{\"value\":2}");
            Assert.Equal("{\"value\":2}", vault.ReadStoreJson());
            Assert.False(File.Exists(path + ".tmp"));
            vault.Lock();

            vault2 = new Vault(path);
            vault2.Unlock("pass");
            Assert.Equal("{\"value\":2}", vault2.ReadStoreJson());
        }
        finally { DeleteVaultDir(path, vault, vault2); }
    }

    [Fact]
    public void IncompleteVaultCopyRecoversFromTheTempCopy()
    {
        var path = NewVaultPath();
        var vault = new Vault(path);
        Vault? recovered = null;
        try
        {
            vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
            vault.SaveStoreJson("{\"value\":\"kept\"}");
            var good = ReadVaultFile(path);
            // A save leaves a complete temp copy before it copies into the vault file.
            File.WriteAllText(path + ".tmp", good);
            vault.Lock();
            // Simulate a stop in the middle of the copy into the vault file.
            File.WriteAllText(path, "{\"cut");

            recovered = new Vault(path);
            recovered.Unlock("pass");
            Assert.Equal("{\"value\":\"kept\"}", recovered.ReadStoreJson());
            Assert.False(File.Exists(path + ".tmp"));
            Assert.Equal(good, ReadVaultFile(path));
        }
        finally { DeleteVaultDir(path, vault, recovered); }
    }

    [Fact]
    public void TamperedFileFails()
    {
        var path = NewVaultPath();
        var vault = new Vault(path);
        Vault? vault2 = null;
        try
        {
            vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
            vault.SaveStoreJson("{\"secret\":\"message\"}");
            vault.Lock();

            // Flip one byte in the cipher field.
            var json = File.ReadAllText(path);
            var header = System.Text.Json.JsonSerializer.Deserialize<VaultFile>(json)!;
            var blob = Convert.FromBase64String(header.Cipher);
            blob[^1] ^= 0x01;
            header.Cipher = Convert.ToBase64String(blob);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(header));

            vault2 = new Vault(path);
            var e = Assert.Throws<VaultException>(() => vault2.Unlock("pass"));
            Assert.Contains("Wrong passphrase", e.Message);
        }
        finally { DeleteVaultDir(path, vault, vault2); }
    }

    [Fact]
    public void FileIsNotPlaintext()
    {
        var path = NewVaultPath();
        var vault = new Vault(path);
        try
        {
            vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
            vault.SaveStoreJson("{\"secret\":\"topsecretmessage\"}");
            var text = ReadVaultFile(path);
            Assert.DoesNotContain("topsecretmessage", text);
        }
        finally { DeleteVaultDir(path, vault); }
    }

    [Fact]
    public void NewVaultDoesNotUseWindowsDpapi()
    {
        var path = NewVaultPath();
        var vault = new Vault(path);
        Vault? vault2 = null;
        try
        {
            vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
            vault.SaveStoreJson("{\"x\":1}");
            vault.Lock();

            var header = System.Text.Json.JsonSerializer.Deserialize<VaultFile>(File.ReadAllText(path))!;
            Assert.Equal(2, header.Version);
            Assert.Equal("", header.DpapiKey);

            vault2 = new Vault(path);
            vault2.Unlock("pass");
            Assert.Equal("{\"x\":1}", vault2.ReadStoreJson());
        }
        finally { DeleteVaultDir(path, vault, vault2); }
    }

    [Fact]
    public void LegacyV1VaultOpensAndUpgradesToPortable()
    {
        var path = NewVaultPath();
        var vault = new Vault(path);
        Vault? vault2 = null;
        Vault? bad = null;
        try
        {
            CreateLegacyV1Vault(path, "pass", "{\"x\":1}");
            vault.Unlock("pass");
            Assert.Equal(1, vault.Header.Version);
            Assert.Equal("{\"x\":1}", vault.ReadStoreJson());

            vault.UpgradeToPortable("pass");
            Assert.Equal(2, vault.Header.Version);
            Assert.Equal("", vault.Header.DpapiKey);
            Assert.Equal("{\"x\":1}", vault.ReadStoreJson());
            vault.Lock();

            vault2 = new Vault(path);
            vault2.Unlock("pass");
            Assert.Equal(2, vault2.Header.Version);
            Assert.Equal("{\"x\":1}", vault2.ReadStoreJson());
            vault2.Lock();

            bad = new Vault(path);
            var wrong = Assert.Throws<VaultException>(() => bad.Unlock("wrong pass"));
            Assert.Contains("Wrong passphrase", wrong.Message);
        }
        finally { DeleteVaultDir(path, vault, vault2, bad); }
    }

    [Fact]
    public void LegacyV1WithBadDpapiKeyGivesClearMessage()
    {
        var path = NewVaultPath();
        Vault? bad = null;
        try
        {
            CreateLegacyV1Vault(path, "pass", "{\"x\":1}");
            var header = System.Text.Json.JsonSerializer.Deserialize<VaultFile>(File.ReadAllText(path))!;
            header.DpapiKey = Convert.ToBase64String(Bytes.Random(64));
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(header));

            bad = new Vault(path);
            var e = Assert.Throws<VaultException>(() => bad.Unlock("pass"));
            Assert.Contains("old account file", e.Message);
        }
        finally { DeleteVaultDir(path, bad); }
    }

    /// <summary>Make a version 1 vault with the old Windows DPAPI key.</summary>
    private static void CreateLegacyV1Vault(string path, string passphrase, string storeJson)
    {
        const int memoryKb = 4096, iterations = 1, parallelism = 1;
        var salt = Bytes.Random(32);
        var dpapiKey = Bytes.Random(32);
        var protectedKey = System.Security.Cryptography.ProtectedData.Protect(
            dpapiKey, salt, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        var saltB64 = Convert.ToBase64String(salt);
        var dpapiB64 = Convert.ToBase64String(protectedKey);

        var argon = new Konscious.Security.Cryptography.Argon2id(System.Text.Encoding.UTF8.GetBytes(passphrase))
        {
            Salt = salt,
            MemorySize = memoryKb,
            Iterations = iterations,
            DegreeOfParallelism = parallelism,
        };
        var passKey = argon.GetBytes(32);
        var combined = new byte[64];
        Buffer.BlockCopy(passKey, 0, combined, 0, 32);
        Buffer.BlockCopy(dpapiKey, 0, combined, 32, 32);
        var dataKey = Bytes.Hkdf(combined, salt, "KestrelVaultV1", 32);
        var aad = System.Text.Encoding.UTF8.GetBytes("KestrelVaultV1:" + saltB64 + ":" + dpapiB64);
        var cipher = SodiumBox.Seal(dataKey, System.Text.Encoding.UTF8.GetBytes(storeJson), aad);

        var header = new VaultFile
        {
            Version = 1,
            MemoryKb = memoryKb,
            Iterations = iterations,
            Parallelism = parallelism,
            Salt = saltB64,
            DpapiKey = dpapiB64,
            Cipher = Convert.ToBase64String(cipher),
        };
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(header));
    }
}

public class MessengerTests
{
    private static (AccountData Account, StoreData Store, Vault Vault, RelayClient Relay) NewUser(string name, string relayUrl)
    {
        var path = Path.Combine(Path.GetTempPath(), "kestrel-test-" + Guid.NewGuid().ToString("N"), "kestrel.vault");
        var vault = new Vault(path);
        vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
        var account = AccountFactory.NewAccount(name);
        var store = new StoreData { Account = account };
        vault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(store));
        return (account, store, vault, new RelayClient(relayUrl));
    }

    private static Messenger NewMessenger(StoreData store, Vault vault, RelayClient relay,
        MediaStore? media = null, Func<DateTimeOffset>? clock = null)
    {
        return new Messenger(store, relay,
            () => vault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(store)), media, clock);
    }

    private static Contact AddContact(StoreData store, Invite invite, string name)
    {
        var c = new Contact
        {
            Name = name,
            UserId = invite.UserId,
            MailboxId = invite.MailboxId,
            SignedPreKey = invite.SignedPreKey,
            SignedPreKeySig = invite.SignedPreKeySig,
            SignedPreKeyId = invite.SignedPreKeyId,
            OneTimePreKey = invite.OneTimePreKey,
            OneTimePreKeyId = invite.OneTimePreKeyId,
        };
        store.Contacts.Add(c);
        return c;
    }

    [Fact]
    public async Task EndToEndConversationThroughRelay()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;

        var alice = new Messenger(aliceStore, aliceRelay, () => aliceVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(aliceStore)));
        var bob = new Messenger(bobStore, bobRelay, () => bobVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(bobStore)));
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();

        // Bob shares his invite code with Alice outside the app.
        var bobInvite = Invite.Parse(AccountFactory.MakeInvite(bobAcc).ToCode());
        var bobInAlice = AddContact(aliceStore, bobInvite, "Bob");

        // Alice sends the first message. This starts X3DH.
        await alice.SendTextAsync(bobInAlice, "Hello Bob");

        var aliceInBob = AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode()), "Alice");
        var received = await bob.ReceiveAsync();
        Assert.Single(received.Messages);
        Assert.Equal("Hello Bob", received.Messages[0].Message.Text);
        Assert.Equal(aliceInBob.Id, received.Messages[0].Contact.Id);

        // Bob replies twice.
        await bob.SendTextAsync(aliceInBob, "Hi Alice");
        await bob.SendTextAsync(aliceInBob, "How are you?");
        var aliceReceived = await alice.ReceiveAsync();
        Assert.Equal(2, aliceReceived.Messages.Count);
        Assert.Equal("Hi Alice", aliceReceived.Messages[0].Message.Text);
        Assert.Equal("How are you?", aliceReceived.Messages[1].Message.Text);

        // Alice sends again, now on an established ratchet session.
        await alice.SendTextAsync(bobInAlice, "Good, thanks");
        var bobReceived = await bob.ReceiveAsync();
        Assert.Single(bobReceived.Messages);
        Assert.Equal("Good, thanks", bobReceived.Messages[0].Message.Text);

        // The relay stored only opaque packets: no plaintext anywhere.
        foreach (var packet in relay.Deposited)
        {
            var text = System.Text.Encoding.UTF8.GetString(packet);
            Assert.DoesNotContain("Hello Bob", text);
            Assert.DoesNotContain("Hi Alice", text);
            Assert.DoesNotContain("Good, thanks", text);
        }
        // History is saved in both stores.
        Assert.Equal(4, aliceStore.Contacts[0].Messages.Count);
        Assert.Equal(4, bobStore.Contacts[0].Messages.Count);
    }

    [Fact]
    public async Task Incoming_message_marks_the_chat_unread_and_saves_until_read()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var alice = new Messenger(aliceStore, aliceRelay, () => aliceVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(aliceStore)));
        var bob = new Messenger(bobStore, bobRelay, () => bobVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(bobStore)));
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();

        var bobInAlice = AddContact(aliceStore, Invite.Parse(AccountFactory.MakeInvite(bobAcc).ToCode()), "Bob");
        var aliceInBob = AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode()), "Alice");
        Assert.False(aliceInBob.HasUnread);

        await alice.SendTextAsync(bobInAlice, "Hello Bob");
        Assert.False(bobInAlice.HasUnread);
        var got = await bob.ReceiveAsync();
        Assert.Single(got.Messages);
        Assert.True(aliceInBob.HasUnread);

        var saved = System.Text.Json.JsonSerializer.Deserialize<StoreData>(bobVault.ReadStoreJson())!;
        Assert.True(saved.Contacts.Single(c => c.UserId == aliceAcc.UserId).HasUnread);

        // Opening the chat clears the mark and saves it.
        aliceInBob.HasUnread = false;
        bobVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(bobStore));
        var afterRead = System.Text.Json.JsonSerializer.Deserialize<StoreData>(bobVault.ReadStoreJson())!;
        Assert.False(afterRead.Contacts.Single(c => c.UserId == aliceAcc.UserId).HasUnread);

        // An older saved contact without the field opens with no dot.
        var old = System.Text.Json.JsonSerializer.Deserialize<Contact>("{\"Name\":\"Old\"}")!;
        Assert.False(old.HasUnread);
    }

    [Fact]
    public async Task UnknownSenderPacketIsDropped()
    {
        using var relay = new FakeRelay();
        var (_, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var alice = new Messenger(aliceStore, aliceRelay, () => aliceVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(aliceStore)));
        var bob = new Messenger(bobStore, bobRelay, () => bobVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(bobStore)));
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();

        // Alice sends a prekey message to Bob, but Bob has not added Alice.
        var bobInAlice = AddContact(aliceStore, Invite.Parse(AccountFactory.MakeInvite(bobAcc).ToCode()), "Bob");
        await alice.SendTextAsync(bobInAlice, "from stranger");
        var received = await bob.ReceiveAsync();
        Assert.Empty(received.Messages);
        Assert.Empty(received.AddedContacts);
        Assert.Empty(bobStore.Contacts);
    }

    [Fact]
    public async Task ContactRequestAddsSenderAutomatically()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var alice = NewMessenger(aliceStore, aliceVault, aliceRelay);
        var bob = NewMessenger(bobStore, bobVault, bobRelay);
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();

        // Alice gives her invite code to Bob. Bob adds her. Alice has not added Bob.
        var aliceInvite = Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode());
        var aliceInBob = AddContact(bobStore, aliceInvite, "Alice");
        aliceInBob.ContactRequestPending = true;
        Assert.True(await bob.SendContactRequestAsync(aliceInBob));
        Assert.False(aliceInBob.ContactRequestPending);
        Assert.Null(aliceInBob.Ratchet);

        // The request adds Bob to Alice's contacts. It is not a chat message.
        var got = await alice.ReceiveAsync();
        Assert.Empty(got.Messages);
        var bobInAlice = Assert.Single(got.AddedContacts);
        Assert.Equal(bobAcc.UserId, bobInAlice.UserId);
        Assert.Equal(bobAcc.MailboxId, bobInAlice.MailboxId);
        Assert.Equal("Bob", bobInAlice.Name);
        Assert.Null(bobInAlice.Ratchet);
        Assert.Same(bobInAlice, Assert.Single(aliceStore.Contacts));

        // The relay only holds sealed bytes, without Bob's name.
        Assert.NotEmpty(relay.Deposited);
        foreach (var packet in relay.Deposited)
            Assert.DoesNotContain("Bob", System.Text.Encoding.UTF8.GetString(packet));

        // Bob writes first. Alice has Bob as a contact and can read it.
        await bob.SendTextAsync(aliceInBob, "Hi Alice");
        var fromBob = await alice.ReceiveAsync();
        var fromBobText = Assert.Single(fromBob.Messages);
        Assert.Equal("Hi Alice", fromBobText.Message.Text);
        Assert.Equal(bobInAlice.Id, fromBobText.Contact.Id);

        // Alice replies. Bob can read it.
        await alice.SendTextAsync(bobInAlice, "Hi Bob");
        var fromAlice = await bob.ReceiveAsync();
        Assert.Equal("Hi Bob", Assert.Single(fromAlice.Messages).Message.Text);
        Assert.Equal(2, bobInAlice.Messages.Count);
        Assert.Equal(2, aliceStore.Contacts[0].Messages.Count);
    }

    [Fact]
    public async Task AutoAddedContactCanSendFirst()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var alice = NewMessenger(aliceStore, aliceVault, aliceRelay);
        var bob = NewMessenger(bobStore, bobVault, bobRelay);
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();

        var aliceInBob = AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode()), "Alice");
        aliceInBob.ContactRequestPending = true;
        Assert.True(await bob.SendContactRequestAsync(aliceInBob));
        var got = await alice.ReceiveAsync();
        var bobInAlice = Assert.Single(got.AddedContacts);

        // Alice writes first, using the contact that the request added.
        await alice.SendTextAsync(bobInAlice, "Hello Bob");
        var fromAlice = await bob.ReceiveAsync();
        Assert.Equal("Hello Bob", Assert.Single(fromAlice.Messages).Message.Text);
        Assert.Equal(bobAcc.UserId, bobInAlice.UserId);
    }

    [Fact]
    public async Task PendingContactRequestIsSentLater()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var now = DateTimeOffset.UtcNow;
        var alice = NewMessenger(aliceStore, aliceVault, aliceRelay);
        var bob = NewMessenger(bobStore, bobVault, bobRelay, clock: () => now);
        await bob.EnsureMailboxAsync();

        // Alice has not opened Kestrel yet, so her mailbox is not on the relay.
        var aliceInBob = AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode()), "Alice");
        aliceInBob.ContactRequestPending = true;
        Assert.Equal(0, await bob.SendPendingContactRequestsAsync());
        Assert.True(aliceInBob.ContactRequestPending);
        Assert.Null(aliceInBob.Ratchet);
        // A retry right away waits for the backoff delay.
        Assert.Equal(0, await bob.SendPendingContactRequestsAsync());

        await alice.EnsureMailboxAsync();
        now += TimeSpan.FromSeconds(10);
        Assert.Equal(1, await bob.SendPendingContactRequestsAsync());
        Assert.False(aliceInBob.ContactRequestPending);
        Assert.Equal(new[] { true }, relay.DepositPriority);
        Assert.Equal(0, await bob.SendPendingContactRequestsAsync());

        var got = await alice.ReceiveAsync();
        var bobInAlice = Assert.Single(got.AddedContacts);
        Assert.Equal(bobAcc.UserId, bobInAlice.UserId);
    }

    [Fact]
    public async Task ContactRequestWithBadInviteIsDropped()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        using var _1 = aliceRelay;
        await aliceRelay.CreateMailboxAsync(aliceAcc.MailboxId, aliceAcc.ReadKey);
        var aliceInvite = Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode());
        var bobAcc = AccountFactory.NewAccount("Bob");
        var malloryAcc = AccountFactory.NewAccount("Mallory");

        // A valid invite from another user, not from the sender of the packet.
        await DepositFakeContactRequest(aliceRelay, aliceAcc, bobAcc, aliceInvite,
            Invite.Parse(AccountFactory.MakeInvite(malloryAcc).ToCode()));
        // A changed invite: the signature no longer matches the user ID.
        var broken = Invite.Parse(AccountFactory.MakeInvite(bobAcc).ToCode());
        broken.UserId = aliceAcc.UserId;
        await DepositFakeContactRequest(aliceRelay, aliceAcc, bobAcc, aliceInvite, broken);
        // A contact request with no invite.
        await DepositFakeContactRequest(aliceRelay, aliceAcc, bobAcc, aliceInvite, null);

        var alice = NewMessenger(aliceStore, aliceVault, aliceRelay);
        var got = await alice.ReceiveAsync();
        Assert.Empty(got.Messages);
        Assert.Empty(got.AddedContacts);
        Assert.Empty(aliceStore.Contacts);
    }

    [Fact]
    public async Task PendingContactRequestGoesOutBeforeText()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var alice = NewMessenger(aliceStore, aliceVault, aliceRelay);
        var bob = NewMessenger(bobStore, bobVault, bobRelay);
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();

        // Bob writes to Alice before the contact request went out.
        var aliceInBob = AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode()), "Alice");
        aliceInBob.ContactRequestPending = true;
        await bob.SendTextAsync(aliceInBob, "First message");
        Assert.False(aliceInBob.ContactRequestPending);
        Assert.Equal(2, relay.Deposited.Count);

        // Alice gets the contact request first, then the text in the same fetch.
        var got = await alice.ReceiveAsync();
        var bobInAlice = Assert.Single(got.AddedContacts);
        var msg = Assert.Single(got.Messages);
        Assert.Equal("First message", msg.Message.Text);
        Assert.Equal(bobInAlice.Id, msg.Contact.Id);
        Assert.Equal("Bob", bobInAlice.Name);

        await alice.SendTextAsync(bobInAlice, "Hello Bob");
        var reply = await bob.ReceiveAsync();
        Assert.Equal("Hello Bob", Assert.Single(reply.Messages).Message.Text);
    }

    [Fact]
    public async Task BadPacketsDoNotDropOtherMessages()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var alice = NewMessenger(aliceStore, aliceVault, aliceRelay);
        var bob = NewMessenger(bobStore, bobVault, bobRelay);
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();

        // A PreKey packet with an invalid identity key (all zeros).
        var forged = new byte[4 + 32 + 32 + 4 + 4 + 80];
        forged[0] = (byte)'K';
        forged[1] = (byte)'S';
        forged[2] = Protocol.Version;
        forged[3] = Protocol.TypePreKey;
        Bytes.WriteUInt32BE(forged, 68, bobAcc.PreKeyId);
        Bytes.WriteUInt32BE(forged, 72, bobAcc.OneTimePreKeyId);
        await bobRelay.DepositAsync(bobAcc.MailboxId, forged);

        // A contact request whose invite has a null signature.
        var bobInvite = Invite.Parse(AccountFactory.MakeInvite(bobAcc).ToCode());
        var mallory = AccountFactory.NewAccount("Mallory");
        var badInvite = Invite.Parse(AccountFactory.MakeInvite(mallory).ToCode());
        badInvite.SignedPreKeySig = null!;
        await DepositFakeContactRequest(bobRelay, bobAcc, mallory, bobInvite, badInvite);

        // A normal message in the same batch must still arrive.
        var bobInAlice = AddContact(aliceStore, bobInvite, "Bob");
        AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode()), "Alice");
        await alice.SendTextAsync(bobInAlice, "Still here");
        var got = await bob.ReceiveAsync();
        Assert.Equal("Still here", Assert.Single(got.Messages).Message.Text);
        Assert.Empty(got.AddedContacts);
    }

    [Fact]
    public async Task ReplayedPreKeyPacketIsIgnored()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var alice = NewMessenger(aliceStore, aliceVault, aliceRelay);
        var bob = NewMessenger(bobStore, bobVault, bobRelay);
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();
        var bobInAlice = AddContact(aliceStore, Invite.Parse(AccountFactory.MakeInvite(bobAcc).ToCode()), "Bob");
        AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode()), "Alice");

        await alice.SendTextAsync(bobInAlice, "One time");
        var packet = relay.Deposited.Single();
        var first = await bob.ReceiveAsync();
        Assert.Equal("One time", Assert.Single(first.Messages).Message.Text);
        Assert.NotEqual(1u, bobAcc.OneTimePreKeyId);

        await bobRelay.DepositAsync(bobAcc.MailboxId, packet);
        var second = await bob.ReceiveAsync();
        Assert.Empty(second.Messages);
        Assert.Single(bobStore.Contacts[0].Messages);
    }

    [Fact]
    public void Replay_hashes_drop_together_with_their_one_time_prekey()
    {
        var account = AccountFactory.NewAccount("Bob");
        AccountFactory.ConsumeOneTimePreKey(account, account.OneTimePreKeyId);
        var oldId = account.OldOneTimePreKeys.Last().Id;
        AccountFactory.RecordSeenPreKey(account, oldId, "first");
        for (int i = 0; i < AccountFactory.MaxSeenPerOneTimePreKey; i++)
            AccountFactory.RecordSeenPreKey(account, oldId, "h" + i);

        // The old key and all its hashes are gone together. No replay can pass.
        Assert.Null(AccountFactory.FindOneTimePreKey(account, oldId));
        Assert.DoesNotContain(account.OldOneTimePreKeys, k => k.Id == oldId);
        Assert.False(AccountFactory.HasSeenPreKey(account, oldId, "first"));
        Assert.DoesNotContain(account.SeenPreKeys, s => s.OneTimePreKeyId == oldId);

        // Rotation also trims the oldest old key and its hashes together.
        var keep = account.OneTimePreKeyId;
        AccountFactory.RecordSeenPreKey(account, keep, "keep");
        for (int i = 0; i <= AccountFactory.MaxOldOneTimePreKeys; i++)
        {
            AccountFactory.RecordSeenPreKey(account, account.OneTimePreKeyId, "r" + i);
            AccountFactory.ConsumeOneTimePreKey(account, account.OneTimePreKeyId);
        }
        Assert.Null(AccountFactory.FindOneTimePreKey(account, keep));
        Assert.False(AccountFactory.HasSeenPreKey(account, keep, "keep"));
        var lastOld = account.OldOneTimePreKeys.Last();
        Assert.True(AccountFactory.HasSeenPreKey(account, lastOld.Id, "r" + AccountFactory.MaxOldOneTimePreKeys));
    }

    [Fact]
    public async Task OldInviteStillWorksAfterOneTimePreKeyRotation()
    {
        using var relay = new FakeRelay();
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        var (carolAcc, carolStore, carolVault, carolRelay) = NewUser("Carol", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        using var _3 = carolRelay;
        var alice = NewMessenger(aliceStore, aliceVault, aliceRelay);
        var bob = NewMessenger(bobStore, bobVault, bobRelay);
        var carol = NewMessenger(carolStore, carolVault, carolRelay);
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();
        await carol.EnsureMailboxAsync();

        // Bob gives the same old invite to Alice and Carol.
        var oldBobInvite = Invite.Parse(AccountFactory.MakeInvite(bobAcc).ToCode());
        var bobInAlice = AddContact(aliceStore, oldBobInvite, "Bob");
        var bobInCarol = AddContact(carolStore, oldBobInvite, "Bob");
        AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode()), "Alice");
        AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(carolAcc).ToCode()), "Carol");

        await alice.SendTextAsync(bobInAlice, "From Alice");
        var gotAlice = await bob.ReceiveAsync();
        Assert.Equal("From Alice", Assert.Single(gotAlice.Messages).Message.Text);
        Assert.NotEqual(oldBobInvite.OneTimePreKeyId, bobAcc.OneTimePreKeyId);
        var newInvite = AccountFactory.MakeInvite(bobAcc);
        Assert.NotEqual(oldBobInvite.OneTimePreKey, newInvite.OneTimePreKey);
        Assert.NotEqual(oldBobInvite.OneTimePreKeyId, newInvite.OneTimePreKeyId);

        // Carol still uses the old invite code and can start a chat.
        await carol.SendTextAsync(bobInCarol, "From Carol");
        var gotCarol = await bob.ReceiveAsync();
        Assert.Equal("From Carol", Assert.Single(gotCarol.Messages).Message.Text);
    }

    private static async Task DepositFakeContactRequest(RelayClient aliceRelay, AccountData aliceAcc,
        AccountData sender, Invite aliceInvite, Invite? carriedInvite)
    {
        var (x3dh, _) = X3dh.Initiate(
            Bytes.HexToBytes(sender.EdSecret), Bytes.HexToBytes(sender.UserId), aliceInvite);
        var state = DoubleRatchet.InitInitiator(x3dh, Bytes.HexToBytes(aliceInvite.SignedPreKey));
        var envelope = Protocol.EncodeEnvelope(new ChatEnvelope { Type = "contact_request", Invite = carriedInvite });
        var (_, ratchetPacket) = DoubleRatchet.Encrypt(state, envelope);
        var packet = Protocol.BuildPreKeyPacket(x3dh, ratchetPacket);
        await aliceRelay.DepositAsync(aliceAcc.MailboxId, packet);
    }

    [Fact]
    public async Task ReceiveReportsProgressAndFullBatches()
    {
        using var relay = new FakeRelay { FetchBatchSize = Messenger.MaxPacketsPerFetch };
        var (aliceAcc, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobAcc, bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var alice = NewMessenger(aliceStore, aliceVault, aliceRelay);
        var bob = NewMessenger(bobStore, bobVault, bobRelay);
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();
        var bobInAlice = AddContact(aliceStore, Invite.Parse(AccountFactory.MakeInvite(bobAcc).ToCode()), "Bob");
        AddContact(bobStore, Invite.Parse(AccountFactory.MakeInvite(aliceAcc).ToCode()), "Alice");

        for (var i = 0; i < 10; i++) await alice.SendTextAsync(bobInAlice, "msg " + i);

        var progress = new List<ReceiveProgress>();
        var first = await bob.ReceiveAsync(progress: progress.Add);
        Assert.Equal(8, first.PacketsReceived);
        Assert.Equal(8, first.PacketsProcessed);
        Assert.True(first.BatchFull);
        Assert.Equal(8, first.Messages.Count);
        Assert.Equal(ReceivePhase.Fetching, progress[0].Phase);
        Assert.Contains(progress, p => p.Phase == ReceivePhase.Processing &&
            p.BatchCount == 8 && p.Processed == 8 && p.Messages == 8);

        var second = await bob.ReceiveAsync();
        Assert.Equal(2, second.PacketsReceived);
        Assert.False(second.BatchFull);
        Assert.Equal(2, second.Messages.Count);
        Assert.Equal("msg 0", first.Messages[0].Message.Text);
        Assert.Equal("msg 9", second.Messages[1].Message.Text);
    }

    [Fact]
    public async Task HeartbeatMakesOwnerOnline()
    {
        using var relay = new FakeRelay();
        var (_, aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        using var _1 = aliceRelay;
        var alice = new Messenger(aliceStore, aliceRelay, () => aliceVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(aliceStore)));
        await alice.EnsureMailboxAsync();
        var bobInAlice = AddContact(aliceStore, Invite.Parse(AccountFactory.MakeInvite(AccountFactory.NewAccount("Bob")).ToCode()), "Bob");

        // Bob's mailbox does not exist on the relay, so status is unknown.
        Assert.Null(await alice.IsOnlineAsync(bobInAlice));

        // Alice's own mailbox is online after a heartbeat.
        await alice.HeartbeatAsync();
        await Assert.ThrowsAsync<RelayException>(() => aliceRelay.FetchAsync(aliceStore.Account!.MailboxId, new string('0', 64)));
        var (online, lastSeen) = await aliceRelay.StatusAsync(aliceStore.Account!.MailboxId);
        Assert.True(online);
        Assert.NotNull(lastSeen);
    }

    [Fact]
    public void HeartbeatDelayHasJitter()
    {
        var rng = new Random(1234);
        var min = TimeSpan.MaxValue;
        var max = TimeSpan.MinValue;
        for (int i = 0; i < 200; i++)
        {
            var d = HeartbeatSchedule.NextDelay(rng);
            Assert.InRange(d.TotalSeconds, 60 * 0.85, 60 * 1.15);
            if (d < min) min = d;
            if (d > max) max = d;
        }
        Assert.True(max - min > TimeSpan.FromSeconds(10));
    }
}
