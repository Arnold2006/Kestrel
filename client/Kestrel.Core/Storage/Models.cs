using System.Text;
using System.Text.Json.Serialization;
using Kestrel.Core.Crypto;

namespace Kestrel.Core.Storage;

public sealed class AccountData
{
    public string Name { get; set; } = "";
    /// <summary>Ed25519 public key as 64 hex chars. This is the user ID.</summary>
    public string UserId { get; set; } = "";
    public string EdSecret { get; set; } = "";
    public string MailboxId { get; set; } = "";
    public string ReadKey { get; set; } = "";
    /// <summary>Ed25519 public key as 64 hex chars. It signs deposits for the server rate limit. Not the user ID.</summary>
    public string RateKeyPublic { get; set; } = "";
    /// <summary>Ed25519 secret key of the deposit rate key, as 128 hex chars.</summary>
    public string RateKeySecret { get; set; } = "";
    public uint PreKeyId { get; set; } = 1;
    public string SignedPreKeyPublic { get; set; } = "";
    public string SignedPreKeySecret { get; set; } = "";
    public uint OneTimePreKeyId { get; set; } = 1;
    public string OneTimePreKeyPublic { get; set; } = "";
    public string OneTimePreKeySecret { get; set; } = "";
    /// <summary>Media ID of the profile picture in this user's sealed media folder. Empty means no picture.</summary>
    public string AvatarId { get; set; } = "";
    /// <summary>Increases on each profile picture change or removal. Orders profile updates.</summary>
    public long ProfileRevision { get; set; }
    /// <summary>Accepted PreKey headers. A hash is kept while its one-time prekey is accepted.</summary>
    public List<SeenPreKey> SeenPreKeys { get; set; } = new();
    /// <summary>One-time prekeys used before the current one, so old invite codes still work.</summary>
    public List<OldOneTimePreKey> OldOneTimePreKeys { get; set; } = new();
}

public sealed class SeenPreKey
{
    public uint OneTimePreKeyId { get; set; }
    public string Hash { get; set; } = "";
}

public sealed class OldOneTimePreKey
{
    public uint Id { get; set; }
    public string Public { get; set; } = "";
    public string Secret { get; set; } = "";
}

public sealed class ChatMessage
{
    public bool FromMe { get; set; }
    public string Text { get; set; } = "";
    public long Timestamp { get; set; }
    /// <summary>"text", "image", "video" or "file" (ZIP or RAR archive, including split parts).</summary>
    public string Kind { get; set; } = "text";
    /// <summary>ID of the encrypted media file in the user folder.</summary>
    public string MediaId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Mime { get; set; } = "";
    public long Size { get; set; }
    /// <summary>Group messages only: user ID and name of the sender.</summary>
    public string FromUserId { get; set; } = "";
    public string SenderName { get; set; } = "";

    [JsonIgnore] public bool IsMedia => Kind is MediaTypes.ImageKind or MediaTypes.VideoKind or MediaTypes.FileKind;
}

