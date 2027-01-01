using System.Text;
using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;
using Xunit;

namespace Kestrel.Core.Tests;

public class AvatarLimitsTests
{
    [Fact]
    public void CommonImageHeadersAreAccepted()
    {
        Assert.True(AvatarLimits.IsValidImage(new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 }));
        Assert.True(AvatarLimits.IsValidImage(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1 }));
        Assert.True(AvatarLimits.IsValidImage(Encoding.ASCII.GetBytes("GIF89a....")));
        Assert.True(AvatarLimits.IsValidImage(Encoding.ASCII.GetBytes("RIFF\0\0\0\0WEBP....")));
        Assert.True(AvatarLimits.IsValidImage(Encoding.ASCII.GetBytes("BM....")));
        Assert.True(AvatarLimits.IsValidImage(new byte[] { (byte)'I', (byte)'I', 0x2A, 0x00 }));
    }

    [Fact]
    public void BadOrOversizeImagesAreRejected()
    {
        Assert.False(AvatarLimits.IsValidImage(null));
        Assert.False(AvatarLimits.IsValidImage(Array.Empty<byte>()));
        Assert.False(AvatarLimits.IsValidImage(Encoding.ASCII.GetBytes("not an image")));
        var big = new byte[AvatarLimits.MaxBytes + 1];
        big[0] = 0xFF; big[1] = 0xD8; big[2] = 0xFF;
        Assert.False(AvatarLimits.IsValidImage(big));
        var edge = new byte[AvatarLimits.MaxBytes];
        edge[0] = 0xFF; edge[1] = 0xD8; edge[2] = 0xFF;
        Assert.True(AvatarLimits.IsValidImage(edge));
    }

    [Fact]
    public void MediaInUseCoversOwnAvatarContactAvatarAndMessages()
    {
        var store = new StoreData { Account = AccountFactory.NewAccount("Alice") };
        store.Account!.AvatarId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var contact = Contact.FromInvite(AccountFactory.MakeInvite(AccountFactory.NewAccount("Bob")), "Bob");
        contact.AvatarId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        contact.Messages.Add(new ChatMessage { Kind = "image", MediaId = "cccccccccccccccccccccccccccccccc" });
        store.Contacts.Add(contact);
        Assert.True(store.IsMediaUsed(store.Account.AvatarId));
        Assert.True(store.IsMediaUsed(contact.AvatarId));
        Assert.True(store.IsMediaUsed(contact.Messages[0].MediaId));
        Assert.False(store.IsMediaUsed("dddddddddddddddddddddddddddddddd"));
        Assert.False(store.IsMediaUsed(""));
        Assert.False(store.IsMediaUsed(null));
    }
}

public class ProfileAvatarTests
{
    private sealed class TestUser : IDisposable
    {
        public AccountData Account = null!;
        public StoreData Store = null!;
        public Vault Vault = null!;
        public RelayClient Relay = null!;
        public MediaStore Media = null!;
        public Messenger Messenger = null!;
        public string Dir = "";

        public void Dispose()
        {
            Vault.Lock();
            Relay.Dispose();
            try { Directory.Delete(Dir, true); } catch { /* best effort */ }
        }
    }

