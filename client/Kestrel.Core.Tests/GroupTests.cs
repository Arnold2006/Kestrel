using System.Text;
using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;
using Xunit;

namespace Kestrel.Core.Tests;

public class GroupTests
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

    private sealed class GroupSetup : IDisposable
    {
        public required FakeRelay Relay { get; init; }
        public required TestUser Alice { get; init; }
        public required TestUser Bob { get; init; }
        public required TestUser Cara { get; init; }
        public required Contact BobInAlice { get; init; }
        public required Contact CaraInAlice { get; init; }
        public required Group Group { get; init; }

        public void Dispose()
        {
            Alice.Dispose();
            Bob.Dispose();
            Cara.Dispose();
            Relay.Dispose();
        }
    }

    private static TestUser NewUser(string name, string relayUrl, Func<DateTimeOffset>? clock = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "kestrel-group-tests-" + Guid.NewGuid().ToString("N"));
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

    private static Contact AddContact(StoreData store, AccountData account, string name, bool pending = false)
    {
        var contact = Contact.FromInvite(AccountFactory.MakeInvite(account), name);
        contact.ProfilePending = false;
        contact.ContactRequestPending = pending;
        store.Contacts.Add(contact);
        return contact;
    }

    private static byte[] FakeJpeg(int seed, int size = 2048)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        data[0] = 0xFF; data[1] = 0xD8; data[2] = 0xFF;
        return data;
    }

    private static async Task<GroupSetup> MakeGroupAsync()
    {
        var relay = new FakeRelay();
        TestUser? alice = null, bob = null, cara = null;
        try
        {
            alice = NewUser("Alice", relay.BaseUrl);
            bob = NewUser("Bob", relay.BaseUrl);
            cara = NewUser("Cara", relay.BaseUrl);
            await alice.Messenger.EnsureMailboxAsync();
            await bob.Messenger.EnsureMailboxAsync();
            await cara.Messenger.EnsureMailboxAsync();

            // Alice has Bob and Cara as contacts. Bob and Cara have Alice.
            var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");
            var caraInAlice = AddContact(alice.Store, cara.Account, "Cara");
            AddContact(bob.Store, alice.Account, "Alice");
            AddContact(cara.Store, alice.Account, "Alice");

            var group = alice.Messenger.CreateGroup("Friends", new[] { bobInAlice, caraInAlice });
            Assert.Equal(2, await alice.Messenger.SendPendingGroupInvitesAsync());
            Assert.Equal(new[] { true, true }, relay.DepositPriority);

            var bobGot = await bob.Messenger.ReceiveAsync();
            var caraGot = await cara.Messenger.ReceiveAsync();
            var bobInvite = Assert.Single(bobGot.AddedGroupInvites);
            var caraInvite = Assert.Single(caraGot.AddedGroupInvites);
            Assert.Empty(bobGot.Messages);
            Assert.Empty(caraGot.Messages);
            // An invite does not add the group. The user must accept it first.
            Assert.Empty(bob.Store.Groups);
            Assert.Empty(cara.Store.Groups);
            Assert.Equal("Friends", bobInvite.GroupName);
            Assert.Equal("Alice", bobInvite.CreatorName);
            Assert.Equal(3, bobInvite.Members.Count);
            Assert.True(bob.Store.Contacts.Single(c => c.UserId == cara.Account.UserId).GroupOnly);
            Assert.NotNull(Group.AcceptInvite(bob.Store, bobInvite.GroupId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            Assert.NotNull(Group.AcceptInvite(cara.Store, caraInvite.GroupId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            Assert.Empty(bob.Store.GroupInvites);
            Assert.Empty(cara.Store.GroupInvites);

            return new GroupSetup
            {
                Relay = relay,
                Alice = alice,
                Bob = bob,
                Cara = cara,
                BobInAlice = bobInAlice,
                CaraInAlice = caraInAlice,
                Group = group,
            };
        }
        catch
        {
            alice?.Dispose();
            bob?.Dispose();
            cara?.Dispose();
            relay.Dispose();
            throw;
        }
    }

    [Fact]
    public void CreateGroupValidatesNameAndMembers()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");

        Assert.Throws<ArgumentException>(() => alice.Messenger.CreateGroup("  ", new[] { bobInAlice }));
        Assert.Throws<ArgumentException>(() => alice.Messenger.CreateGroup("Friends", Array.Empty<Contact>()));
        Assert.Throws<ArgumentException>(() => alice.Messenger.CreateGroup("Friends", new[] { bobInAlice, bobInAlice }));
        Assert.Empty(alice.Store.Groups);

        var group = alice.Messenger.CreateGroup("  Friends  ", new[] { bobInAlice });
        Assert.Equal("Friends", group.Name);
        Assert.Equal(2, group.Members.Count);
        Assert.Single(alice.Store.Groups);
        Assert.Equal(alice.Account.UserId.ToLowerInvariant(), group.CreatorUserId);
        Assert.Equal(alice.Account.UserId.ToLowerInvariant(), group.Members[0].UserId);
        Assert.Equal(new[] { bob.Account.UserId.ToLowerInvariant() }, group.PendingInvites);

        // A group holds the owner plus up to 49 contacts.
        using var many = NewUser("Many", relay.BaseUrl);
        var contacts = new List<Contact>();
        for (int i = 0; i < Group.MaxMembers; i++)
        {
            var account = AccountFactory.NewAccount("C" + i);
            contacts.Add(AddContact(many.Store, account, "C" + i));
        }
        Assert.Throws<ArgumentException>(() => many.Messenger.CreateGroup("Too many", contacts));
        var big = many.Messenger.CreateGroup("Max", contacts.Take(Group.MaxMembers - 1).ToList());
        Assert.Equal(Group.MaxMembers, big.Members.Count);

        // Hidden group members cannot be chosen as direct contacts.
        var hidden = Contact.FromInvite(AccountFactory.MakeInvite(AccountFactory.NewAccount("Hidden")), "Hidden");
        hidden.GroupOnly = true;
        Assert.Throws<ArgumentException>(() => alice.Messenger.CreateGroup("Hidden", new[] { hidden }));
    }

    [Fact]
    public async Task GroupInviteAndTextReachAllMembers()
    {
        using var s = await MakeGroupAsync();
        var aliceGroup = s.Group;
        Assert.Empty(aliceGroup.PendingInvites);
        Assert.Equal(3, aliceGroup.Members.Count);

        var bobGroup = Assert.Single(s.Bob.Store.Groups);
        Assert.Equal(aliceGroup.Id, bobGroup.Id);
        Assert.Equal("Friends", bobGroup.Name);
        Assert.Equal(3, bobGroup.Members.Count);
        Assert.Equal(s.Alice.Account.UserId.ToLowerInvariant(), bobGroup.CreatorUserId);
        Assert.Empty(bobGroup.PendingInvites);
        Assert.Empty(bobGroup.Messages);

        // Bob stores Cara as a hidden group member, and Cara stores Bob the same way.
        var bobCara = s.Bob.Store.Contacts.Single(c => c.UserId == s.Cara.Account.UserId);
        Assert.True(bobCara.GroupOnly);
        Assert.False(bobCara.ProfilePending);
        var caraBob = s.Cara.Store.Contacts.Single(c => c.UserId == s.Bob.Account.UserId);
        Assert.True(caraBob.GroupOnly);
        Assert.False(s.Bob.Store.Contacts.Single(c => c.UserId == s.Alice.Account.UserId).GroupOnly);

        // Alice writes to the group. Bob and Cara each get one sealed copy.
        s.Relay.DepositPriority.Clear();
        var result = await s.Alice.Messenger.SendGroupTextAsync(aliceGroup, "Hi all");
        Assert.Equal(new[] { true, true }, s.Relay.DepositPriority);
        Assert.Equal(2, result.Sent);
        Assert.Equal(2, result.Total);
        Assert.True(result.Message.FromMe);
        Assert.Equal("Hi all", result.Message.Text);
        var aliceMessage = Assert.Single(aliceGroup.Messages);
        Assert.Equal("Hi all", aliceMessage.Text);

        var bobGot = await s.Bob.Messenger.ReceiveAsync();
        Assert.Empty(bobGot.Messages);
        var bobReceived = Assert.Single(bobGot.GroupMessages);
        Assert.Equal("Hi all", bobReceived.Message.Text);
        Assert.False(bobReceived.Message.FromMe);
        Assert.Equal(s.Alice.Account.UserId.ToLowerInvariant(), bobReceived.Message.FromUserId);
        Assert.Equal("Alice", bobReceived.Message.SenderName);
        Assert.Equal(bobGroup.Id, bobReceived.Group.Id);
        Assert.Single(bobGroup.Messages);

        var caraGot = await s.Cara.Messenger.ReceiveAsync();
        Assert.Empty(caraGot.Messages);
        var caraReceived = Assert.Single(caraGot.GroupMessages);
        Assert.Equal("Hi all", caraReceived.Message.Text);
        Assert.Equal("Alice", caraReceived.Message.SenderName);

        // Bob answers. Alice and Cara get it, and the sender name is Bob.
        var bobReply = await s.Bob.Messenger.SendGroupTextAsync(bobGroup, "Hello from Bob");
        Assert.Equal(2, bobReply.Sent);
        Assert.Equal(2, bobReply.Total);
        var aliceGot = await s.Alice.Messenger.ReceiveAsync();
        Assert.Empty(aliceGot.Messages);
        var aliceReceived = Assert.Single(aliceGot.GroupMessages);
        Assert.Equal("Hello from Bob", aliceReceived.Message.Text);
        Assert.Equal("Bob", aliceReceived.Message.SenderName);
        Assert.Equal(2, aliceGroup.Messages.Count);

        var caraReplyGot = await s.Cara.Messenger.ReceiveAsync();
        Assert.Empty(caraReplyGot.Messages);
        var caraFromBob = Assert.Single(caraReplyGot.GroupMessages);
        Assert.Equal("Hello from Bob", caraFromBob.Message.Text);
        Assert.Equal("Bob", caraFromBob.Message.SenderName);
        Assert.Equal(2, Assert.Single(s.Cara.Store.Groups).Messages.Count);

        // Direct chats stay empty.
        Assert.Empty(s.BobInAlice.Messages);
        Assert.Empty(s.CaraInAlice.Messages);

        // The relay never sees the group message text in the clear.
        foreach (var packet in s.Relay.Deposited)
            Assert.DoesNotContain("Hi all", Encoding.UTF8.GetString(packet));
    }

    [Fact]
    public async Task Receiving_a_group_message_marks_only_that_group_unread()
    {
        using var s = await MakeGroupAsync();
        var aliceGroup = s.Group;
        var bobGroup = Assert.Single(s.Bob.Store.Groups);
        var caraGroup = Assert.Single(s.Cara.Store.Groups);
        Assert.False(aliceGroup.HasUnread);
        Assert.False(bobGroup.HasUnread);
        Assert.False(caraGroup.HasUnread);

        await s.Alice.Messenger.SendGroupTextAsync(aliceGroup, "Hi all");
        Assert.False(aliceGroup.HasUnread);

        var bobGot = await s.Bob.Messenger.ReceiveAsync();
        Assert.Single(bobGot.GroupMessages);
        Assert.True(bobGroup.HasUnread);
        Assert.False(caraGroup.HasUnread);
        Assert.False(s.Bob.Store.Contacts.Single(c => c.UserId == s.Alice.Account.UserId).HasUnread);

        var saved = System.Text.Json.JsonSerializer.Deserialize<StoreData>(s.Bob.Vault.ReadStoreJson())!;
        Assert.True(saved.Groups.Single(g => g.Id == bobGroup.Id).HasUnread);

        bobGroup.HasUnread = false;
        s.Bob.Vault.SaveStoreJson(System.Text.Json.JsonSerializer.Serialize(s.Bob.Store));
        var afterRead = System.Text.Json.JsonSerializer.Deserialize<StoreData>(s.Bob.Vault.ReadStoreJson())!;
        Assert.False(afterRead.Groups.Single(g => g.Id == bobGroup.Id).HasUnread);

        var caraGot = await s.Cara.Messenger.ReceiveAsync();
        Assert.Single(caraGot.GroupMessages);
        Assert.True(caraGroup.HasUnread);
    }

    [Fact]
    public async Task CrossedGroupFirstMessagesKeepWorking()
    {
        using var s = await MakeGroupAsync();
        var bobGroup = Assert.Single(s.Bob.Store.Groups);
        var caraGroup = Assert.Single(s.Cara.Store.Groups);

        // Bob and Cara write to each other before either has read the other's
        // first message. Both sides start a new session at the same time.
        var bobFirst = await s.Bob.Messenger.SendGroupTextAsync(bobGroup, "Bob first");
        var caraFirst = await s.Cara.Messenger.SendGroupTextAsync(caraGroup, "Cara first");
        Assert.Equal(2, bobFirst.Sent);
        Assert.Equal(2, caraFirst.Sent);

        var bobGot = await s.Bob.Messenger.ReceiveAsync();
        Assert.Equal("Cara first", Assert.Single(bobGot.GroupMessages).Message.Text);
        var caraGot = await s.Cara.Messenger.ReceiveAsync();
        Assert.Equal("Bob first", Assert.Single(caraGot.GroupMessages).Message.Text);

        // Both can still write to each other and to Alice after the crossed start.
        var bobSecond = await s.Bob.Messenger.SendGroupTextAsync(bobGroup, "Bob second");
        var caraSecond = await s.Cara.Messenger.SendGroupTextAsync(caraGroup, "Cara second");
        Assert.Equal(2, bobSecond.Sent);
        Assert.Equal(2, caraSecond.Sent);

        var caraAfter = await s.Cara.Messenger.ReceiveAsync();
        var fromBob = Assert.Single(caraAfter.GroupMessages);
        Assert.Equal("Bob second", fromBob.Message.Text);
        Assert.Equal("Bob", fromBob.Message.SenderName);
        var bobAfter = await s.Bob.Messenger.ReceiveAsync();
        var fromCara = Assert.Single(bobAfter.GroupMessages);
        Assert.Equal("Cara second", fromCara.Message.Text);
        Assert.Equal("Cara", fromCara.Message.SenderName);

        // Alice gets all four messages from both members.
        var aliceGot = await s.Alice.Messenger.ReceiveAsync();
        Assert.Empty(aliceGot.Messages);
        Assert.Equal(4, aliceGot.GroupMessages.Count);
        Assert.Contains(aliceGot.GroupMessages, x => x.Message.Text == "Bob first" && x.Message.SenderName == "Bob");
        Assert.Contains(aliceGot.GroupMessages, x => x.Message.Text == "Cara first" && x.Message.SenderName == "Cara");
        Assert.Contains(aliceGot.GroupMessages, x => x.Message.Text == "Bob second" && x.Message.SenderName == "Bob");
        Assert.Contains(aliceGot.GroupMessages, x => x.Message.Text == "Cara second" && x.Message.SenderName == "Cara");
        Assert.Equal(4, s.Group.Messages.Count);
        Assert.Equal(4, bobGroup.Messages.Count);
        Assert.Equal(4, caraGroup.Messages.Count);
    }

    [Fact]
    public async Task CrossedDirectFirstMessagesKeepWorking()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");
        var aliceInBob = AddContact(bob.Store, alice.Account, "Alice");

        await alice.Messenger.SendTextAsync(bobInAlice, "Alice first");
        await bob.Messenger.SendTextAsync(aliceInBob, "Bob first");
        var gotBob = await bob.Messenger.ReceiveAsync();
        Assert.Equal("Alice first", Assert.Single(gotBob.Messages).Message.Text);
        var gotAlice = await alice.Messenger.ReceiveAsync();
        Assert.Equal("Bob first", Assert.Single(gotAlice.Messages).Message.Text);

        await alice.Messenger.SendTextAsync(bobInAlice, "Alice second");
        await bob.Messenger.SendTextAsync(aliceInBob, "Bob second");
        var bobAfter = await bob.Messenger.ReceiveAsync();
        Assert.Equal("Alice second", Assert.Single(bobAfter.Messages).Message.Text);
        var aliceAfter = await alice.Messenger.ReceiveAsync();
        Assert.Equal("Bob second", Assert.Single(aliceAfter.Messages).Message.Text);
        Assert.Equal(4, bobInAlice.Messages.Count);
        Assert.Equal(4, aliceInBob.Messages.Count);
    }

    [Fact]
    public async Task GroupImageIsSentToAllMembers()
    {
        using var s = await MakeGroupAsync();
        var image = FakeJpeg(7, MediaLimits.ChunkBytes + 2048);
        var transfer = s.Alice.Messenger.PrepareGroupMedia(s.Group, image, "image", "pic.jpg", "image/jpeg", "Look");
        Assert.Equal(2, transfer.TotalMembers);
        Assert.Equal(2, transfer.SentMembers);
        Assert.Equal(2, transfer.TotalChunks);

        ChatMessage? done = null;
        while (transfer.SentChunks < transfer.TotalChunks)
            done = await s.Alice.Messenger.SendNextGroupMediaChunkAsync(transfer);
        Assert.NotNull(done);
        Assert.Equal(2, transfer.SentMembers);
        Assert.Equal(image, s.Alice.Media.Read(done!.MediaId));
        Assert.Single(s.Group.Messages);
        Assert.True(s.Group.Messages[0].FromMe);
        Assert.Equal("Look", s.Group.Messages[0].Text);
        Assert.True(s.Alice.Store.IsMediaUsed(done.MediaId));

        foreach (var member in new[] { s.Bob, s.Cara })
        {
            var got = await member.Messenger.ReceiveAsync();
            Assert.Empty(got.Messages);
            var received = Assert.Single(got.GroupMessages);
            Assert.Equal("image", received.Message.Kind);
            Assert.Equal("Look", received.Message.Text);
            Assert.Equal("Alice", received.Message.SenderName);
            Assert.Equal("pic.jpg", received.Message.FileName);
            Assert.Equal(image, member.Media.Read(received.Message.MediaId));
            Assert.True(member.Store.IsMediaUsed(received.Message.MediaId));
        }
    }

    [Fact]
    public async Task GroupArchiveFileIsSentToAllMembers()
    {
        using var s = await MakeGroupAsync();
        var archive = new byte[MediaLimits.ChunkBytes + 100];
        new Random(42).NextBytes(archive);
        archive[0] = (byte)'P'; archive[1] = (byte)'K';
        var transfer = s.Alice.Messenger.PrepareGroupMedia(s.Group, archive, MediaTypes.FileKind,
            "pack.zip", "application/zip", "");
        Assert.Equal(2, transfer.TotalChunks);

        ChatMessage? done = null;
        while (transfer.SentChunks < transfer.TotalChunks)
            done = await s.Alice.Messenger.SendNextGroupMediaChunkAsync(transfer);
        Assert.NotNull(done);
        Assert.Equal("file", done!.Kind);
        Assert.True(done.IsMedia);
        Assert.Equal(archive, s.Alice.Media.Read(done.MediaId));

        foreach (var member in new[] { s.Bob, s.Cara })
        {
            var got = await member.Messenger.ReceiveAsync();
            Assert.Empty(got.Messages);
            var received = Assert.Single(got.GroupMessages);
            Assert.Equal("file", received.Message.Kind);
            Assert.Equal("pack.zip", received.Message.FileName);
            Assert.Equal("application/zip", received.Message.Mime);
            Assert.True(received.Message.IsMedia);
            Assert.Equal(archive, member.Media.Read(received.Message.MediaId));
        }
    }

    [Fact]
    public async Task GroupImageWaitsWhenAMemberMailboxIsFull()
    {
        using var s = await MakeGroupAsync();
        s.Relay.MaxMessagesPerMailbox = 2;
        var image = FakeJpeg(9, 2 * MediaLimits.ChunkBytes + 512);
        var transfer = s.Alice.Messenger.PrepareGroupMedia(s.Group, image, "image", "pic.jpg", "image/jpeg", "");
        Assert.Equal(3, transfer.TotalChunks);
        Assert.Null(await s.Alice.Messenger.SendNextGroupMediaChunkAsync(transfer));
        Assert.Null(await s.Alice.Messenger.SendNextGroupMediaChunkAsync(transfer));

        // Both member mailboxes are full. The same chunk is tried again after they fetch.
        var ex = await Assert.ThrowsAsync<RelayException>(() =>
            s.Alice.Messenger.SendNextGroupMediaChunkAsync(transfer));
        Assert.Equal(507, ex.StatusCode);
        Assert.Equal(2, transfer.SentChunks);
        Assert.Empty((await s.Bob.Messenger.ReceiveAsync()).GroupMessages);
        Assert.Empty((await s.Cara.Messenger.ReceiveAsync()).GroupMessages);

        var done = await s.Alice.Messenger.SendNextGroupMediaChunkAsync(transfer);
        Assert.NotNull(done);
        Assert.Equal(3, transfer.SentChunks);
        Assert.Equal(2, transfer.SentMembers);
        foreach (var member in new[] { s.Bob, s.Cara })
        {
            var got = await member.Messenger.ReceiveAsync();
            var received = Assert.Single(got.GroupMessages);
            Assert.Equal(image, member.Media.Read(received.Message.MediaId));
        }
    }

    [Fact]
    public async Task GroupImageStopsAfterLeave()
    {
        using var s = await MakeGroupAsync();
        var image = FakeJpeg(11, MediaLimits.ChunkBytes + 100);
        var transfer = s.Alice.Messenger.PrepareGroupMedia(s.Group, image, "image", "pic.jpg", "image/jpeg", "");
        Assert.Equal(2, transfer.TotalChunks);
        Assert.Null(await s.Alice.Messenger.SendNextGroupMediaChunkAsync(transfer));
        var deposited = s.Relay.Deposited.Count;

        Assert.NotNull(Group.Leave(s.Alice.Store, s.Group.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.Alice.Messenger.SendNextGroupMediaChunkAsync(transfer));
        Assert.Equal(deposited, s.Relay.Deposited.Count);
        Assert.Equal(1, transfer.SentChunks);
    }

    [Fact]
    public async Task FailedGroupInviteRetriesAfterBackoff()
    {
        using var relay = new FakeRelay();
        var now = DateTimeOffset.UtcNow;
        using var alice = NewUser("Alice", relay.BaseUrl, () => now);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        // Alice adds Bob, but Bob has not opened Kestrel yet, so his mailbox is missing.
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob", pending: true);
        var group = alice.Messenger.CreateGroup("Two", new[] { bobInAlice });

        Assert.Equal(0, await alice.Messenger.SendPendingGroupInvitesAsync());
        Assert.Equal(new[] { bob.Account.UserId.ToLowerInvariant() }, group.PendingInvites);
        Assert.Empty(relay.Deposited);
        // A retry right away waits for the backoff delay.
        Assert.Equal(0, await alice.Messenger.SendPendingGroupInvitesAsync());
        Assert.Empty(relay.Deposited);

        await bob.Messenger.EnsureMailboxAsync();
        now += TimeSpan.FromSeconds(10);
        Assert.Equal(1, await alice.Messenger.SendPendingGroupInvitesAsync());
        Assert.Empty(group.PendingInvites);
        Assert.NotEmpty(relay.Deposited);
        Assert.False(bobInAlice.ContactRequestPending);

        var got = await bob.Messenger.ReceiveAsync();
        var added = Assert.Single(got.AddedContacts);
        Assert.Equal("Alice", added.Name);
        var joined = Assert.Single(got.AddedGroupInvites);
        Assert.Equal("Two", joined.GroupName);
        Assert.Equal("Alice", joined.CreatorName);
        Assert.Equal(2, joined.Members.Count);
        Assert.Empty(bob.Store.Groups);
        Assert.NotNull(Group.AcceptInvite(bob.Store, joined.GroupId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        Assert.Equal("Two", Assert.Single(bob.Store.Groups).Name);
        Assert.Empty(bob.Store.GroupInvites);
    }

    [Fact]
    public async Task HiddenGroupMemberBecomesContactOnRequest()
    {
        using var s = await MakeGroupAsync();
        // Cara has Bob as a hidden group member. When she adds Bob as a direct
        // contact, the app makes that hidden entry visible and sends her invite.
        var bobInCara = s.Cara.Store.Contacts.Single(c => c.UserId == s.Bob.Account.UserId);
        Assert.True(bobInCara.GroupOnly);
        bobInCara.GroupOnly = false;
        bobInCara.ContactRequestPending = true;
        Assert.Equal(1, await s.Cara.Messenger.SendPendingContactRequestsAsync());
        Assert.False(bobInCara.ContactRequestPending);

        var got = await s.Bob.Messenger.ReceiveAsync();
        Assert.Empty(got.Messages);
        var added = Assert.Single(got.AddedContacts);
        Assert.Equal(s.Cara.Account.UserId, added.UserId);
        Assert.False(added.GroupOnly);
        Assert.Equal("Cara", added.Name);
        Assert.True(added.ProfilePending);
        // No duplicate contact was made.
        var contacts = s.Bob.Store.Contacts.Where(c => c.UserId == s.Cara.Account.UserId).ToList();
        Assert.Single(contacts);
        Assert.False(contacts[0].GroupOnly);
    }

    [Fact]
    public async Task GroupTextSendsInviteBeforeMessageAndReportsPartialSend()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        using var cara = NewUser("Cara", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        // Bob has not opened Kestrel yet, so his mailbox is missing.
        await cara.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");
        var caraInAlice = AddContact(alice.Store, cara.Account, "Cara");
        AddContact(cara.Store, alice.Account, "Alice");
        var group = alice.Messenger.CreateGroup("Mix", new[] { bobInAlice, caraInAlice });

        // The first group message sends Cara her invite before the message itself.
        var result = await alice.Messenger.SendGroupTextAsync(group, "Hello");
        Assert.Equal(1, result.Sent);
        Assert.Equal(2, result.Total);
        Assert.Equal(new[] { bob.Account.UserId.ToLowerInvariant() }, group.PendingInvites);
        Assert.Single(group.Messages);
        Assert.Equal("Hello", group.Messages[0].Text);

        var got = await cara.Messenger.ReceiveAsync();
        Assert.Empty(got.Messages);
        var joined = Assert.Single(got.AddedGroupInvites);
        Assert.Equal("Mix", joined.GroupName);
        // A message that arrives before the invite is accepted is not kept.
        Assert.Empty(got.GroupMessages);
        Assert.Empty(cara.Store.Groups);
        Assert.Equal("Mix", Assert.Single(cara.Store.GroupInvites).GroupName);
        Assert.NotNull(Group.AcceptInvite(cara.Store, joined.GroupId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        Assert.Equal("Mix", Assert.Single(cara.Store.Groups).Name);
        Assert.Empty(cara.Store.GroupInvites);

        // After the accept, new group messages arrive.
        var next = await alice.Messenger.SendGroupTextAsync(group, "Hello again");
        Assert.Equal(1, next.Sent);
        Assert.Equal(2, next.Total);
        var gotAfter = await cara.Messenger.ReceiveAsync();
        var received = Assert.Single(gotAfter.GroupMessages);
        Assert.Equal("Hello again", received.Message.Text);
        Assert.Equal("Alice", received.Message.SenderName);
        Assert.Equal(new[] { bob.Account.UserId.ToLowerInvariant() }, group.PendingInvites);
    }

    [Fact]
    public async Task NonMemberGroupTextAndInviteUpdateAreDropped()
    {
        using var s = await MakeGroupAsync();
        using var dave = NewUser("Dave", s.Relay.BaseUrl);
        await dave.Messenger.EnsureMailboxAsync();
        // Alice knows Dave, but Dave is not a member of the Friends group.
        AddContact(s.Alice.Store, dave.Account, "Dave");
        var aliceInDave = AddContact(dave.Store, s.Alice.Account, "Alice");

        // Dave makes a local group with the same ID and claims it to Alice.
        var fake = dave.Messenger.CreateGroup("Fake", new[] { aliceInDave });
        fake.Id = s.Group.Id;
        var sent = await dave.Messenger.SendGroupTextAsync(fake, "spam");
        Assert.Equal(1, sent.Sent);

        var got = await s.Alice.Messenger.ReceiveAsync();
        Assert.Empty(got.GroupMessages);
        Assert.Empty(got.Messages);
        Assert.Empty(got.AddedGroupInvites);
        Assert.Empty(got.ChangedGroupInvites);
        Assert.Empty(got.ChangedGroups);
        Assert.Single(s.Alice.Store.Groups);
        var aliceGroup = s.Alice.Store.Groups[0];
        Assert.Equal("Friends", aliceGroup.Name);
        Assert.Equal(3, aliceGroup.Members.Count);
        Assert.Empty(aliceGroup.Messages);
    }

    [Fact]
    public async Task DeclineInviteBlocksReinviteAndTellsOtherMembers()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        using var cara = NewUser("Cara", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        await cara.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");
        var caraInAlice = AddContact(alice.Store, cara.Account, "Cara");
        AddContact(bob.Store, alice.Account, "Alice");
        AddContact(cara.Store, alice.Account, "Alice");
        var group = alice.Messenger.CreateGroup("Friends", new[] { bobInAlice, caraInAlice });
        Assert.Equal(2, await alice.Messenger.SendPendingGroupInvitesAsync());

        var bobGot = await bob.Messenger.ReceiveAsync();
        var bobInvite = Assert.Single(bobGot.AddedGroupInvites);
        var caraGot = await cara.Messenger.ReceiveAsync();
        var caraInvite = Assert.Single(caraGot.AddedGroupInvites);

        // Bob declines. The invite is gone, the group is blocked, and the others are told.
        var notice = Group.DeclineInvite(bob.Store, bobInvite.GroupId);
        Assert.NotNull(notice);
        Assert.Empty(bob.Store.GroupInvites);
        Assert.Empty(bob.Store.Groups);
        Assert.Contains(group.Id, bob.Store.BlockedGroupIds);
        Assert.Single(bob.Store.PendingGroupLeaves);
        relay.DepositPriority.Clear();
        Assert.Equal(2, await bob.Messenger.SendPendingGroupLeavesAsync());
        Assert.Equal(new[] { true, true }, relay.DepositPriority);
        Assert.Empty(bob.Store.PendingGroupLeaves);

        var aliceGot = await alice.Messenger.ReceiveAsync();
        Assert.Empty(aliceGot.GroupMessages);
        Assert.Empty(aliceGot.Messages);
        var aliceChanged = Assert.Single(aliceGot.ChangedGroups);
        Assert.Same(group, aliceChanged);
        Assert.Equal(2, group.Members.Count);
        Assert.False(group.HasMember(bob.Account.UserId));

        // Cara still has a pending invite. Bob is gone from its member list.
        var caraAfter = await cara.Messenger.ReceiveAsync();
        Assert.Empty(caraAfter.GroupMessages);
        Assert.Empty(caraAfter.RemovedInviteGroupIds);
        Assert.Single(caraAfter.ChangedGroupInvites);
        Assert.Equal(2, Assert.Single(cara.Store.GroupInvites).Members.Count);
        Assert.DoesNotContain(Assert.Single(cara.Store.GroupInvites).Members, m =>
            string.Equals(m.UserId, bob.Account.UserId, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(group.Id, caraInvite.GroupId);

        // Alice sends Bob a new invite for the same group. Bob ignores it.
        group.Members.Add(bobInAlice.ToInvite());
        group.PendingInvites.Add(bob.Account.UserId.ToLowerInvariant());
        Assert.Equal(1, await alice.Messenger.SendPendingGroupInvitesAsync());
        var bobAfter = await bob.Messenger.ReceiveAsync();
        Assert.Empty(bobAfter.AddedGroupInvites);
        Assert.Empty(bobAfter.ChangedGroupInvites);
        Assert.Empty(bobAfter.GroupMessages);
        Assert.Empty(bob.Store.GroupInvites);
        Assert.Empty(bob.Store.Groups);
        Assert.Null(Group.AcceptInvite(bob.Store, group.Id, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

        // Cara accepts her invite. The group now has Alice and Cara.
        Assert.NotNull(Group.AcceptInvite(cara.Store, caraInvite.GroupId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var caraGroup = Assert.Single(cara.Store.Groups);
        Assert.Equal(2, caraGroup.Members.Count);
        Assert.False(caraGroup.HasMember(bob.Account.UserId));
    }

    [Fact]
    public async Task LeaveGroupRemovesItAndTellsOtherMembers()
    {
        using var s = await MakeGroupAsync();
        var bobId = s.Bob.Account.UserId;
        var bobGroup = Assert.Single(s.Bob.Store.Groups);
        var left = Group.Leave(s.Bob.Store, bobGroup.Id);
        Assert.NotNull(left);
        Assert.Empty(s.Bob.Store.Groups);
        Assert.Contains(s.Group.Id, s.Bob.Store.BlockedGroupIds);
        Assert.Equal(2, left!.Members.Count);
        Assert.Equal(2, await s.Bob.Messenger.SendPendingGroupLeavesAsync());
        Assert.Empty(s.Bob.Store.PendingGroupLeaves);

        var aliceGot = await s.Alice.Messenger.ReceiveAsync();
        Assert.Empty(aliceGot.GroupMessages);
        Assert.Empty(aliceGot.Messages);
        var aliceChanged = Assert.Single(aliceGot.ChangedGroups);
        Assert.Equal(2, aliceChanged.Members.Count);
        Assert.False(s.Group.HasMember(bobId));
        Assert.True(s.Group.HasMember(s.Cara.Account.UserId));

        var caraGot = await s.Cara.Messenger.ReceiveAsync();
        Assert.Empty(caraGot.GroupMessages);
        var caraChanged = Assert.Single(caraGot.ChangedGroups);
        Assert.Equal(2, caraChanged.Members.Count);
        Assert.DoesNotContain(caraChanged.Members, m =>
            string.Equals(m.UserId, bobId, StringComparison.OrdinalIgnoreCase));

        // Alice writes to the group. Only Cara gets it.
        var sent = await s.Alice.Messenger.SendGroupTextAsync(s.Group, "Bob left");
        Assert.Equal(1, sent.Sent);
        Assert.Equal(1, sent.Total);
        var caraMsg = await s.Cara.Messenger.ReceiveAsync();
        Assert.Equal("Bob left", Assert.Single(caraMsg.GroupMessages).Message.Text);
        var bobGot = await s.Bob.Messenger.ReceiveAsync();
        Assert.Empty(bobGot.GroupMessages);
        Assert.Empty(bobGot.Messages);
        Assert.Empty(bobGot.AddedGroupInvites);
        Assert.Empty(s.Bob.Store.Groups);

        // A new invite for the same group is ignored after a leave too.
        s.Group.Members.Add(s.BobInAlice.ToInvite());
        s.Group.PendingInvites.Add(bobId.ToLowerInvariant());
        Assert.Equal(1, await s.Alice.Messenger.SendPendingGroupInvitesAsync());
        var bobAgain = await s.Bob.Messenger.ReceiveAsync();
        Assert.Empty(bobAgain.AddedGroupInvites);
        Assert.Empty(s.Bob.Store.GroupInvites);
        Assert.Empty(s.Bob.Store.Groups);
    }

    [Fact]
    public async Task CreatorLeaveCancelsPendingInvite()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");
        AddContact(bob.Store, alice.Account, "Alice");
        var group = alice.Messenger.CreateGroup("Two", new[] { bobInAlice });
        Assert.Equal(1, await alice.Messenger.SendPendingGroupInvitesAsync());

        var bobGot = await bob.Messenger.ReceiveAsync();
        var invite = Assert.Single(bobGot.AddedGroupInvites);
        Assert.Empty(bob.Store.Groups);

        // Alice leaves before Bob accepts. Bob's pending invite is removed.
        var notice = Group.Leave(alice.Store, group.Id);
        Assert.NotNull(notice);
        Assert.Contains(group.Id, alice.Store.BlockedGroupIds);
        Assert.Equal(1, await alice.Messenger.SendPendingGroupLeavesAsync());
        var bobAfter = await bob.Messenger.ReceiveAsync();
        Assert.Equal(group.Id, Assert.Single(bobAfter.RemovedInviteGroupIds));
        Assert.Empty(bobAfter.ChangedGroupInvites);
        Assert.Empty(bobAfter.ChangedGroups);
        Assert.Empty(bob.Store.GroupInvites);
        Assert.Empty(bob.Store.Groups);
        Assert.Null(Group.AcceptInvite(bob.Store, invite.GroupId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    [Fact]
    public async Task DeclinedNoticeRetriesAfterBackoffAndBlockedListPersists()
    {
        using var relay = new FakeRelay();
        var now = DateTimeOffset.UtcNow;
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl, () => now);
        var groupId = Bytes.BytesToHex(Bytes.Random(16));
        bob.Store.GroupInvites.Add(new GroupInvite
        {
            GroupId = groupId,
            GroupName = "Two",
            CreatorUserId = alice.Account.UserId.ToLowerInvariant(),
            CreatorName = "Alice",
            CreatedAt = now.ToUnixTimeSeconds(),
            ReceivedAt = now.ToUnixTimeSeconds(),
            Members = new List<Invite>
            {
                AccountFactory.MakeInvite(alice.Account),
                AccountFactory.MakeInvite(bob.Account),
            },
        });
        Assert.NotNull(Group.DeclineInvite(bob.Store, groupId));
        // Alice has not opened Kestrel yet, so her mailbox is missing.
        Assert.Equal(0, await bob.Messenger.SendPendingGroupLeavesAsync());
        Assert.Single(bob.Store.PendingGroupLeaves);
        Assert.Empty(relay.Deposited);
        // A retry right away waits for the backoff delay.
        Assert.Equal(0, await bob.Messenger.SendPendingGroupLeavesAsync());
        Assert.Empty(relay.Deposited);

        await alice.Messenger.EnsureMailboxAsync();
        now += TimeSpan.FromSeconds(10);
        Assert.Equal(1, await bob.Messenger.SendPendingGroupLeavesAsync());
        Assert.Empty(bob.Store.PendingGroupLeaves);
        Assert.NotEmpty(relay.Deposited);

        // The blocked group list stays after the vault is sealed and opened again.
        var reopened = System.Text.Json.JsonSerializer.Deserialize<StoreData>(bob.Vault.ReadStoreJson())!;
        Assert.Contains(groupId, reopened.BlockedGroupIds);
        Assert.Empty(reopened.GroupInvites);
        Assert.Empty(reopened.Groups);
        Assert.Empty(reopened.PendingGroupLeaves);
    }

    [Fact]
    public async Task LeaveGroupReleasesItsMediaFiles()
    {
        using var s = await MakeGroupAsync();
        var image = FakeJpeg(9);
        var transfer = s.Alice.Messenger.PrepareGroupMedia(s.Group, image, "image", "pic.jpg", "image/jpeg", "");
        while (transfer.SentChunks < transfer.TotalChunks)
            await s.Alice.Messenger.SendNextGroupMediaChunkAsync(transfer);

        var bobGot = await s.Bob.Messenger.ReceiveAsync();
        var mediaId = Assert.Single(bobGot.GroupMessages).Message.MediaId;
        Assert.True(s.Bob.Store.IsMediaUsed(mediaId));
        Assert.True(s.Bob.Media.Exists(mediaId));
        var bobGroup = Assert.Single(s.Bob.Store.Groups);
        Assert.NotNull(Group.Leave(s.Bob.Store, bobGroup.Id));
        Assert.False(s.Bob.Store.IsMediaUsed(mediaId));
        s.Bob.Media.Delete(mediaId);
        Assert.False(s.Bob.Media.Exists(mediaId));
    }

    [Fact]
    public async Task StaleGroupInviteDoesNotBringBackLeftMember()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        using var cara = NewUser("Cara", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        await cara.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");
        var caraInAlice = AddContact(alice.Store, cara.Account, "Cara");
        AddContact(bob.Store, alice.Account, "Alice");
        AddContact(cara.Store, alice.Account, "Alice");
        var group = alice.Messenger.CreateGroup("Friends", new[] { bobInAlice, caraInAlice });
        Assert.Equal(2, await alice.Messenger.SendPendingGroupInvitesAsync());

        var bobGot = await bob.Messenger.ReceiveAsync();
        var bobInvite = Assert.Single(bobGot.AddedGroupInvites);
        var caraGot = await cara.Messenger.ReceiveAsync();
        var caraInvite = Assert.Single(caraGot.AddedGroupInvites);

        // Bob declines. Cara gets the notice while Alice has not read it yet.
        Assert.NotNull(Group.DeclineInvite(bob.Store, bobInvite.GroupId));
        Assert.Equal(2, await bob.Messenger.SendPendingGroupLeavesAsync());
        var caraAfter = await cara.Messenger.ReceiveAsync();
        Assert.Empty(caraAfter.RemovedInviteGroupIds);
        Assert.Equal(2, Assert.Single(cara.Store.GroupInvites).Members.Count);

        // Alice's copy is stale and still lists Bob. She sends an invite update to Cara.
        var caraId = cara.Account.UserId.ToLowerInvariant();
        Assert.True(group.HasMember(bob.Account.UserId));
        group.PendingInvites.Add(caraId);
        Assert.Equal(1, await alice.Messenger.SendPendingGroupInvitesAsync());
        var caraUpdate = await cara.Messenger.ReceiveAsync();
        Assert.Single(caraUpdate.ChangedGroupInvites);
        var pending = Assert.Single(cara.Store.GroupInvites);
        Assert.Equal(2, pending.Members.Count);
        Assert.DoesNotContain(pending.Members, m =>
            string.Equals(m.UserId, bob.Account.UserId, StringComparison.OrdinalIgnoreCase));

        // Cara accepts. A later stale update still cannot add Bob back.
        Assert.NotNull(Group.AcceptInvite(cara.Store, caraInvite.GroupId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var caraGroup = Assert.Single(cara.Store.Groups);
        Assert.Equal(2, caraGroup.Members.Count);
        group.PendingInvites.Add(caraId);
        Assert.Equal(1, await alice.Messenger.SendPendingGroupInvitesAsync());
        var caraUpdate2 = await cara.Messenger.ReceiveAsync();
        Assert.Single(caraUpdate2.ChangedGroups);
        Assert.Equal(2, caraGroup.Members.Count);
        Assert.DoesNotContain(caraGroup.Members, m =>
            string.Equals(m.UserId, bob.Account.UserId, StringComparison.OrdinalIgnoreCase));

        // Alice now reads Bob's notice. Her copy drops Bob too.
        var aliceGot = await alice.Messenger.ReceiveAsync();
        Assert.Single(aliceGot.ChangedGroups);
        Assert.Equal(2, group.Members.Count);
        Assert.False(group.HasMember(bob.Account.UserId));
    }

    [Fact]
    public async Task RemoveContactNotifiesPeerAndClearsChat()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");
        AddContact(bob.Store, alice.Account, "Alice");
        var image = FakeJpeg(5, 3000);
        await alice.Messenger.SendMediaAsync(bobInAlice, image, "image", "pic.jpg", "image/jpeg", "Hi");
        var gotBob = await bob.Messenger.ReceiveAsync();
        var mediaId = Assert.Single(gotBob.Messages).Message.MediaId;
        Assert.True(bob.Media.Exists(mediaId));
        Assert.True(bob.Store.IsMediaUsed(mediaId));

        Assert.True(alice.Store.RemoveContact(bobInAlice));
        Assert.Empty(alice.Store.Contacts);
        Assert.Single(alice.Store.PendingContactRemoves);
        Assert.Empty(bobInAlice.Messages);
        relay.DepositPriority.Clear();
        Assert.Equal(1, await alice.Messenger.SendPendingContactRemovesAsync());
        Assert.Equal(new[] { true }, relay.DepositPriority);
        Assert.Empty(alice.Store.PendingContactRemoves);

        var got = await bob.Messenger.ReceiveAsync();
        Assert.Empty(got.Messages);
        var removed = Assert.Single(got.RemovedContacts);
        Assert.Equal("Alice", removed.Name);
        Assert.Empty(bob.Store.Contacts);
        Assert.False(bob.Store.IsMediaUsed(mediaId));
        Assert.False(bob.Media.Exists(mediaId));
        Assert.Contains(mediaId, got.RemovedMediaIds);
    }

    [Fact]
    public async Task RemoveContactInSharedGroupKeepsHiddenPeerAndGroupWorks()
    {
        using var s = await MakeGroupAsync();
        var aliceInBob = s.Bob.Store.Contacts.Single(c => c.UserId == s.Alice.Account.UserId);
        Assert.False(aliceInBob.GroupOnly);

        Assert.True(s.Bob.Store.RemoveContact(aliceInBob));
        Assert.True(aliceInBob.GroupOnly);
        Assert.Equal(2, s.Bob.Store.Contacts.Count);
        Assert.All(s.Bob.Store.Contacts, c => Assert.True(c.GroupOnly));
        Assert.Equal(1, await s.Bob.Messenger.SendPendingContactRemovesAsync());

        var aliceGot = await s.Alice.Messenger.ReceiveAsync();
        var removed = Assert.Single(aliceGot.RemovedContacts);
        Assert.Equal("Bob", removed.Name);
        var bobInAlice = s.Alice.Store.Contacts.Single(c => c.UserId == s.Bob.Account.UserId);
        Assert.True(bobInAlice.GroupOnly);
        Assert.DoesNotContain(s.Bob.Store.Contacts, c => !c.GroupOnly);
        Assert.DoesNotContain(s.Alice.Store.Contacts, c =>
            !c.GroupOnly && c.UserId == s.Bob.Account.UserId);
        Assert.Equal(3, s.Group.Members.Count);

        var bobGroup = Assert.Single(s.Bob.Store.Groups);
        var sent = await s.Bob.Messenger.SendGroupTextAsync(bobGroup, "Still here");
        Assert.Equal(2, sent.Sent);
        var got = await s.Alice.Messenger.ReceiveAsync();
        Assert.Equal("Still here", Assert.Single(got.GroupMessages).Message.Text);
        Assert.Equal("Bob", got.GroupMessages[0].Message.SenderName);
    }

    [Fact]
    public async Task PendingContactRemoveRetriesWhenMailboxIsMissing()
    {
        using var relay = new FakeRelay();
        var now = DateTimeOffset.UtcNow;
        using var alice = NewUser("Alice", relay.BaseUrl, () => now);
        using var bob = NewUser("Bob", relay.BaseUrl, () => now);
        await alice.Messenger.EnsureMailboxAsync();
        // Bob has not opened Kestrel yet, so his mailbox is missing.
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");
        AddContact(bob.Store, alice.Account, "Alice");
        Assert.True(alice.Store.RemoveContact(bobInAlice));
        Assert.Equal(0, await alice.Messenger.SendPendingContactRemovesAsync());
        Assert.Single(alice.Store.PendingContactRemoves);
        Assert.Empty(relay.Deposited);
        // A retry right away waits for the backoff delay.
        Assert.Equal(0, await alice.Messenger.SendPendingContactRemovesAsync());
        Assert.Empty(relay.Deposited);

        await bob.Messenger.EnsureMailboxAsync();
        now += TimeSpan.FromSeconds(10);
        Assert.Equal(1, await alice.Messenger.SendPendingContactRemovesAsync());
        Assert.Empty(alice.Store.PendingContactRemoves);
        Assert.NotEmpty(relay.Deposited);

        var got = await bob.Messenger.ReceiveAsync();
        Assert.Single(got.RemovedContacts);
        Assert.Empty(bob.Store.Contacts);
    }

    [Fact]
    public async Task AccountDeletionNoticesReachContactsAndGroups()
    {
        using var s = await MakeGroupAsync();
        var result = await s.Alice.Messenger.SendAccountDeletionNoticesAsync();
        Assert.Equal(2, result.ContactsTotal);
        Assert.Equal(2, result.ContactsNotified);
        Assert.Empty(result.FailedContactNames);
        Assert.Equal(2, result.GroupMembersTotal);
        Assert.Equal(2, result.GroupMembersNotified);
        Assert.Empty(result.FailedGroupNames);

        foreach (var member in new[] { s.Bob, s.Cara })
        {
            var got = await member.Messenger.ReceiveAsync();
            Assert.Empty(got.Messages);
            Assert.Empty(got.GroupMessages);
            var removed = Assert.Single(got.RemovedContacts);
            Assert.Equal("Alice", removed.Name);
            var group = Assert.Single(got.ChangedGroups);
            Assert.False(group.HasMember(s.Alice.Account.UserId));
            Assert.Equal(2, group.Members.Count);
            Assert.DoesNotContain(member.Store.Contacts, c => !c.GroupOnly);
        }

        // The group still works between the remaining members.
        var bobGroup = Assert.Single(s.Bob.Store.Groups);
        var sent = await s.Bob.Messenger.SendGroupTextAsync(bobGroup, "After Alice");
        Assert.Equal(1, sent.Sent);
        Assert.Equal(1, sent.Total);
        var caraGot = await s.Cara.Messenger.ReceiveAsync();
        Assert.Equal("After Alice", Assert.Single(caraGot.GroupMessages).Message.Text);
        Assert.Equal("Bob", caraGot.GroupMessages[0].Message.SenderName);
    }

    [Fact]
    public async Task AccountDeletionNoticesReportFailures()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await bob.Messenger.EnsureMailboxAsync();
        // Alice has not opened Kestrel yet, so her mailbox is missing.
        var aliceInBob = AddContact(bob.Store, alice.Account, "Alice");
        var group = bob.Messenger.CreateGroup("Friends", new[] { aliceInBob });
        Assert.Equal("Friends", group.Name);

        var result = await bob.Messenger.SendAccountDeletionNoticesAsync();
        Assert.Equal(1, result.ContactsTotal);
        Assert.Equal(0, result.ContactsNotified);
        Assert.Equal(new[] { "Alice" }, result.FailedContactNames);
        Assert.Equal(1, result.GroupMembersTotal);
        Assert.Equal(0, result.GroupMembersNotified);
        Assert.Equal(new[] { "Friends" }, result.FailedGroupNames);
    }

    [Fact]
    public async Task StaleContactRequestDoesNotCancelPendingRemoval()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob", pending: true);
        var aliceInBob = AddContact(bob.Store, alice.Account, "Alice");
        Assert.True(bob.Store.RemoveContact(aliceInBob));
        Assert.Single(bob.Store.PendingContactRemoves);

        // Alice sends a contact request that was started before the removal.
        Assert.True(await alice.Messenger.SendContactRequestAsync(bobInAlice));
        var staleGot = await bob.Messenger.ReceiveAsync();
        Assert.Empty(staleGot.AddedContacts);
        Assert.Empty(staleGot.RemovedContacts);
        Assert.Empty(bob.Store.Contacts);
        Assert.Single(bob.Store.PendingContactRemoves);

        // Bob's removal notice still goes out when Alice can get packets.
        await alice.Messenger.EnsureMailboxAsync();
        Assert.Equal(1, await bob.Messenger.SendPendingContactRemovesAsync());
        Assert.Empty(bob.Store.PendingContactRemoves);
        var got = await alice.Messenger.ReceiveAsync();
        Assert.Equal("Bob", Assert.Single(got.RemovedContacts).Name);
        Assert.Empty(alice.Store.Contacts);
    }

    [Fact]
    public async Task RemovedContactStopsDirectMediaTransfer()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, bob.Account, "Bob");
        AddContact(bob.Store, alice.Account, "Alice");
        var image = FakeJpeg(12, MediaLimits.ChunkBytes + 100);
        var transfer = alice.Messenger.PrepareMedia(bobInAlice, image, "image", "big.jpg", "image/jpeg");
        Assert.Equal(2, transfer.TotalChunks);
        Assert.Null(await alice.Messenger.SendNextMediaChunkAsync(transfer));
        Assert.Equal(1, transfer.SentChunks);
        var deposited = relay.Deposited.Count;

        Assert.True(alice.Store.RemoveContact(bobInAlice));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            alice.Messenger.SendNextMediaChunkAsync(transfer));
        Assert.Equal(deposited, relay.Deposited.Count);
        Assert.Equal(1, transfer.SentChunks);
    }

    [Fact]
    public async Task RemovedContactInSharedGroupStopsDirectMediaTransfer()
    {
        using var s = await MakeGroupAsync();
        var image = FakeJpeg(13, MediaLimits.ChunkBytes + 100);
        var transfer = s.Alice.Messenger.PrepareMedia(s.BobInAlice, image, "image", "big.jpg", "image/jpeg");
        Assert.Equal(2, transfer.TotalChunks);
        Assert.Null(await s.Alice.Messenger.SendNextMediaChunkAsync(transfer));
        Assert.Equal(1, transfer.SentChunks);
        var deposited = s.Relay.Deposited.Count;

        Assert.True(s.Alice.Store.RemoveContact(s.BobInAlice));
        Assert.True(s.BobInAlice.GroupOnly);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.Alice.Messenger.SendNextMediaChunkAsync(transfer));
        Assert.Equal(deposited, s.Relay.Deposited.Count);
        Assert.Equal(1, transfer.SentChunks);
    }

    [Fact]
    public async Task CrossedRemovalInSharedGroupClearsPendingNotice()
    {
        using var s = await MakeGroupAsync();
        var aliceInBob = s.Bob.Store.Contacts.Single(c => c.UserId == s.Alice.Account.UserId);
        Assert.True(s.Bob.Store.RemoveContact(aliceInBob));
        Assert.True(s.Alice.Store.RemoveContact(s.BobInAlice));
        Assert.Single(s.Bob.Store.PendingContactRemoves);
        Assert.Single(s.Alice.Store.PendingContactRemoves);

        Assert.Equal(1, await s.Alice.Messenger.SendPendingContactRemovesAsync());
        var bobGot = await s.Bob.Messenger.ReceiveAsync();
        Assert.Empty(bobGot.RemovedContacts);
        Assert.True(aliceInBob.GroupOnly);
        Assert.Empty(s.Bob.Store.PendingContactRemoves);
        Assert.Empty(s.Alice.Store.PendingContactRemoves);
    }
}