public sealed class Contact
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string UserId { get; set; } = "";
    public string MailboxId { get; set; } = "";
    public string SignedPreKey { get; set; } = "";
    public string SignedPreKeySig { get; set; } = "";
    public uint SignedPreKeyId { get; set; }
    public string OneTimePreKey { get; set; } = "";
    public uint OneTimePreKeyId { get; set; }
    public RatchetState? Ratchet { get; set; }
    /// <summary>Extra chat sessions kept when both sides start a session at the
    /// same time. Sends use Ratchet. Incoming packets try every session.</summary>
    public List<RatchetState> ExtraRatchets { get; set; } = new();
    public List<ChatMessage> Messages { get; set; } = new();
    /// <summary>True when new incoming messages in this chat have not been read yet.</summary>
    public bool HasUnread { get; set; }
    /// <summary>True while Kestrel must send this contact a request with your invite.</summary>
    public bool ContactRequestPending { get; set; }
    /// <summary>Media ID of this contact's profile picture in your sealed media folder. Empty means no picture.</summary>
    public string AvatarId { get; set; } = "";
    /// <summary>The contact's profile picture ID that this copy matches.</summary>
    public string AvatarVersion { get; set; } = "";
    /// <summary>The contact's profile revision of the picture copy, or of the last removal.</summary>
    public long AvatarRevision { get; set; }
    /// <summary>True while Kestrel must send your profile picture to this contact.</summary>
    public bool ProfilePending { get; set; }
    /// <summary>True for a group member kept only to seal group traffic. Not shown as a contact.</summary>
    public bool GroupOnly { get; set; }

    /// <summary>Make a contact from a checked invite. Hex fields are stored in lowercase.</summary>
    public static Contact FromInvite(Invite invite, string? name = null)
    {
        var raw = string.IsNullOrWhiteSpace(name) ? (invite.Name ?? "") : name;
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (!char.IsControl(ch)) sb.Append(ch);
        }
        var clean = sb.ToString().Trim();
        if (clean.Length > 40) clean = clean[..40].Trim();
        if (clean.Length == 0) clean = "Contact";
        return new Contact
        {
            Name = clean,
            UserId = invite.UserId.ToLowerInvariant(),
            MailboxId = invite.MailboxId.ToLowerInvariant(),
            SignedPreKey = invite.SignedPreKey.ToLowerInvariant(),
            SignedPreKeySig = invite.SignedPreKeySig.ToLowerInvariant(),
            SignedPreKeyId = invite.SignedPreKeyId,
            OneTimePreKey = invite.OneTimePreKey.ToLowerInvariant(),
            OneTimePreKeyId = invite.OneTimePreKeyId,
            ProfilePending = true,
        };
    }

    public Invite ToInvite() => new()
    {
        Version = 1,
        Name = Name,
        UserId = UserId,
        MailboxId = MailboxId,
        SignedPreKey = SignedPreKey,
        SignedPreKeySig = SignedPreKeySig,
        SignedPreKeyId = SignedPreKeyId,
        OneTimePreKey = OneTimePreKey,
        OneTimePreKeyId = OneTimePreKeyId,
    };
}

/// <summary>One group invite that waits for the user to accept or decline it.</summary>
public sealed class GroupInvite
{
    public string GroupId { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string CreatorUserId { get; set; } = "";
    public string CreatorName { get; set; } = "";
    public long CreatedAt { get; set; }
    public long ReceivedAt { get; set; }
    public List<Invite> Members { get; set; } = new();
    /// <summary>User IDs of members who left. Stale invite updates must not add them back.</summary>
    public List<string> LeftUserIds { get; set; } = new();
}

/// <summary>A notice to send to the other members after a decline or a leave.</summary>
public sealed class GroupLeaveNotice
{
    public string GroupId { get; set; } = "";
    /// <summary>Other members that still must get the notice.</summary>
    public List<Invite> Members { get; set; } = new();
}

/// <summary>
/// A group chat. The creator picks contacts from their contact list. Every
/// member gets the group invite and each group message in a sealed packet
/// through the normal one-to-one session, so the server sees no group data.
/// A group is only added to your list after you accept the invite.
/// </summary>
public sealed class Group
{
    public const int MaxMembers = 50;
    public const int MaxNameLength = 60;

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string CreatorUserId { get; set; } = "";
    public long CreatedAt { get; set; }
    /// <summary>All members, including the account owner. Each entry holds the member's public invite bundle.</summary>
    public List<Invite> Members { get; set; } = new();
    /// <summary>User IDs of members that must still get the group invite.</summary>
    public List<string> PendingInvites { get; set; } = new();
    /// <summary>User IDs of members who left. Stale invite updates must not add them back.</summary>
    public List<string> LeftUserIds { get; set; } = new();
    public List<ChatMessage> Messages { get; set; } = new();
    /// <summary>True when new incoming messages in this group have not been read yet.</summary>
    public bool HasUnread { get; set; }

    /// <summary>Display name of one member. Falls back to "Member" for a bad entry.</summary>
    public string MemberName(string? userId)
    {
        var member = Members.FirstOrDefault(m => string.Equals(m.UserId, userId, StringComparison.OrdinalIgnoreCase));
        return DisplayName(member);
    }

    public static string DisplayName(Invite? member)
    {
        var name = CleanText(member?.Name, 40);
        return name.Length > 0 ? name : "Member";
    }