    private static TestUser NewUser(string name, string relayUrl, Func<DateTimeOffset>? clock = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "kestrel-avatar-tests-" + Guid.NewGuid().ToString("N"));
        var vault = new Vault(Path.Combine(dir, "kestrel.vault"));
        vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
        var account = AccountFactory.NewAccount(name);
        var store = new StoreData { Account = account };
        vault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(store));
        var relay = new RelayClient(relayUrl);
        var media = new MediaStore(dir, account.ReadKey);
        var messenger = new Messenger(store, relay,
            () => vault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(store)), media, clock);
        return new TestUser
        {
            Account = account,
            Store = store,
            Vault = vault,
            Relay = relay,
            Media = media,
            Messenger = messenger,
            Dir = dir,
        };
    }

    private static Contact AddContact(StoreData store, Invite invite, string name)
    {
        var c = Contact.FromInvite(invite, name);
        c.ProfilePending = false;
        store.Contacts.Add(c);
        return c;
    }

    private static byte[] FakeJpeg(int seed, int size = 1500)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        data[0] = 0xFF; data[1] = 0xD8; data[2] = 0xFF;
        return data;
    }

    [Fact]
    public async Task ProfileAvatarIsSentUpdatedAndRemoved()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();

        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        // Alice sets a profile picture and sends it to Bob.
        var first = FakeJpeg(1);
        var firstId = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(firstId, first);
        alice.Account.AvatarId = firstId;
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.False(bobInAlice.ProfilePending);
        Assert.Equal(new[] { true }, relay.DepositPriority);

        // Bob's mailbox gets the profile picture, but no chat message.
        var got = await bob.Messenger.ReceiveAsync();
        Assert.Empty(got.Messages);
        var aliceInBob = Assert.Single(bob.Store.Contacts);
        Assert.NotEmpty(aliceInBob.AvatarId);
        Assert.Equal(firstId, aliceInBob.AvatarVersion);
        Assert.Equal(first, bob.Media.Read(aliceInBob.AvatarId));

        // The relay holds only sealed bytes.
        foreach (var packet in relay.Deposited)
            Assert.DoesNotContain("FFD8", Bytes.BytesToHex(packet));

        // The chat still works after the profile update.
        await bob.Messenger.SendTextAsync(aliceInBob, "Nice picture");
        var reply = await alice.Messenger.ReceiveAsync();
        Assert.Equal("Nice picture", Assert.Single(reply.Messages).Message.Text);

        // Alice changes the picture. Bob's old sealed avatar file is removed.
        var oldBobAvatar = aliceInBob.AvatarId;
        var second = FakeJpeg(2, 1700);
        var secondId = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(secondId, second);
        alice.Account.AvatarId = secondId;
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        Assert.Equal(secondId, aliceInBob.AvatarVersion);
        Assert.Equal(second, bob.Media.Read(aliceInBob.AvatarId));
        Assert.False(bob.Media.Exists(oldBobAvatar));

        // Alice removes the picture. Bob clears it and removes the sealed file.
        var currentBobAvatar = aliceInBob.AvatarId;
        alice.Account.AvatarId = "";
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        Assert.Equal("", aliceInBob.AvatarId);
        Assert.Equal("", aliceInBob.AvatarVersion);
        Assert.False(bob.Media.Exists(currentBobAvatar));
    }

    [Fact]
    public async Task ProfileGoesAfterTheContactRequest()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();

        // Bob added Alice. Alice does not know Bob yet.
        var aliceInBob = Contact.FromInvite(Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");
        aliceInBob.ContactRequestPending = true;
        bob.Store.Contacts.Add(aliceInBob);
        var avatar = FakeJpeg(3);
        var avatarId = Bytes.BytesToHex(Bytes.Random(16));
        bob.Media.Save(avatarId, avatar);
        bob.Account.AvatarId = avatarId;

        // The invite goes first, then the profile picture.
        Assert.Equal(1, await bob.Messenger.SendPendingProfilesAsync());
        Assert.Equal(2, relay.Deposited.Count);
        Assert.False(aliceInBob.ContactRequestPending);
        Assert.False(aliceInBob.ProfilePending);

        // Alice adds Bob from the request and gets his picture. No chat message is added.
        var got = await alice.Messenger.ReceiveAsync();
        Assert.Empty(got.Messages);
        var bobInAlice = Assert.Single(got.AddedContacts);
        Assert.Equal(avatarId, bobInAlice.AvatarVersion);
        Assert.Equal(avatar, alice.Media.Read(bobInAlice.AvatarId));
        Assert.True(bobInAlice.ProfilePending); // Alice's own profile now waits to go to Bob.

        // Alice sends her profile. Bob gets it with no chat message.
        var aliceAvatar = FakeJpeg(4);
        var aliceAvatarId = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(aliceAvatarId, aliceAvatar);
        alice.Account.AvatarId = aliceAvatarId;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        Assert.Equal(aliceAvatarId, aliceInBob.AvatarVersion);
        Assert.Equal(aliceAvatar, bob.Media.Read(aliceInBob.AvatarId));
    }

    [Fact]
    public async Task FailedProfileSendRetriesAfterBackoff()
    {
        using var relay = new FakeRelay();
        var now = DateTimeOffset.UtcNow;
        using var alice = NewUser("Alice", relay.BaseUrl, () => now);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        // Bob has not opened Kestrel yet, so his mailbox is not on the relay.
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        var aliceInBob = AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");
        var avatar = FakeJpeg(5);
        var avatarId = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(avatarId, avatar);
        alice.Account.AvatarId = avatarId;
        bobInAlice.ProfilePending = true;

        Assert.Equal(0, await alice.Messenger.SendPendingProfilesAsync());
        Assert.True(bobInAlice.ProfilePending);
        Assert.Empty(relay.Deposited);
        // A retry right away waits for the backoff delay.
        Assert.Equal(0, await alice.Messenger.SendPendingProfilesAsync());

        await bob.Messenger.EnsureMailboxAsync();
        now += TimeSpan.FromSeconds(10);
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.False(bobInAlice.ProfilePending);
        Assert.NotEmpty(relay.Deposited);

        var got = await bob.Messenger.ReceiveAsync();
        Assert.Empty(got.Messages);
        Assert.Equal(avatarId, aliceInBob.AvatarVersion);
        Assert.Equal(avatar, bob.Media.Read(aliceInBob.AvatarId));
    }

    [Fact]
    public async Task ProfileRevisionChangesThroughCoreProfileFlow()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        var aliceInBob = AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");
        Assert.Equal(0, alice.Account.ProfileRevision);

        // Set a picture through the Core profile update path.
        var first = FakeJpeg(11);
        var firstId = alice.Store.SetOwnAvatar(alice.Media, first);
        Assert.Equal(1, alice.Account.ProfileRevision);
        Assert.Equal(firstId, alice.Account.AvatarId);
        Assert.True(bobInAlice.ProfilePending);
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.False(bobInAlice.ProfilePending);
        await bob.Messenger.ReceiveAsync();
        Assert.Equal(firstId, aliceInBob.AvatarVersion);
        Assert.Equal(1, aliceInBob.AvatarRevision);
        Assert.Equal(first, bob.Media.Read(aliceInBob.AvatarId));

        // Replace the picture through the same path.
        var second = FakeJpeg(12);
        var secondId = alice.Store.SetOwnAvatar(alice.Media, second);
        Assert.Equal(2, alice.Account.ProfileRevision);
        Assert.NotEqual(firstId, secondId);
        Assert.False(alice.Media.Exists(firstId));
        Assert.True(bobInAlice.ProfilePending);
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        await bob.Messenger.ReceiveAsync();
        Assert.Equal(secondId, aliceInBob.AvatarVersion);
        Assert.Equal(2, aliceInBob.AvatarRevision);
        Assert.Equal(second, bob.Media.Read(aliceInBob.AvatarId));

        // Remove the picture through the Core removal path.
        Assert.True(alice.Store.RemoveOwnAvatar(alice.Media));
        Assert.Equal(3, alice.Account.ProfileRevision);
        Assert.Equal("", alice.Account.AvatarId);
        Assert.False(alice.Media.Exists(secondId));
        Assert.True(bobInAlice.ProfilePending);
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        await bob.Messenger.ReceiveAsync();
        Assert.Equal("", aliceInBob.AvatarId);
        Assert.Equal("", aliceInBob.AvatarVersion);
        Assert.Equal(3, aliceInBob.AvatarRevision);

        // Removing an empty picture changes nothing.
        Assert.False(alice.Store.RemoveOwnAvatar(alice.Media));
        Assert.Equal(3, alice.Account.ProfileRevision);

        // Removing the own picture link in the Gallery also bumps the revision
        // and marks contacts to get the update.
        var thirdId = alice.Store.SetOwnAvatar(alice.Media, FakeJpeg(13));
        Assert.Equal(4, alice.Account.ProfileRevision);
        var removed = alice.Store.RemoveMediaReferences(thirdId);
        Assert.True(removed.OwnAvatar);
        Assert.Equal(5, alice.Account.ProfileRevision);
        Assert.Equal("", alice.Account.AvatarId);
        Assert.True(bobInAlice.ProfilePending);
    }

    [Fact]
    public async Task StaleProfileUpdateDoesNotRemoveNewerAvatar()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        var aliceInBob = AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var avatar = FakeJpeg(6);
        var avatarId = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(avatarId, avatar);
        alice.Account.AvatarId = avatarId;
        alice.Account.ProfileRevision = 1;
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        Assert.Equal(avatarId, aliceInBob.AvatarVersion);
        Assert.Equal(1, aliceInBob.AvatarRevision);
        var savedId = aliceInBob.AvatarId;

        // An older empty profile update arrives late. The newer picture stays.
        alice.Account.AvatarId = "";
        alice.Account.ProfileRevision = 0;
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        Assert.Equal(avatarId, aliceInBob.AvatarVersion);
        Assert.Equal(savedId, aliceInBob.AvatarId);
        Assert.Equal(avatar, bob.Media.Read(savedId));

        // A newer empty profile update removes the picture.
        alice.Account.ProfileRevision = 2;
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        Assert.Equal("", aliceInBob.AvatarId);
        Assert.Equal("", aliceInBob.AvatarVersion);
        Assert.Equal(2, aliceInBob.AvatarRevision);
        Assert.False(bob.Media.Exists(savedId));
    }

    [Fact]
    public async Task MissingAvatarIsRequestedAndRestored()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        var aliceInBob = AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        // Alice has a picture. Bob lost his local copy, as after the old bug.
        var avatar = FakeJpeg(9);
        var avatarId = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(avatarId, avatar);
        alice.Account.AvatarId = avatarId;
        alice.Account.ProfileRevision = 1;
        Assert.Equal("", aliceInBob.AvatarId);
        Assert.Equal(0, aliceInBob.AvatarRevision);

        Assert.Equal(1, await bob.Messenger.SendMissingProfileRequestsAsync());
        Assert.Equal(0, await bob.Messenger.SendMissingProfileRequestsAsync());
        Assert.Empty((await alice.Messenger.ReceiveAsync()).Messages);
        Assert.True(bobInAlice.ProfilePending);
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.False(bobInAlice.ProfilePending);
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        Assert.Equal(avatarId, aliceInBob.AvatarVersion);
        Assert.Equal(1, aliceInBob.AvatarRevision);
        Assert.Equal(avatar, bob.Media.Read(aliceInBob.AvatarId));
    }

    [Fact]
    public async Task PictureRemovalIsNotUndoneByProfileRequest()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        var aliceInBob = AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var avatar = FakeJpeg(10);
        var avatarId = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(avatarId, avatar);
        alice.Account.AvatarId = avatarId;
        alice.Account.ProfileRevision = 1;
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        await bob.Messenger.ReceiveAsync();

        // Alice removes her picture with a newer revision.
        alice.Account.AvatarId = "";
        alice.Account.ProfileRevision = 2;
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        await bob.Messenger.ReceiveAsync();
        Assert.Equal("", aliceInBob.AvatarId);
        Assert.Equal(2, aliceInBob.AvatarRevision);

        // Bob does not ask for a picture after the recorded removal.
        Assert.Equal(0, await bob.Messenger.SendMissingProfileRequestsAsync());
    }

    [Fact]
    public async Task SameProfileRepairsDamagedLocalAvatar()
    {
        using var relay = new FakeRelay();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        using var alice = NewUser("Alice", relay.BaseUrl, () => now);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        var aliceInBob = AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var avatar = FakeJpeg(7);
        var avatarId = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(avatarId, avatar);
        alice.Account.AvatarId = avatarId;
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        await bob.Messenger.ReceiveAsync();
        var damagedId = aliceInBob.AvatarId;
        Assert.NotEmpty(damagedId);

        // Damage the local copy, then get the same profile picture again.
        bob.Media.Save(damagedId, Encoding.UTF8.GetBytes("damaged local avatar"));
        now += TimeSpan.FromSeconds(10);
        bobInAlice.ProfilePending = true;
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        Assert.Equal(avatarId, aliceInBob.AvatarVersion);
        Assert.NotEqual(damagedId, aliceInBob.AvatarId);
        Assert.Equal(avatar, bob.Media.Read(aliceInBob.AvatarId));
        Assert.False(bob.Media.Exists(damagedId));
    }

    [Fact]
    public async Task TransientAvatarReadKeepsOwnAvatarAndRetries()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var relay = new FakeRelay();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        using var alice = NewUser("Alice", relay.BaseUrl, () => now);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        var aliceInBob = AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var avatar = FakeJpeg(8);
        var avatarId = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(avatarId, avatar);
        alice.Account.AvatarId = avatarId;
        bobInAlice.ProfilePending = true;

        var path = Path.Combine(alice.Dir, "media", avatarId + ".kmedia");
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(0, await alice.Messenger.SendPendingProfilesAsync());
            Assert.Equal(avatarId, alice.Account.AvatarId);
            Assert.True(bobInAlice.ProfilePending);
            Assert.Empty(relay.Deposited);
        }

        now += TimeSpan.FromSeconds(10);
        Assert.Equal(1, await alice.Messenger.SendPendingProfilesAsync());
        Assert.Equal(avatarId, alice.Account.AvatarId);
        Assert.False(bobInAlice.ProfilePending);
        await bob.Messenger.ReceiveAsync();
        Assert.Equal(avatarId, aliceInBob.AvatarVersion);
        Assert.Equal(avatar, bob.Media.Read(aliceInBob.AvatarId));
    }

    [Fact]
    public async Task InvalidOwnAvatarIsClearedInsteadOfSent()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        using var carol = NewUser("Carol", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        await carol.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        var carolInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(carol.Account).ToCode()), "Carol");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");
        AddContact(carol.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var id = Bytes.BytesToHex(Bytes.Random(16));
        alice.Media.Save(id, Encoding.UTF8.GetBytes("this is not an image"));
        alice.Account.AvatarId = id;
        bobInAlice.ProfilePending = true;
        Assert.False(carolInAlice.ProfilePending);
        Assert.Equal(2, await alice.Messenger.SendPendingProfilesAsync());
        Assert.Equal("", alice.Account.AvatarId);
        Assert.Equal(1, alice.Account.ProfileRevision);
        Assert.False(bobInAlice.ProfilePending);
        Assert.False(carolInAlice.ProfilePending);

        await bob.Messenger.ReceiveAsync();
        await carol.Messenger.ReceiveAsync();
        Assert.Equal("", bob.Store.Contacts[0].AvatarId);
        Assert.Equal("", carol.Store.Contacts[0].AvatarId);
        Assert.Equal(1, bob.Store.Contacts[0].AvatarRevision);
        Assert.Equal(1, carol.Store.Contacts[0].AvatarRevision);
    }
}

