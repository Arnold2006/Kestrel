using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;

namespace Kestrel.Core;

/// <summary>
/// Connects the local store to the relay: sends messages, fetches and
/// decrypts packets, and sends heartbeats. The relay only sees packets.
/// </summary>
public sealed class Messenger
{
    private readonly StoreData _store;
    private readonly RelayClient _relay;
    private readonly Action _save;

    public Messenger(StoreData store, RelayClient relay, Action save)
    {
        _store = store;
        _relay = relay;
        _save = save;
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
        contact.Messages.Add(new ChatMessage { FromMe = true, Text = text, Timestamp = now });
        _save();
    }

    /// <summary>Fetch all waiting packets and decrypt them. Returns new messages.</summary>
    public async Task<List<(Contact Contact, ChatMessage Message)>> ReceiveAsync(CancellationToken ct = default)
    {
        var result = new List<(Contact, ChatMessage)>();
        var packets = await _relay.FetchAsync(Account.MailboxId, Account.ReadKey, ct).ConfigureAwait(false);
        if (packets.Count == 0) return result;

        var newPackets = new List<(Contact, ChatMessage)>();
        foreach (var raw in packets)
        {
            try
            {
                var parsed = Protocol.Parse(raw);
                if (parsed.Type == Protocol.TypePreKey)
                    HandlePreKey(parsed, newPackets);
                else
                    HandleMessage(parsed, newPackets);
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

        if (newPackets.Count > 0)
        {
            foreach (var (contact, msg) in newPackets)
            {
                contact.Messages.Add(msg);
                result.Add((contact, msg));
            }
            _save();
        }
        return result;
    }

    private void HandlePreKey(ParsedPacket parsed, List<(Contact, ChatMessage)> output)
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
        output.Add((contact, ToChatMessage(plain, fromMe: false)));
    }

    private void HandleMessage(ParsedPacket parsed, List<(Contact, ChatMessage)> output)
    {
        foreach (var contact in _store.Contacts)
        {
            if (contact.Ratchet is null) continue;
            try
            {
                var (next, plain) = DoubleRatchet.Decrypt(contact.Ratchet, parsed.RatchetPacket);
                contact.Ratchet = next;
                output.Add((contact, ToChatMessage(plain, fromMe: false)));
                return;
            }
            catch (KestrelCryptoException)
            {
                // Try the next contact.
            }
        }
    }

    private static ChatMessage ToChatMessage(byte[] padded, bool fromMe)
    {
        var envelope = Protocol.DecodeEnvelope(padded);
        return new ChatMessage
        {
            FromMe = fromMe,
            Text = envelope.Body,
            Timestamp = envelope.Timestamp > 0
                ? envelope.Timestamp
                : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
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
