using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;

namespace Kestrel.Core;

/// <summary>Result of one receive call: new messages and contacts added by contact requests.</summary>
public sealed class ReceiveResult
{
    public List<(Contact Contact, ChatMessage Message)> Messages { get; } = new();
    public List<Contact> AddedContacts { get; } = new();
}

/// <summary>One prepared outgoing image or video transfer. Send its chunks with
/// <see cref="Messenger.SendNextMediaChunkAsync"/>. The caller can do other work
/// (for example send a text message) between chunks.</summary>
public sealed class OutgoingMedia
{
    internal Contact Contact = null!;
    internal string Kind = "";
    internal string FileName = "";
    internal string Mime = "";
    internal string Caption = "";
    internal byte[] Data = Array.Empty<byte>();
    internal long Timestamp;
    public string MediaId { get; internal set; } = "";
    public int TotalChunks { get; internal set; }
    public int SentChunks { get; internal set; }
}

/// <summary>
/// Connects the local store to the relay: sends messages, fetches and
/// decrypts packets, and sends heartbeats. The relay only sees packets.
/// Images and videos are split into encrypted chunks, one packet per chunk,
/// and saved encrypted in the user's media folder.
/// </summary>
public sealed class Messenger
{
    private const string ContactRequestType = "contact_request";
    private readonly StoreData _store;
    private readonly RelayClient _relay;
    private readonly Action _save;
    private readonly MediaStore? _media;
    private readonly Dictionary<string, PendingMedia> _pendingMedia = new();
    private readonly Dictionary<string, int> _requestFailures = new();
    private readonly Dictionary<string, DateTimeOffset> _requestRetryAfter = new();
    private readonly Func<DateTimeOffset> _now;

    private sealed class PendingMedia
    {
        public Contact Contact = null!;
        public string Kind = "";
        public string FileName = "";
        public string Mime = "";
        public long Size;
        public long Timestamp;
        public string Caption = "";
        public int Total;
        public Dictionary<int, byte[]> Chunks = new();
    }