    public bool HasMember(string? userId) =>
        Members.Any(m => string.Equals(m.UserId, userId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Remove control characters, trim spaces and limit the text length.</summary>
    public static string CleanText(string? value, int maxLength)
    {
        var raw = value ?? "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (!char.IsControl(ch)) sb.Append(ch);
        }
        var clean = sb.ToString().Trim();
        if (clean.Length > maxLength) clean = clean[..maxLength].Trim();
        return clean;
    }

    public static string CleanName(string? name) => CleanText(name, MaxNameLength);

    /// <summary>Make a new group in the store. The owner is the first member.</summary>
    public static Group Create(StoreData store, string? name, IReadOnlyList<Contact> members, long createdAt)
    {
        if (store.Account is null) throw new InvalidOperationException("No account loaded.");
        var cleanName = CleanName(name);
        if (cleanName.Length == 0) throw new ArgumentException("Write a group name.");
        if (members is null || members.Count == 0) throw new ArgumentException("Choose at least one contact.");
        if (members.Count + 1 > MaxMembers)
            throw new ArgumentException($"A group can have up to {MaxMembers} members. Choose fewer contacts.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { store.Account.UserId };
        var invites = new List<Invite> { AccountFactory.MakeInvite(store.Account) };
        var pending = new List<string>();
        foreach (var c in members)
        {
            if (c is null) throw new ArgumentException("Choose at least one contact.");
            if (c.GroupOnly) throw new ArgumentException("Choose a contact from your contact list.");
            if (!seen.Add(c.UserId)) throw new ArgumentException("Each contact can be added only once.");
            var invite = c.ToInvite();
            try { invite.Validate(); }
            catch (FormatException) { throw new ArgumentException("A contact has a bad invite. Add the contact again."); }
            invite.Name = CleanText(c.Name, 40);
            if (invite.Name.Length == 0) invite.Name = "Contact";
            invites.Add(invite);
            pending.Add(c.UserId.ToLowerInvariant());
        }

        var group = new Group
        {
            Id = Bytes.BytesToHex(Bytes.Random(16)),
            Name = cleanName,
            CreatorUserId = store.Account.UserId.ToLowerInvariant(),
            CreatedAt = createdAt,
            Members = invites,
            PendingInvites = pending,
        };
        store.Groups.Add(group);
        return group;
    }

    /// <summary>Make hidden contact entries for group members that are not contacts yet.</summary>
    public static void EnsurePeers(StoreData store, Group group) => EnsurePeers(store, group.Members);

    public static void EnsurePeers(StoreData store, GroupInvite invite) => EnsurePeers(store, invite.Members);

    private static void EnsurePeers(StoreData store, List<Invite> members)
    {
        if (store.Account is null) return;
        var self = store.Account.UserId;
        foreach (var member in members)
        {
            if (string.Equals(member.UserId, self, StringComparison.OrdinalIgnoreCase)) continue;
            if (store.Contacts.Any(c => string.Equals(c.UserId, member.UserId, StringComparison.OrdinalIgnoreCase))) continue;
            var peer = Contact.FromInvite(member, member.Name);
            peer.UserId = member.UserId.ToLowerInvariant();
            peer.GroupOnly = true;
            peer.ProfilePending = false;
            peer.ContactRequestPending = false;
            store.Contacts.Add(peer);
        }
    }

    /// <summary>Accept a pending invite. Returns the new group, or null when the invite is gone.</summary>
    public static Group? AcceptInvite(StoreData store, string groupId, long now)
    {
        if (store.Account is null) return null;
        groupId = (groupId ?? "").Trim().ToLowerInvariant();
        var invite = store.GroupInvites.FirstOrDefault(i =>
            string.Equals(i.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        if (invite is null) return null;
        if (store.BlockedGroupIds.Any(x => string.Equals(x, groupId, StringComparison.OrdinalIgnoreCase))) return null;
        if (store.Groups.Any(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase))) return null;
        store.GroupInvites.Remove(invite);
        var group = new Group
        {
            Id = invite.GroupId.ToLowerInvariant(),
            Name = CleanName(invite.GroupName),
            CreatorUserId = invite.CreatorUserId.ToLowerInvariant(),
            CreatedAt = invite.CreatedAt > 0 ? invite.CreatedAt : now,
            Members = invite.Members,
            LeftUserIds = invite.LeftUserIds,
        };
        if (group.Name.Length == 0) group.Name = "Group";
        EnsurePeers(store, group);
        store.Groups.Add(group);
        return group;
    }

    /// <summary>
    /// Decline a pending invite. The group stays out of your list, and new
    /// invites for the same group are ignored. Returns the leave notice to
    /// send to the other members, or null when the invite is gone.
    /// </summary>
    public static GroupLeaveNotice? DeclineInvite(StoreData store, string groupId)
    {
        if (store.Account is null) return null;
        groupId = (groupId ?? "").Trim().ToLowerInvariant();
        var invite = store.GroupInvites.FirstOrDefault(i =>
            string.Equals(i.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        if (invite is null) return null;
        store.GroupInvites.Remove(invite);
        Block(store, invite.GroupId);
        return AddLeaveNotice(store, invite.GroupId, invite.Members);
    }

    /// <summary>
    /// Remove a group from your list. The group stays blocked, so a new invite
    /// for the same group is ignored. Returns the leave notice to send to the
    /// other members, or null when the group is gone.
    /// </summary>
    public static GroupLeaveNotice? Leave(StoreData store, string groupId)
    {
        if (store.Account is null) return null;
        groupId = (groupId ?? "").Trim().ToLowerInvariant();
        var group = store.Groups.FirstOrDefault(g =>
            string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
        if (group is null) return null;
        store.Groups.Remove(group);
        Block(store, group.Id);
        return AddLeaveNotice(store, group.Id, group.Members);
    }

    private static void Block(StoreData store, string groupId)
    {
        var id = groupId.ToLowerInvariant();
        if (!store.BlockedGroupIds.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)))
            store.BlockedGroupIds.Add(id);
    }

    private static GroupLeaveNotice AddLeaveNotice(StoreData store, string groupId, List<Invite> members)
    {
        var self = store.Account?.UserId ?? "";
        var others = members
            .Where(m => !string.Equals(m.UserId, self, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var notice = new GroupLeaveNotice { GroupId = groupId.ToLowerInvariant(), Members = others };
        if (others.Count > 0) store.PendingGroupLeaves.Add(notice);
        return notice;
    }
}

/// <summary>What one media cleanup removed from the store.</summary>
public sealed record MediaReferenceRemoval(int DirectMessages, int GroupMessages, bool OwnAvatar, int ContactAvatars)
{
    public int Messages => DirectMessages + GroupMessages;
    public bool Changed => Messages > 0 || OwnAvatar || ContactAvatars > 0;
}

public sealed class StoreData
{
    public int Version { get; set; } = 1;
    public AccountData? Account { get; set; }
    public List<Contact> Contacts { get; set; } = new();
    public List<Group> Groups { get; set; } = new();
    /// <summary>Group invites that wait for your Accept or Decline.</summary>
    public List<GroupInvite> GroupInvites { get; set; } = new();
    /// <summary>Group IDs you declined or left. New invites for these are ignored.</summary>
    public List<string> BlockedGroupIds { get; set; } = new();
    /// <summary>Leave notices that still must go to the other members.</summary>
    public List<GroupLeaveNotice> PendingGroupLeaves { get; set; } = new();
    /// <summary>Contact removal notices that still must go to removed contacts.</summary>
    public List<Invite> PendingContactRemoves { get; set; } = new();

    /// <summary>
    /// Remove a visible contact because you chose to remove it. The direct
    /// chat and picture links are cleared. A hidden entry stays while you
    /// still share a group or a pending group invite. Queues a removal notice.
    /// Returns false when the contact is hidden or not in your list.
    /// </summary>
    public bool RemoveContact(Contact? contact) => RemoveContactCore(contact, queueNotice: true);

    /// <summary>
    /// Remove a visible contact when the contact removed you. Does not queue a
    /// notice. Returns false when the contact is hidden or not in your list.
    /// </summary>
    public bool RemoveContactFromPeer(Contact? contact) => RemoveContactCore(contact, queueNotice: false);

    private bool RemoveContactCore(Contact? contact, bool queueNotice)
    {
        if (contact is null || contact.GroupOnly || !Contacts.Contains(contact)) return false;
        var userId = contact.UserId.ToLowerInvariant();
        var invite = contact.ToInvite();
        invite.Name = Group.CleanText(contact.Name, 40);
        if (invite.Name.Length == 0) invite.Name = "Contact";
        var stillInGroup = Groups.Any(g => g.HasMember(userId)) ||
            GroupInvites.Any(i => i.Members.Any(m =>
                string.Equals(m.UserId, userId, StringComparison.OrdinalIgnoreCase)));
        contact.Messages.Clear();
        contact.AvatarId = "";
        contact.AvatarVersion = "";
        contact.AvatarRevision = 0;
        contact.ProfilePending = false;
        contact.ContactRequestPending = false;
        PendingContactRemoves.RemoveAll(x =>
            string.Equals(x.UserId, userId, StringComparison.OrdinalIgnoreCase));
        if (stillInGroup)
        {
            contact.GroupOnly = true;
        }
        else
        {
            Contacts.Remove(contact);
        }
        if (queueNotice) PendingContactRemoves.Add(invite);
        return true;
    }

    /// <summary>True when a message or a profile picture still uses this media file.</summary>
    public bool IsMediaUsed(string? mediaId)
    {
        if (string.IsNullOrWhiteSpace(mediaId)) return false;
        if (string.Equals(Account?.AvatarId, mediaId, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var c in Contacts)
        {
            if (string.Equals(c.AvatarId, mediaId, StringComparison.OrdinalIgnoreCase)) return true;
            if (c.Messages.Any(m => m.IsMedia && string.Equals(m.MediaId, mediaId, StringComparison.OrdinalIgnoreCase))) return true;
        }
        foreach (var g in Groups)
        {
            if (g.Messages.Any(m => m.IsMedia && string.Equals(m.MediaId, mediaId, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    /// <summary>Save a new profile picture, bump the profile revision, and mark contacts to get the update.</summary>
    public string SetOwnAvatar(MediaStore media, byte[] picture)
    {
        if (Account is null) throw new InvalidOperationException("No account loaded.");
        if (media is null) throw new ArgumentNullException(nameof(media));
        if (!AvatarLimits.IsValidImage(picture))
            throw new ArgumentException("The profile picture is not a valid image.");
        var newId = Bytes.BytesToHex(Bytes.Random(16));
        media.Save(newId, picture);
        var old = Account.AvatarId ?? "";
        Account.AvatarId = newId;
        Account.ProfileRevision++;
        if (old.Length > 0 && !IsMediaUsed(old))
        {
            try { media.Delete(old); } catch { /* best effort */ }
        }
        MarkContactsProfilePending();
        return newId;
    }

    /// <summary>Remove your profile picture, bump the profile revision, and mark contacts to get the update.</summary>
    public bool RemoveOwnAvatar(MediaStore media)
    {
        if (Account is null) throw new InvalidOperationException("No account loaded.");
        if (media is null) throw new ArgumentNullException(nameof(media));
        var old = Account.AvatarId ?? "";
        if (!ClearOwnAvatar()) return false;
        if (!IsMediaUsed(old))
        {
            try { media.Delete(old); } catch { /* best effort */ }
        }
        return true;
    }

    private bool ClearOwnAvatar()
    {
        if (Account is null || string.IsNullOrEmpty(Account.AvatarId)) return false;
        Account.AvatarId = "";
        Account.ProfileRevision++;
        MarkContactsProfilePending();
        return true;
    }

    private void MarkContactsProfilePending()
    {
        foreach (var c in Contacts.Where(c => !c.GroupOnly)) c.ProfilePending = true;
    }

    /// <summary>
    /// Remove every chat message and profile picture link that points to one media file.
    /// The caller deletes the sealed file and saves the store.
    /// </summary>
    public MediaReferenceRemoval RemoveMediaReferences(string? mediaId)
    {
        if (!MediaStore.IsValidMediaId(mediaId)) return new MediaReferenceRemoval(0, 0, false, 0);
        var id = mediaId!;
        var ownAvatar = false;
        if (Account is not null && SameMediaId(Account.AvatarId, id))
        {
            ClearOwnAvatar();
            ownAvatar = true;
        }
        var contactAvatars = 0;
        var directMessages = 0;
        foreach (var c in Contacts)
        {
            if (SameMediaId(c.AvatarId, id))
            {
                c.AvatarId = "";
                c.AvatarVersion = "";
                contactAvatars++;
            }
            directMessages += c.Messages.RemoveAll(m => m.IsMedia && SameMediaId(m.MediaId, id));
        }
        var groupMessages = 0;
        foreach (var g in Groups)
            groupMessages += g.Messages.RemoveAll(m => m.IsMedia && SameMediaId(m.MediaId, id));
        return new MediaReferenceRemoval(directMessages, groupMessages, ownAvatar, contactAvatars);
    }

    private static bool SameMediaId(string? left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

public static class AccountFactory
{
    public const int MaxOldOneTimePreKeys = 32;
    public const int MaxSeenPerOneTimePreKey = 256;

    /// <summary>True when this PreKey header was already accepted for this one-time prekey.</summary>
    public static bool HasSeenPreKey(AccountData account, uint opkId, string hash) =>
        (account.SeenPreKeys ??= new List<SeenPreKey>())
            .Any(x => x.OneTimePreKeyId == opkId && string.Equals(x.Hash, hash, StringComparison.Ordinal));

    /// <summary>
    /// Remember an accepted PreKey header. Hashes stay only while their
    /// one-time prekey is accepted. When an old prekey is dropped, its hashes
    /// are dropped in the same step, so no replay can pass.
    /// </summary>
    public static void RecordSeenPreKey(AccountData account, uint opkId, string hash)
    {
        var seen = account.SeenPreKeys ??= new List<SeenPreKey>();
        if (!seen.Any(x => x.OneTimePreKeyId == opkId && string.Equals(x.Hash, hash, StringComparison.Ordinal)))
            seen.Add(new SeenPreKey { OneTimePreKeyId = opkId, Hash = hash });
        var count = seen.Count(x => x.OneTimePreKeyId == opkId);
        if (count > MaxSeenPerOneTimePreKey && opkId != account.OneTimePreKeyId)
        {
            account.OldOneTimePreKeys?.RemoveAll(k => k.Id == opkId);
            seen.RemoveAll(x => x.OneTimePreKeyId == opkId);
        }
        PruneSeenPreKeys(account);
    }

    private static void PruneSeenPreKeys(AccountData account)
    {
        var old = account.OldOneTimePreKeys ??= new List<OldOneTimePreKey>();
        var seen = account.SeenPreKeys ??= new List<SeenPreKey>();
        seen.RemoveAll(x => x.OneTimePreKeyId != account.OneTimePreKeyId &&
            !old.Any(k => k.Id == x.OneTimePreKeyId));
    }

    /// <summary>Find the one-time prekey that matches a PreKey packet ID.</summary>
    public static OldOneTimePreKey? FindOneTimePreKey(AccountData account, uint id)
    {
        if (id == account.OneTimePreKeyId)
        {
            return new OldOneTimePreKey
            {
                Id = account.OneTimePreKeyId,
                Public = account.OneTimePreKeyPublic,
                Secret = account.OneTimePreKeySecret,
            };
        }
        return account.OldOneTimePreKeys?.FirstOrDefault(k => k.Id == id);
    }

    /// <summary>
    /// Mark a one-time prekey as used. The current key moves to the old list
    /// and a new key with a new ID is made. An old key stays in the list so
    /// contacts that have an older invite code can still start a session.
    /// </summary>
    public static void ConsumeOneTimePreKey(AccountData account, uint id)
    {
        var old = account.OldOneTimePreKeys ??= new List<OldOneTimePreKey>();
        while (old.Count > MaxOldOneTimePreKeys) old.RemoveAt(0);
        if (id != account.OneTimePreKeyId)
        {
            PruneSeenPreKeys(account);
            return;
        }

        if (!string.IsNullOrEmpty(account.OneTimePreKeySecret))
            old.Add(new OldOneTimePreKey
            {
                Id = account.OneTimePreKeyId,
                Public = account.OneTimePreKeyPublic,
                Secret = account.OneTimePreKeySecret,
            });
        while (old.Count > MaxOldOneTimePreKeys) old.RemoveAt(0);

        var (pub, secret) = SodiumBox.NewExchangeKey();
        var next = account.OneTimePreKeyId + 1;
        if (next == 0) next = 1;
        while (old.Any(k => k.Id == next))
        {
            next++;
            if (next == 0) next = 1;
        }
        account.OneTimePreKeyId = next;
        account.OneTimePreKeyPublic = Bytes.BytesToHex(pub);
        account.OneTimePreKeySecret = Bytes.BytesToHex(secret);
        PruneSeenPreKeys(account);
    }

    /// <summary>True when the account has a usable deposit rate key pair whose public key matches its secret.</summary>
    public static bool HasRateKey(AccountData account)
    {
        if (account is null) return false;
        var pubHex = account.RateKeyPublic ?? "";
        var secretHex = account.RateKeySecret ?? "";
        if (pubHex.Length != 64 || secretHex.Length != 128) return false;
        try
        {
            var pub = Bytes.HexToBytes(pubHex);
            var secret = Bytes.HexToBytes(secretHex);
            if (pub.Length != 32 || secret.Length != 64) return false;
            var probe = Encoding.UTF8.GetBytes("kestrel-rate-key-check");
            return SodiumBox.Verify(SodiumBox.Sign(probe, secret), probe, pub);
        }
        catch (Exception)
        {
            // Bad key bytes cannot be used. Make a new pair.
            return false;
        }
    }

    /// <summary>
    /// Make sure the account has a separate deposit rate key. Old accounts
    /// made before 0.9.16 get one on first login. Returns true when a new key
    /// was made, so the caller saves the store.
    /// </summary>
    public static bool EnsureRateKey(AccountData account)
    {
        if (account is null) throw new ArgumentNullException(nameof(account));
        if (HasRateKey(account)) return false;
        var (pub, secret) = SodiumBox.NewIdentity();
        account.RateKeyPublic = Bytes.BytesToHex(pub);
        account.RateKeySecret = Bytes.BytesToHex(secret);
        return true;
    }

    public static AccountData NewAccount(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) name = "Me";
        if (name.Length > 40) name = name[..40];

        var (edPub, edSecret) = SodiumBox.NewIdentity();
        var (ratePub, rateSecret) = SodiumBox.NewIdentity();
        var mailboxId = Bytes.BytesToHex(Bytes.Random(32));
        var readKey = Bytes.BytesToHex(Bytes.Random(32));
        var (spkPub, spkSecret) = SodiumBox.NewExchangeKey();
        var (opkPub, opkSecret) = SodiumBox.NewExchangeKey();

        return new AccountData
        {
            Name = name,
            UserId = Bytes.BytesToHex(edPub),
            EdSecret = Bytes.BytesToHex(edSecret),
            MailboxId = mailboxId,
            ReadKey = readKey,
            RateKeyPublic = Bytes.BytesToHex(ratePub),
            RateKeySecret = Bytes.BytesToHex(rateSecret),
            PreKeyId = 1,
            SignedPreKeyPublic = Bytes.BytesToHex(spkPub),
            SignedPreKeySecret = Bytes.BytesToHex(spkSecret),
            OneTimePreKeyId = 1,
            OneTimePreKeyPublic = Bytes.BytesToHex(opkPub),
            OneTimePreKeySecret = Bytes.BytesToHex(opkSecret),
        };
    }

    public static Invite MakeInvite(AccountData account)
    {
        var spk = Bytes.HexToBytes(account.SignedPreKeyPublic);
        var msg = Invite.SignedPreKeyMessage(account.PreKeyId, spk);
        var sig = SodiumBox.Sign(msg, Bytes.HexToBytes(account.EdSecret));
        return new Invite
        {
            Version = 1,
            Name = account.Name,
            UserId = account.UserId,
            MailboxId = account.MailboxId,
            SignedPreKey = account.SignedPreKeyPublic,
            SignedPreKeySig = Bytes.BytesToHex(sig),
            SignedPreKeyId = account.PreKeyId,
            OneTimePreKey = account.OneTimePreKeyPublic,
            OneTimePreKeyId = account.OneTimePreKeyId,
        };
    }
}
