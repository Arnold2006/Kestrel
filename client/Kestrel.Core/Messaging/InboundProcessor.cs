using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;

namespace Kestrel.Core;

/// <summary>Fetches and decrypts incoming packets and applies their data to the store.</summary>
internal sealed class InboundProcessor
{
    private const int MaxExtraRatchets = 4;
    private static readonly TimeSpan PendingMediaTimeout = TimeSpan.FromHours(6);
    private readonly StoreData _store;
    private readonly RelayClient _relay;
    private readonly Action _save;
    private readonly MediaStore? _media;
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<string, PendingMedia> _pendingMedia = new();

    private sealed class ReceiveState
    {
        public List<(Contact Contact, ChatMessage Message)> NewPackets { get; } = new();
        public List<Contact> AddedContacts { get; } = new();
        public List<Contact> RemovedContacts { get; } = new();
        public List<string> RemovedMediaIds { get; } = new();
        public List<(Group Group, ChatMessage Message)> NewGroupMessages { get; } = new();
        public List<GroupInvite> AddedGroupInvites { get; } = new();
        public List<GroupInvite> ChangedGroupInvites { get; } = new();
        public List<string> RemovedInviteGroupIds { get; } = new();
        public List<Group> ChangedGroups { get; } = new();
        public string FileName { get; set; } = "";
        public string FileKind { get; set; } = "";
        public int FileChunk { get; set; }
        public int FileChunksTotal { get; set; }
        public bool FileFinished { get; set; }
        public int FilesCompleted { get; set; }

        public void ResetFileProgress()
        {
            FileName = "";
            FileKind = "";
            FileChunk = 0;
            FileChunksTotal = 0;
            FileFinished = false;
        }
    }

    private sealed class PendingMedia
    {
        public Contact Contact = null!;
        public Group? Group;
        public string Kind = "";
        public string FileName = "";
        public string Mime = "";
        public long Size;
        public long Timestamp;
        public string Caption = "";
        public int Total;
        public DateTimeOffset LastActivity;
        public Dictionary<int, byte[]> Chunks = new();
    }

    public InboundProcessor(StoreData store, RelayClient relay, Action save, MediaStore? media, Func<DateTimeOffset> now)
    {
        _store = store;
        _relay = relay;
        _save = save;
        _media = media;
        _now = now;
    }

    private AccountData Account => _store.Account ?? throw new InvalidOperationException("No account loaded.");

    /// <summary>Fetch up to one batch of waiting packets and decrypt them. Returns new messages and contacts.
    /// The optional progress callback runs on the calling thread for each step.</summary>
    public async Task<ReceiveResult> ReceiveAsync(CancellationToken ct = default, Action<ReceiveProgress>? progress = null)
    {
        var result = new ReceiveResult();
        progress?.Invoke(new ReceiveProgress(ReceivePhase.Fetching));
        var packets = await _relay.FetchAsync(Account.MailboxId, Account.ReadKey, ct).ConfigureAwait(false);
        PrunePendingMedia();
        result.PacketsReceived = packets.Count;
        result.BatchFull = packets.Count >= Messenger.MaxPacketsPerFetch;
        if (packets.Count == 0) return result;

        var state = new ReceiveState();
        bool modified = false;
        for (var i = 0; i < packets.Count; i++)
        {
            var raw = packets[i];
            state.ResetFileProgress();
            try
            {
                var parsed = Protocol.Parse(raw);
                if (parsed.Type == Protocol.TypePreKey)
                    HandlePreKey(parsed, state, ref modified);
                else
                    HandleMessage(parsed, state, ref modified);
            }
            catch (Exception)
            {
                // A damaged or hostile packet is dropped. Other packets still work.
            }
            result.PacketsProcessed = i + 1;
            progress?.Invoke(new ReceiveProgress(
                ReceivePhase.Processing,
                BatchCount: packets.Count,
                Processed: i + 1,
                Messages: state.NewPackets.Count + state.NewGroupMessages.Count,
                FilesCompleted: state.FilesCompleted,
                FileName: state.FileName,
                FileKind: state.FileKind,
                FileChunk: state.FileChunk,
                FileChunksTotal: state.FileChunksTotal,
                FileFinished: state.FileFinished));
        }
        result.FilesCompleted = state.FilesCompleted;
        result.PendingFiles = _pendingMedia.Count;

        if (modified)
        {
            foreach (var (contact, msg) in state.NewPackets)
            {
                contact.Messages.Add(msg);
                contact.HasUnread = true;
                result.Messages.Add((contact, msg));
            }
            result.AddedContacts.AddRange(state.AddedContacts);
            result.RemovedContacts.AddRange(state.RemovedContacts);
            result.RemovedMediaIds.AddRange(state.RemovedMediaIds);
            result.AddedGroupInvites.AddRange(state.AddedGroupInvites);
            result.ChangedGroupInvites.AddRange(state.ChangedGroupInvites);
            result.RemovedInviteGroupIds.AddRange(state.RemovedInviteGroupIds);
            result.ChangedGroups.AddRange(state.ChangedGroups);
            foreach (var (group, msg) in state.NewGroupMessages)
            {
                group.Messages.Add(msg);
                group.HasUnread = true;
                result.GroupMessages.Add((group, msg));
            }
            // Save even when only part of a media transfer arrived: the ratchet state changed.
            _save();
        }
        return result;
    }