public class PresenceTests
{
    private static (StoreData Store, Vault Vault, RelayClient Relay) NewUser(string name, string relayUrl)
    {
        var path = Path.Combine(Path.GetTempPath(), "kestrel-presence-tests-" + Guid.NewGuid().ToString("N"), "kestrel.vault");
        var vault = new Vault(path);
        vault.Create("pass", Bytes.Random(32), memoryKb: 4096, iterations: 1);
        var store = new StoreData { Account = AccountFactory.NewAccount(name) };
        vault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(store));
        return (store, vault, new RelayClient(relayUrl));
    }

    [Fact]
    public async Task PresenceShowsOnlineThenLastSeen()
    {
        using var relay = new FakeRelay();
        var (aliceStore, aliceVault, aliceRelay) = NewUser("Alice", relay.BaseUrl);
        var (bobStore, bobVault, bobRelay) = NewUser("Bob", relay.BaseUrl);
        using var _1 = aliceRelay;
        using var _2 = bobRelay;
        var alice = new Messenger(aliceStore, aliceRelay, () => aliceVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(aliceStore)));
        var bob = new Messenger(bobStore, bobRelay, () => bobVault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(bobStore)));
        await alice.EnsureMailboxAsync();
        await bob.EnsureMailboxAsync();

        var bobInvite = Invite.Parse(AccountFactory.MakeInvite(bobStore.Account!).ToCode());
        var bobInAlice = Contact.FromInvite(bobInvite, "Bob");
        aliceStore.Contacts.Add(bobInAlice);
        var unknown = Contact.FromInvite(Invite.Parse(AccountFactory.MakeInvite(AccountFactory.NewAccount("Eve")).ToCode()), "Eve");
        Assert.Null(await alice.GetPresenceAsync(unknown));

        // Bob has not sent a heartbeat yet.
        var before = await alice.GetPresenceAsync(bobInAlice);
        Assert.NotNull(before);
        Assert.False(before!.Online);
        Assert.Null(before.LastSeen);

        // Bob's heartbeat makes him online.
        await bob.HeartbeatAsync();
        var online = await alice.GetPresenceAsync(bobInAlice);
        Assert.NotNull(online);
        Assert.True(online!.Online);
        Assert.NotNull(online.LastSeen);
        Assert.True(await alice.IsOnlineAsync(bobInAlice));

        // An old heartbeat is offline with the last seen time.
        var old = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds();
        relay.SetLastSeen(bobStore.Account!.MailboxId, old);
        var offline = await alice.GetPresenceAsync(bobInAlice);
        Assert.NotNull(offline);
        Assert.False(offline!.Online);
        Assert.Equal(old, offline.LastSeen);
        Assert.False(await alice.IsOnlineAsync(bobInAlice));
    }
}