    public Messenger(StoreData store, RelayClient relay, Action save, MediaStore? media = null,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store;
        _relay = relay;
        _save = save;
        _media = media;
        _now = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public AccountData Account => _store.Account ?? throw new InvalidOperationException("No account loaded.");

    /// <summary>Create the account mailbox on the relay if it does not exist yet.</summary>
    public async Task EnsureMailboxAsync(CancellationToken ct = default)
    {
        try
        {
            await _relay.CreateMailboxAsync(Account.MailboxId, Account.ReadKey, ct).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.StatusCode == 409)
        {
            // The mailbox already exists. That is fine.
        }
    }

    public async Task SendTextAsync(Contact contact, string text, CancellationToken ct = default)
    {
        text = text ?? "";
        if (text.Length == 0) return;
        await EnsureContactRequestAsync(contact, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var envelope = Protocol.EncodeEnvelope(new ChatEnvelope { Type = "text", Body = text, Timestamp = now });
        await EncryptAndDepositAsync(contact, envelope, ct).ConfigureAwait(false);
        contact.Messages.Add(new ChatMessage { FromMe = true, Text = text, Timestamp = now });
        _save();
    }

    /// <summary>
    /// Validate one image or video and save it encrypted in the sender's media
    /// folder. Call this before the first chunk. It does no network work.
    /// </summary>
    public OutgoingMedia PrepareMedia(Contact contact, byte[] data, string kind, string fileName, string mime,
        string caption = "")
    {
        if (data is null || data.Length == 0) throw new ArgumentException("The file is empty.");
        if (data.Length > MediaLimits.MaxMediaBytes) throw new ArgumentException("The file is too large. Use a file up to 50 MB.");
        if (!MediaTypes.IsAllowed(kind, mime)) throw new ArgumentException("This file type is not supported.");
        if (_media is null) throw new InvalidOperationException("Media storage is not ready.");

        var name = MediaTypes.CleanFileName(fileName);
        caption = (caption ?? "").Trim();
        if (caption.Length > 1000) caption = caption[..1000];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var mediaId = Bytes.BytesToHex(Bytes.Random(16));
        _media.Save(mediaId, data);
        return new OutgoingMedia
        {
            Contact = contact,
            Kind = kind,
            FileName = name,
            Mime = mime,
            Caption = caption,
            Data = data,
            Timestamp = now,
            MediaId = mediaId,
            TotalChunks = (int)((data.LongLength + MediaLimits.ChunkBytes - 1) / MediaLimits.ChunkBytes),
        };
    }

    /// <summary>
    /// Encrypt and deposit the next chunk of a prepared transfer. Returns the new
    /// chat message when the last chunk is sent, otherwise null. Call it under
    /// the same send lock as other Messenger sends, and release the lock between
    /// chunks so other messages can go out during a large transfer.
    /// </summary>
    public async Task<ChatMessage?> SendNextMediaChunkAsync(OutgoingMedia transfer, CancellationToken ct = default)
    {
        if (transfer is null) throw new ArgumentNullException(nameof(transfer));
        if (transfer.SentChunks >= transfer.TotalChunks) return null;
        await EnsureContactRequestAsync(transfer.Contact, ct).ConfigureAwait(false);
        var index = transfer.SentChunks;
        var offset = index * MediaLimits.ChunkBytes;
        var len = Math.Min(MediaLimits.ChunkBytes, transfer.Data.Length - offset);
        var chunk = new byte[len];
        Buffer.BlockCopy(transfer.Data, offset, chunk, 0, len);
        var envelope = new ChatEnvelope
        {
            Type = "media_chunk",
            Timestamp = transfer.Timestamp,
            TransferId = transfer.MediaId,
            Index = index,
            Total = transfer.TotalChunks,
            Kind = transfer.Kind,
            FileName = transfer.FileName,
            Mime = transfer.Mime,
            Size = transfer.Data.LongLength,
            Caption = transfer.Caption,
            Data = chunk,
        };
        await EncryptAndDepositAsync(transfer.Contact, Protocol.EncodeEnvelope(envelope), ct).ConfigureAwait(false);
        transfer.SentChunks++;
        // Save the ratchet state after each chunk so a crash cannot reuse keys.
        _save();
        if (transfer.SentChunks < transfer.TotalChunks) return null;

        var message = new ChatMessage
        {
            FromMe = true,
            Kind = transfer.Kind,
            MediaId = transfer.MediaId,
            FileName = transfer.FileName,
            Mime = transfer.Mime,
            Size = transfer.Data.LongLength,
            Text = transfer.Caption,
            Timestamp = transfer.Timestamp,
        };
        transfer.Contact.Messages.Add(message);
        _save();
        return message;
    }

    /// <summary>
    /// Send one image or video. The file is saved encrypted in the sender's
    /// media folder first, then sent as ordered encrypted chunks. A finished
    /// message holds only the media details in the vault.
    /// </summary>
    public async Task SendMediaAsync(Contact contact, byte[] data, string kind, string fileName, string mime,
        string caption = "", Action<int, int>? progress = null, CancellationToken ct = default)
    {
        var transfer = PrepareMedia(contact, data, kind, fileName, mime, caption);
        while (transfer.SentChunks < transfer.TotalChunks)
        {
            await SendNextMediaChunkAsync(transfer, ct).ConfigureAwait(false);
            progress?.Invoke(transfer.SentChunks, transfer.TotalChunks);
        }
    }

    /// <summary>
    /// Send your invite to a new contact in one sealed contact request packet.
    /// The contact is added automatically when the packet arrives. The request
    /// does not start or change a chat session. Call it under the send lock.
    /// Returns true if a packet was sent.
    /// </summary>
    public async Task<bool> SendContactRequestAsync(Contact contact, CancellationToken ct = default)
    {
        if (contact is null) throw new ArgumentNullException(nameof(contact));
        if (!contact.ContactRequestPending) return false;
        // The contact already started a chat with us, so they have our invite.
        if (contact.Ratchet is not null)
        {
            contact.ContactRequestPending = false;
            _save();
            return false;
        }

        var envelope = Protocol.EncodeEnvelope(new ChatEnvelope
        {
            Type = ContactRequestType,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Invite = AccountFactory.MakeInvite(Account),
        });
        // Use a temporary session. The normal chat session starts with the
        // first text or media message.
        var packet = EncryptNewSession(contact, envelope, out _);
        await _relay.DepositAsync(contact.MailboxId, packet, ct).ConfigureAwait(false);

        contact.ContactRequestPending = false;
        _save();
        return true;
    }

    /// <summary>Send contact requests that are still pending. Returns how many were sent.</summary>
    public async Task<int> SendPendingContactRequestsAsync(CancellationToken ct = default)
    {
        var sent = 0;
        var now = _now();
        foreach (var contact in _store.Contacts.ToList())
        {
            if (!contact.ContactRequestPending) continue;
            if (_requestRetryAfter.TryGetValue(contact.Id, out var retryAt) && now < retryAt) continue;
            try
            {
                if (await SendContactRequestAsync(contact, ct).ConfigureAwait(false)) sent++;
                _requestFailures.Remove(contact.Id);
                _requestRetryAfter.Remove(contact.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // The network is not ready. Wait longer between tries up to five minutes.
                var failures = _requestFailures.TryGetValue(contact.Id, out var n) ? n + 1 : 1;
                _requestFailures[contact.Id] = failures;
                var seconds = Math.Min(300, 4 * Math.Pow(2, Math.Min(failures - 1, 7)));
                _requestRetryAfter[contact.Id] = now + TimeSpan.FromSeconds(seconds);
            }
        }
        return sent;
    }

    private async Task EnsureContactRequestAsync(Contact contact, CancellationToken ct)
    {
        if (contact.ContactRequestPending)
            await SendContactRequestAsync(contact, ct).ConfigureAwait(false);
    }

    /// <summary>Start a new session with a PreKey packet. Returns the packet and the new ratchet state.</summary>
    private byte[] EncryptNewSession(Contact contact, byte[] envelope, out RatchetState next)
    {
        var (x3dh, _) = X3dh.Initiate(
            Bytes.HexToBytes(Account.EdSecret),
            Bytes.HexToBytes(Account.UserId),
            contact.ToInvite());
        var state = DoubleRatchet.InitInitiator(x3dh, Bytes.HexToBytes(contact.SignedPreKey));
        var (nextState, ratchetPacket) = DoubleRatchet.Encrypt(state, envelope);
        next = nextState;
        return Protocol.BuildPreKeyPacket(x3dh, ratchetPacket);
    }

    private async Task EncryptAndDepositAsync(Contact contact, byte[] envelope, CancellationToken ct)
    {
        RatchetState next;
        byte[] packet;
        if (contact.Ratchet is null)
        {
            packet = EncryptNewSession(contact, envelope, out next);
        }
        else
        {
            var (nextState, ratchetPacket) = DoubleRatchet.Encrypt(contact.Ratchet, envelope);
            next = nextState;
            packet = Protocol.BuildMessagePacket(ratchetPacket);
        }

        await _relay.DepositAsync(contact.MailboxId, packet, ct).ConfigureAwait(false);
        // Keep the new ratchet state only after the relay has the packet.
        contact.Ratchet = next;
    }

    /// <summary>Fetch all waiting packets and decrypt them. Returns new messages and contacts.</summary>
    public async Task<ReceiveResult> ReceiveAsync(CancellationToken ct = default)
    {
        var result = new ReceiveResult();
        var packets = await _relay.FetchAsync(Account.MailboxId, Account.ReadKey, ct).ConfigureAwait(false);
        if (packets.Count == 0) return result;

        var newPackets = new List<(Contact, ChatMessage)>();
        var addedContacts = new List<Contact>();
        bool modified = false;
        foreach (var raw in packets)
        {
            try
            {
                var parsed = Protocol.Parse(raw);
                if (parsed.Type == Protocol.TypePreKey)
                    HandlePreKey(parsed, newPackets, addedContacts, ref modified);
                else
                    HandleMessage(parsed, newPackets, ref modified);
            }
            catch (KestrelCryptoException)
            {
                // A damaged or unknown packet is dropped. Other packets still work.
            }
            catch (FormatException)
            {
                // Same: drop it.
            }
        }

        if (modified)
        {
            foreach (var (contact, msg) in newPackets)
            {
                contact.Messages.Add(msg);
                result.Messages.Add((contact, msg));
            }
            result.AddedContacts.AddRange(addedContacts);
            // Save even when only part of a media transfer arrived: the ratchet state changed.
            _save();
        }
        return result;
    }

    private void HandlePreKey(ParsedPacket parsed, List<(Contact, ChatMessage)> output,
        List<Contact> addedContacts, ref bool modified)
    {
        var senderHex = Bytes.BytesToHex(parsed.IdentityPublic!);
        var contact = _store.Contacts.FirstOrDefault(c => c.UserId == senderHex);

        var x3dh = X3dh.Respond(
            Bytes.HexToBytes(Account.EdSecret),
            Bytes.HexToBytes(Account.UserId),
            Bytes.HexToBytes(Account.SignedPreKeySecret),
            Account.PreKeyId,
            Bytes.HexToBytes(Account.OneTimePreKeySecret),
            Account.OneTimePreKeyId,
            parsed.IdentityPublic!,
            parsed.EphemeralPublic!,
            parsed.SignedPreKeyId,
            parsed.OneTimePreKeyId);

        var state = DoubleRatchet.InitResponder(
            x3dh,
            Bytes.HexToBytes(Account.SignedPreKeySecret),
            Bytes.HexToBytes(Account.SignedPreKeyPublic));
        var (next, plain) = DoubleRatchet.Decrypt(state, parsed.RatchetPacket);
        var envelope = Protocol.DecodeEnvelope(plain);

        if (envelope.Type == ContactRequestType)
        {
            // A contact request only carries the sender's invite. It does not
            // change any chat session.
            if (contact is null)
            {
                var added = ContactFromRequest(envelope, senderHex);
                if (added is null) return;
                _store.Contacts.Add(added);
                addedContacts.Add(added);
                modified = true;
            }
            return;
        }

        if (contact is null) return; // Unknown sender. Drop it.
        contact.Ratchet = next;
        modified = true;
        HandleEnvelope(contact, envelope, output);
    }

    private void HandleMessage(ParsedPacket parsed, List<(Contact, ChatMessage)> output, ref bool modified)
    {
        Contact? matched = null;
        RatchetState? nextState = null;
        byte[]? plain = null;
        foreach (var contact in _store.Contacts)
        {
            if (contact.Ratchet is null) continue;
            try
            {
                var (next, pt) = DoubleRatchet.Decrypt(contact.Ratchet, parsed.RatchetPacket);
                matched = contact;
                nextState = next;
                plain = pt;
                break;
            }
            catch (KestrelCryptoException)
            {
                // Try the next contact.
            }
        }
        if (matched is null || nextState is null || plain is null) return;
        matched.Ratchet = nextState;
        modified = true;
        HandleEnvelope(matched, Protocol.DecodeEnvelope(plain), output);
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

    private void HandleEnvelope(Contact contact, ChatEnvelope envelope, List<(Contact, ChatMessage)> output)
    {
        if (envelope.Type == "media_chunk")
        {
            HandleMediaChunk(contact, envelope, output);
            return;
        }
        if (envelope.Type is "text" or "" or null)
        {
            output.Add((contact, new ChatMessage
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

    private void HandleMediaChunk(Contact contact, ChatEnvelope env, List<(Contact, ChatMessage)> output)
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

        var key = contact.Id + ":" + transferId;
        if (!_pendingMedia.TryGetValue(key, out var pending))
        {
            pending = new PendingMedia
            {
                Contact = contact,
                Kind = env.Kind!,
                FileName = MediaTypes.CleanFileName(env.FileName),
                Mime = env.Mime!,
                Size = env.Size,
                Total = env.Total,
                Timestamp = env.Timestamp,
                Caption = (env.Caption ?? "").Trim(),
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

        if (pending.Chunks.ContainsKey(env.Index)) return; // duplicate chunk
        pending.Chunks[env.Index] = data;
        if (pending.Chunks.Count < pending.Total) return;

        var all = new byte[pending.Size];
        for (int i = 0; i < pending.Total; i++)
        {
            if (!pending.Chunks.TryGetValue(i, out var chunk))
                throw new FormatException("Media chunk is missing.");
            var offset = i * MediaLimits.ChunkBytes;
            Buffer.BlockCopy(chunk, 0, all, offset, chunk.Length);
        }
        _pendingMedia.Remove(key);
        try
        {
            _media.Save(transferId, all);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or MediaStoreException or KestrelCryptoException)
        {
            return; // The media file could not be saved. Drop the message.
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        output.Add((contact, new ChatMessage
        {
            FromMe = false,
            Kind = pending.Kind,
            MediaId = transferId,
            FileName = pending.FileName,
            Mime = pending.Mime,
            Size = pending.Size,
            Text = pending.Caption,
            Timestamp = pending.Timestamp > 0 ? pending.Timestamp : now,
        }));
    }

    public Task HeartbeatAsync(CancellationToken ct = default) =>
        _relay.HeartbeatAsync(Account.MailboxId, Account.ReadKey, ct);

    /// <summary>Check whether a contact is online. Returns null if unknown.</summary>
    public async Task<bool?> IsOnlineAsync(Contact contact, CancellationToken ct = default)
    {
        try
        {
            var (online, _) = await _relay.StatusAsync(contact.MailboxId, ct).ConfigureAwait(false);
            return online;
        }
        catch (RelayException)
        {
            return null;
        }
    }
}