    private void PrunePendingMedia()
    {
        var cutoff = _now() - PendingMediaTimeout;
        foreach (var key in _pendingMedia.Where(x => x.Value.LastActivity < cutoff).Select(x => x.Key).ToList())
            _pendingMedia.Remove(key);
    }

    private static string PreKeyHeaderHash(ParsedPacket parsed)
    {
        var header = new byte[32 + 32 + 4 + 4];
        Buffer.BlockCopy(parsed.IdentityPublic!, 0, header, 0, 32);
        Buffer.BlockCopy(parsed.EphemeralPublic!, 0, header, 32, 32);
        Bytes.WriteUInt32BE(header, 64, parsed.SignedPreKeyId);
        Bytes.WriteUInt32BE(header, 68, parsed.OneTimePreKeyId);
        return Bytes.BytesToHex(System.Security.Cryptography.SHA256.HashData(header));
    }

    private void AcceptPreKey(ParsedPacket parsed, string headerHash)
    {
        AccountFactory.ConsumeOneTimePreKey(Account, parsed.OneTimePreKeyId);
        AccountFactory.RecordSeenPreKey(Account, parsed.OneTimePreKeyId, headerHash);
    }

    private void HandlePreKey(ParsedPacket parsed, ReceiveState state, ref bool modified)
    {
        var headerHash = PreKeyHeaderHash(parsed);
        if (AccountFactory.HasSeenPreKey(Account, parsed.OneTimePreKeyId, headerHash))
            return; // A replayed start packet.

        var senderHex = Bytes.BytesToHex(parsed.IdentityPublic!);
        var contact = _store.Contacts.FirstOrDefault(c => c.UserId == senderHex);

        var oneTimeKey = AccountFactory.FindOneTimePreKey(Account, parsed.OneTimePreKeyId);
        if (oneTimeKey is null || !Bytes.IsHex32(oneTimeKey.Secret))
            throw new KestrelCryptoException("prekey id does not match");

        var x3dh = X3dh.Respond(
            Bytes.HexToBytes(Account.EdSecret),
            Bytes.HexToBytes(Account.UserId),
            Bytes.HexToBytes(Account.SignedPreKeySecret),
            Account.PreKeyId,
            Bytes.HexToBytes(oneTimeKey.Secret),
            oneTimeKey.Id,
            parsed.IdentityPublic!,
            parsed.EphemeralPublic!,
            parsed.SignedPreKeyId,
            parsed.OneTimePreKeyId);

        var responder = DoubleRatchet.InitResponder(
            x3dh,
            Bytes.HexToBytes(Account.SignedPreKeySecret),
            Bytes.HexToBytes(Account.SignedPreKeyPublic));
        var (next, plain) = DoubleRatchet.Decrypt(responder, parsed.RatchetPacket);
        var envelope = Protocol.DecodeEnvelope(plain);

        if (envelope.Type == Messenger.ContactRequestType)
        {
            // A contact request only carries the sender's invite. It does not
            // change any chat session. A stale request must not bring back a
            // contact while our removal notice to that contact is still waiting.
            if (_store.PendingContactRemoves.Any(x =>
                string.Equals(x.UserId, senderHex, StringComparison.OrdinalIgnoreCase)))
                return;
            if (contact is null)
            {
                var added = ContactFromRequest(envelope, senderHex);
                if (added is null) return;
                AcceptPreKey(parsed, headerHash);
                added.ProfilePending = true;
                _store.Contacts.Add(added);
                state.AddedContacts.Add(added);
                modified = true;
            }
            else if (contact.GroupOnly)
            {
                // This group member is now a direct contact. Keep the session
                // and show the contact in the list.
                var fresh = ContactFromRequest(envelope, senderHex);
                if (fresh is null) return;
                AcceptPreKey(parsed, headerHash);
                ApplyInviteToContact(contact, fresh);
                state.AddedContacts.Add(contact);
                modified = true;
            }
            return;
        }

        if (contact is null) return; // Unknown sender. Drop it.
        AcceptPreKey(parsed, headerHash);
        modified = true;
        // A live send session must stay. When both sides start a session at
        // the same time, keep the new responder session beside the old one and
        // try both when a message arrives.
        if (contact.Ratchet is null)
        {
            contact.Ratchet = next;
        }
        else
        {
            if (contact.ExtraRatchets.Count >= MaxExtraRatchets) contact.ExtraRatchets.RemoveAt(0);
            contact.ExtraRatchets.Add(next);
        }
        modified = true;
        HandleEnvelope(contact, envelope, state);
    }

