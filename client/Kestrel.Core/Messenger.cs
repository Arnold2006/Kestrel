using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;

namespace Kestrel.Core;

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
    private readonly StoreData _store;
    private readonly RelayClient _relay;
    private readonly Action _save;
    private readonly MediaStore? _media;
    private readonly Dictionary<string, PendingMedia> _pendingMedia = new();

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

    public Messenger(StoreData store, RelayClient relay, Action save, MediaStore? media = null)
    {
        _store = store;
        _relay = relay;
        _save = save;
        _media = media;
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

    private async Task EncryptAndDepositAsync(Contact contact, byte[] envelope, CancellationToken ct)
    {
        byte[] packet;
        if (contact.Ratchet is null)
        {
            var (x3dh, _) = X3dh.Initiate(
                Bytes.HexToBytes(Account.EdSecret),
                Bytes.HexToBytes(Account.UserId),
                contact.ToInvite());
            var state = DoubleRatchet.InitInitiator(x3dh, Bytes.HexToBytes(contact.SignedPreKey));
            var (next, ratchetPacket) = DoubleRatchet.Encrypt(state, envelope);
            packet = Protocol.BuildPreKeyPacket(x3dh, ratchetPacket);
            contact.Ratchet = next;
        }
        else
        {
            var (next, ratchetPacket) = DoubleRatchet.Encrypt(contact.Ratchet, envelope);
            packet = Protocol.BuildMessagePacket(ratchetPacket);
            contact.Ratchet = next;
        }

        await _relay.DepositAsync(contact.MailboxId, packet, ct).ConfigureAwait(false);
    }

    /// <summary>Fetch all waiting packets and decrypt them. Returns new messages.</summary>
    public async Task<List<(Contact Contact, ChatMessage Message)>> ReceiveAsync(CancellationToken ct = default)
    {
        var result = new List<(Contact, ChatMessage)>();
        var packets = await _relay.FetchAsync(Account.MailboxId, Account.ReadKey, ct).ConfigureAwait(false);
        if (packets.Count == 0) return result;

        var newPackets = new List<(Contact, ChatMessage)>();
        bool ratchetChanged = false;
        foreach (var raw in packets)
        {
            try
            {
                var parsed = Protocol.Parse(raw);
                if (parsed.Type == Protocol.TypePreKey)
                    HandlePreKey(parsed, newPackets, ref ratchetChanged);
                else
                    HandleMessage(parsed, newPackets, ref ratchetChanged);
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

        if (ratchetChanged)
        {
            foreach (var (contact, msg) in newPackets)
            {
                contact.Messages.Add(msg);
                result.Add((contact, msg));
            }
            // Save even when only part of a media transfer arrived: the ratchet state changed.
            _save();
        }
        return result;
    }

    private void HandlePreKey(ParsedPacket parsed, List<(Contact, ChatMessage)> output, ref bool ratchetChanged)
    {
        var senderHex = Bytes.BytesToHex(parsed.IdentityPublic!);
        var contact = _store.Contacts.FirstOrDefault(c => c.UserId == senderHex);
        if (contact is null) return; // Unknown sender. Drop it.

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
        contact.Ratchet = next;
        ratchetChanged = true;
        HandleEnvelope(contact, plain, output);
    }

    private void HandleMessage(ParsedPacket parsed, List<(Contact, ChatMessage)> output, ref bool ratchetChanged)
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
        ratchetChanged = true;
        HandleEnvelope(matched, plain, output);
    }

    private void HandleEnvelope(Contact contact, byte[] padded, List<(Contact, ChatMessage)> output)
    {
        var envelope = Protocol.DecodeEnvelope(padded);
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