    private static void ApplyInviteToContact(Contact target, Contact source)
    {
        target.Name = source.Name;
        target.UserId = source.UserId;
        target.MailboxId = source.MailboxId;
        target.SignedPreKey = source.SignedPreKey;
        target.SignedPreKeySig = source.SignedPreKeySig;
        target.SignedPreKeyId = source.SignedPreKeyId;
        target.OneTimePreKey = source.OneTimePreKey;
        target.OneTimePreKeyId = source.OneTimePreKeyId;
        target.GroupOnly = false;
        target.ProfilePending = true;
        target.ContactRequestPending = false;
    }

    private void HandleMessage(ParsedPacket parsed, ReceiveState state, ref bool modified)
    {
        Contact? matched = null;
        RatchetState? nextState = null;
        byte[]? plain = null;
        var matchedExtra = -1;
        foreach (var contact in _store.Contacts)
        {
            if (contact.Ratchet is not null)
            {
                try
                {
                    var (next, pt) = DoubleRatchet.Decrypt(contact.Ratchet, parsed.RatchetPacket);
                    matched = contact;
                    matchedExtra = -1;
                    nextState = next;
                    plain = pt;
                    break;
                }
                catch (KestrelCryptoException)
                {
                    // Try the extra sessions and the next contact.
                }
            }
            for (int i = 0; i < contact.ExtraRatchets.Count; i++)
            {
                try
                {
                    var (next, pt) = DoubleRatchet.Decrypt(contact.ExtraRatchets[i], parsed.RatchetPacket);
                    matched = contact;
                    matchedExtra = i;
                    nextState = next;
                    plain = pt;
                    break;
                }
                catch (KestrelCryptoException)
                {
                    // Try the next session.
                }
            }
            if (matched is not null) break;
        }
        if (matched is null || nextState is null || plain is null) return;
        if (matchedExtra < 0) matched.Ratchet = nextState;
        else matched.ExtraRatchets[matchedExtra] = nextState;
        modified = true;
        HandleEnvelope(matched, Protocol.DecodeEnvelope(plain), state);
    }

    private Contact? ContactFromRequest(ChatEnvelope envelope, string senderHex)
    {
        var invite = envelope.Invite;
        if (invite is null) return null;
        try
        {
            invite.Validate();
        }
        catch (FormatException)
        {
            return null;
        }
        // The invite must belong to the key that signed the packet.
        if (!string.Equals(invite.UserId, senderHex, StringComparison.OrdinalIgnoreCase)) return null;
        if (string.Equals(invite.UserId, Account.UserId, StringComparison.OrdinalIgnoreCase)) return null;
        if (string.Equals(invite.MailboxId, Account.MailboxId, StringComparison.OrdinalIgnoreCase)) return null;

        var contact = Contact.FromInvite(invite);
        contact.UserId = senderHex;
        return contact;
    }

    private void HandleEnvelope(Contact contact, ChatEnvelope envelope, ReceiveState state)
    {
        if (envelope.Type == Messenger.ContactRemoveType)
        {
            HandleContactRemove(contact, state);
            return;
        }
        if (envelope.Type == "profile")
        {
            HandleProfile(contact, envelope);
            return;
        }
        if (envelope.Type == "profile_request")
        {
            // The contact has no usable copy of your picture. Send it again.
            if (!string.IsNullOrWhiteSpace(Account.AvatarId)) contact.ProfilePending = true;
            return;
        }
        if (envelope.Type == "media_chunk")
        {
            HandleMediaChunkCore(contact, null, envelope, state.NewPackets, state.NewGroupMessages, state);
            return;
        }
        if (envelope.Type == "group_invite")
        {
            HandleGroupInvite(contact, envelope, state);
            return;
        }
        if (envelope.Type == "group_text")
        {
            HandleGroupText(contact, envelope, state.NewGroupMessages);
            return;
        }
        if (envelope.Type == "group_media_chunk")
        {
            HandleGroupMediaChunk(contact, envelope, state);
            return;
        }
        if (envelope.Type == "group_leave")
        {
            HandleGroupLeave(contact, envelope, state);
            return;
        }
        if (envelope.Type is "text" or "" or null)
        {
            state.NewPackets.Add((contact, new ChatMessage
            {
                FromMe = false,
                Text = envelope.Body ?? "",
                Timestamp = envelope.Timestamp > 0
                    ? envelope.Timestamp
                    : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            }));
        }
        // Unknown envelope types are ignored.
    }

    private void HandleContactRemove(Contact contact, ReceiveState state)
    {
        if (contact.GroupOnly)
        {
            // The contact is already hidden for a shared group. A pending notice
            // in the other direction is no longer needed.
            _store.PendingContactRemoves.RemoveAll(x =>
                string.Equals(x.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase));
            return;
        }
        var mediaIds = contact.Messages
            .Where(m => m.IsMedia && !string.IsNullOrWhiteSpace(m.MediaId))
            .Select(m => m.MediaId)
            .ToList();
        if (!string.IsNullOrWhiteSpace(contact.AvatarId)) mediaIds.Add(contact.AvatarId);
        if (!_store.RemoveContactFromPeer(contact)) return;
        state.RemovedContacts.Add(contact);
        foreach (var key in _pendingMedia
            .Where(x => ReferenceEquals(x.Value.Contact, contact) && x.Value.Group is null)
            .Select(x => x.Key)
            .ToList())
            _pendingMedia.Remove(key);
        foreach (var mediaId in mediaIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            DeleteMediaIfUnused(mediaId);
            state.RemovedMediaIds.Add(mediaId);
        }
    }

    private Group? FindGroup(string? groupId)
    {
        if (!MediaStore.IsValidMediaId(groupId)) return null;
        return _store.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
    }

    private static Invite? CleanInvite(Invite raw)
    {
        try { raw.Validate(); }
        catch (FormatException) { return null; }
        raw.Version = 1;
        raw.UserId = raw.UserId.ToLowerInvariant();
        raw.MailboxId = raw.MailboxId.ToLowerInvariant();
        raw.SignedPreKey = raw.SignedPreKey.ToLowerInvariant();
        raw.SignedPreKeySig = raw.SignedPreKeySig.ToLowerInvariant();
        raw.OneTimePreKey = raw.OneTimePreKey.ToLowerInvariant();
        raw.Name = Group.CleanText(raw.Name, 40);
        if (raw.Name.Length == 0) raw.Name = "Member";
        return raw;
    }

    private void HandleGroupInvite(Contact contact, ChatEnvelope env, ReceiveState state)
    {
        var groupId = (env.GroupId ?? "").Trim().ToLowerInvariant();
        if (!MediaStore.IsValidMediaId(groupId)) return;
        var name = Group.CleanName(env.GroupName);
        if (name.Length == 0) return;
        var rawMembers = env.GroupMembers;
        if (rawMembers is null || rawMembers.Count < 2 || rawMembers.Count > Group.MaxMembers) return;

        var members = new List<Invite>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawMembers)
        {
            if (raw is null) return;
            var member = CleanInvite(raw);
            if (member is null) return;
            if (!seen.Add(member.UserId)) return;
            members.Add(member);
        }
        var senderId = contact.UserId.ToLowerInvariant();
        if (!seen.Contains(senderId)) return;
        var selfId = Account.UserId.ToLowerInvariant();
        if (!seen.Contains(selfId)) return;
        var selfMember = members.First(m => string.Equals(m.UserId, selfId, StringComparison.OrdinalIgnoreCase));
        if (!string.Equals(selfMember.MailboxId, Account.MailboxId, StringComparison.OrdinalIgnoreCase)) return;
        // A declined or left group stays out. New invites for it are ignored.
        if (_store.BlockedGroupIds.Any(x => string.Equals(x, groupId, StringComparison.OrdinalIgnoreCase))) return;

        var existing = _store.Groups.FirstOrDefault(g =>
            string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            // Only the creator can change the group details. Other invites are ignored.
            if (!string.Equals(existing.CreatorUserId, senderId, StringComparison.OrdinalIgnoreCase)) return;
            var roster = WithoutLeft(members, existing.LeftUserIds);
            if (roster.Count < 2) return;
            existing.Name = name;
            existing.Members = roster;
            Group.EnsurePeers(_store, existing);
            state.ChangedGroups.Add(existing);
            return;
        }

        var creatorName = Group.CleanText(contact.Name, 40);
        if (creatorName.Length == 0) creatorName = "Contact";
        var now = _now().ToUnixTimeSeconds();
        var pending = _store.GroupInvites.FirstOrDefault(i =>
            string.Equals(i.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        if (pending is not null)
        {
            if (!string.Equals(pending.CreatorUserId, senderId, StringComparison.OrdinalIgnoreCase)) return;
            var roster = WithoutLeft(members, pending.LeftUserIds);
            if (roster.Count < 2) return;
            pending.GroupName = name;
            pending.CreatorName = creatorName;
            pending.CreatedAt = env.Timestamp > 0 ? env.Timestamp : pending.CreatedAt;
            pending.Members = roster;
            Group.EnsurePeers(_store, pending);
            state.ChangedGroupInvites.Add(pending);
            return;
        }

        var invite = new GroupInvite
        {
            GroupId = groupId,
            GroupName = name,
            CreatorUserId = senderId,
            CreatorName = creatorName,
            CreatedAt = env.Timestamp > 0 ? env.Timestamp : now,
            ReceivedAt = now,
            Members = members,
        };
        Group.EnsurePeers(_store, invite);
        _store.GroupInvites.Add(invite);
        state.AddedGroupInvites.Add(invite);
    }

    private void HandleGroupLeave(Contact contact, ChatEnvelope env, ReceiveState state)
    {
        var groupId = (env.GroupId ?? "").Trim().ToLowerInvariant();
        if (!MediaStore.IsValidMediaId(groupId)) return;
        var senderId = contact.UserId.ToLowerInvariant();
        if (string.Equals(senderId, Account.UserId, StringComparison.OrdinalIgnoreCase)) return;

        var group = _store.Groups.FirstOrDefault(g =>
            string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
        if (group is not null)
        {
            if (!group.HasMember(senderId)) return;
            group.Members.RemoveAll(m => string.Equals(m.UserId, senderId, StringComparison.OrdinalIgnoreCase));
            group.PendingInvites.RemoveAll(x => string.Equals(x, senderId, StringComparison.OrdinalIgnoreCase));
            MarkLeft(group.LeftUserIds, senderId);
            state.ChangedGroups.Add(group);
            return;
        }

        var invite = _store.GroupInvites.FirstOrDefault(i =>
            string.Equals(i.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        if (invite is null) return;
        if (!invite.Members.Any(m => string.Equals(m.UserId, senderId, StringComparison.OrdinalIgnoreCase))) return;
        if (string.Equals(invite.CreatorUserId, senderId, StringComparison.OrdinalIgnoreCase))
        {
            // The creator left before this invite was accepted. Drop the invite.
            _store.GroupInvites.Remove(invite);
            state.RemovedInviteGroupIds.Add(invite.GroupId);
            return;
        }
        invite.Members.RemoveAll(m => string.Equals(m.UserId, senderId, StringComparison.OrdinalIgnoreCase));
        MarkLeft(invite.LeftUserIds, senderId);
        state.ChangedGroupInvites.Add(invite);
    }

    private static void MarkLeft(List<string> left, string userId)
    {
        var id = userId.ToLowerInvariant();
        if (!left.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase))) left.Add(id);
    }

    private static List<Invite> WithoutLeft(List<Invite> members, List<string> left)
    {
        if (left.Count == 0) return members;
        return members
            .Where(m => !left.Any(x => string.Equals(x, m.UserId, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private void HandleGroupText(Contact contact, ChatEnvelope env, List<(Group, ChatMessage)> groupOutput)
    {
        var group = FindGroup(env.GroupId);
        if (group is null || !group.HasMember(contact.UserId)) return;
        var text = env.Body ?? "";
        if (text.Length == 0 || text.Length > 8000) return;
        groupOutput.Add((group, new ChatMessage
        {
            FromMe = false,
            FromUserId = contact.UserId.ToLowerInvariant(),
            SenderName = group.MemberName(contact.UserId),
            Text = text,
            Timestamp = env.Timestamp > 0 ? env.Timestamp : _now().ToUnixTimeSeconds(),
        }));
    }

    private void HandleGroupMediaChunk(Contact contact, ChatEnvelope env, ReceiveState state)
    {
        var group = FindGroup(env.GroupId);
        if (group is null || !group.HasMember(contact.UserId)) return;
        HandleMediaChunkCore(contact, group, env, state.NewPackets, state.NewGroupMessages, state);
    }

    private void HandleMediaChunkCore(Contact contact, Group? group, ChatEnvelope env,
        List<(Contact, ChatMessage)> output, List<(Group, ChatMessage)> groupOutput, ReceiveState state)
    {
        if (_media is null)
            throw new FormatException("Media storage is not ready.");
        var transferId = env.TransferId ?? "";
        if (!MediaStore.IsValidMediaId(transferId))
            throw new FormatException("Bad media transfer ID.");
        if (!MediaTypes.IsAllowed(env.Kind, env.Mime))
            throw new FormatException("Bad media type.");
        if (env.Total < 1 || env.Total > MediaLimits.MaxChunks)
            throw new FormatException("Bad media chunk count.");
        if (env.Index < 0 || env.Index >= env.Total)
            throw new FormatException("Bad media chunk index.");
        if (env.Size < 1 || env.Size > MediaLimits.MaxMediaBytes)
            throw new FormatException("Bad media size.");
        var data = env.Data;
        if (data is null || data.Length == 0 || data.Length > MediaLimits.ChunkBytes)
            throw new FormatException("Bad media chunk.");

        var expectedTotal = (int)((env.Size + MediaLimits.ChunkBytes - 1) / MediaLimits.ChunkBytes);
        if (env.Total != expectedTotal)
            throw new FormatException("Bad media chunk count.");
        var expectedLen = env.Index == env.Total - 1
            ? env.Size - (long)(env.Total - 1) * MediaLimits.ChunkBytes
            : MediaLimits.ChunkBytes;
        if (data.Length != expectedLen)
            throw new FormatException("Bad media chunk length.");

        var key = (group is null ? contact.Id : "g:" + group.Id + ":" + contact.Id) + ":" + transferId;
        if (!_pendingMedia.TryGetValue(key, out var pending))
        {
            pending = new PendingMedia
            {
                Contact = contact,
                Group = group,
                Kind = env.Kind!,
                FileName = MediaTypes.CleanFileName(env.FileName),
                Mime = env.Mime!,
                Size = env.Size,
                Total = env.Total,
                Timestamp = env.Timestamp,
                Caption = (env.Caption ?? "").Trim(),
                LastActivity = _now(),
            };
            if (pending.Caption.Length > 1000) pending.Caption = pending.Caption[..1000];
            _pendingMedia[key] = pending;
        }
        else if (pending.Size != env.Size || pending.Total != env.Total ||
                 pending.Kind != env.Kind || pending.Mime != env.Mime)
        {
            _pendingMedia.Remove(key);
            throw new FormatException("Media chunks do not match.");
        }

        pending.LastActivity = _now();
        if (!pending.Chunks.ContainsKey(env.Index)) pending.Chunks[env.Index] = data;
        state.FileName = pending.FileName;
        state.FileKind = pending.Kind;
        state.FileChunk = pending.Chunks.Count;
        state.FileChunksTotal = pending.Total;
        state.FileFinished = false;
        if (pending.Chunks.Count < pending.Total) return;

        var all = new byte[pending.Size];
        for (int i = 0; i < pending.Total; i++)
        {
            if (!pending.Chunks.TryGetValue(i, out var chunk))
                throw new FormatException("Media chunk is missing.");
            var offset = i * MediaLimits.ChunkBytes;
            Buffer.BlockCopy(chunk, 0, all, offset, chunk.Length);
        }
        // Release the chunks before the file is sealed, so a 500 MB file does not need two copies.
        pending.Chunks.Clear();
        _pendingMedia.Remove(key);
        try
        {
            _media.Save(transferId, all);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or MediaStoreException or KestrelCryptoException)
        {
            return; // The media file could not be saved. Drop the message.
        }
        state.FileFinished = true;
        state.FilesCompleted++;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var message = new ChatMessage
        {
            FromMe = false,
            Kind = pending.Kind,
            MediaId = transferId,
            FileName = pending.FileName,
            Mime = pending.Mime,
            Size = pending.Size,
            Text = pending.Caption,
            Timestamp = pending.Timestamp > 0 ? pending.Timestamp : now,
        };
        if (group is null)
        {
            output.Add((contact, message));
        }
        else
        {
            message.FromUserId = contact.UserId.ToLowerInvariant();
            message.SenderName = group.MemberName(contact.UserId);
            groupOutput.Add((group, message));
        }
    }

    private void HandleProfile(Contact contact, ChatEnvelope env)
    {
        if (_media is null) return;
        var revision = env.ProfileRevision;
        if (revision < contact.AvatarRevision)
            return; // An older profile update arrived late. Keep the newer copy.
        var version = env.AvatarId ?? "";
        if (version.Length == 0)
        {
            var old = contact.AvatarId ?? "";
            contact.AvatarId = "";
            contact.AvatarVersion = "";
            if (revision > contact.AvatarRevision) contact.AvatarRevision = revision;
            if (old.Length > 0) DeleteMediaIfUnused(old);
            return;
        }
        if (!MediaStore.IsValidMediaId(version)) return;
        var data = env.Avatar;
        if (!AvatarLimits.IsValidImage(data)) return;
        version = version.ToLowerInvariant();
        if (string.Equals(contact.AvatarVersion, version, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(contact.AvatarId) && AvatarLimits.IsUsableStoredAvatar(_media, contact.AvatarId))
        {
            if (revision > contact.AvatarRevision) contact.AvatarRevision = revision;
            return;
        }

        var localId = Bytes.BytesToHex(Bytes.Random(16));
        try
        {
            _media.Save(localId, data!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or MediaStoreException or KestrelCryptoException)
        {
            return; // The profile picture could not be saved. Keep the old one.
        }
        var previous = contact.AvatarId ?? "";
        contact.AvatarId = localId;
        contact.AvatarVersion = version;
        if (revision > contact.AvatarRevision) contact.AvatarRevision = revision;
        if (previous.Length > 0 && !string.Equals(previous, localId, StringComparison.OrdinalIgnoreCase))
            DeleteMediaIfUnused(previous);
    }

    private void DeleteMediaIfUnused(string mediaId)
    {
        if (_media is null || string.IsNullOrWhiteSpace(mediaId)) return;
        if (_store.IsMediaUsed(mediaId)) return;
        try { _media.Delete(mediaId); }
        catch { /* best effort */ }
    }
}
