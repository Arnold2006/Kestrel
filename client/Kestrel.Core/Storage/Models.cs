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
    public uint PreKeyId { get; set; } = 1;
    public string SignedPreKeyPublic { get; set; } = "";
    public string SignedPreKeySecret { get; set; } = "";
    public uint OneTimePreKeyId { get; set; } = 1;
    public string OneTimePreKeyPublic { get; set; } = "";
    public string OneTimePreKeySecret { get; set; } = "";
}

public sealed class ChatMessage
{
    public bool FromMe { get; set; }
    public string Text { get; set; } = "";
    public long Timestamp { get; set; }
    /// <summary>"text", "image" or "video".</summary>
    public string Kind { get; set; } = "text";
    /// <summary>ID of the encrypted media file in the user folder.</summary>
    public string MediaId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Mime { get; set; } = "";
    public long Size { get; set; }

    [JsonIgnore] public bool IsMedia => Kind is "image" or "video";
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
    public List<ChatMessage> Messages { get; set; } = new();
    /// <summary>True while Kestrel must send this contact a request with your invite.</summary>
    public bool ContactRequestPending { get; set; }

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

public sealed class StoreData
{
    public int Version { get; set; } = 1;
    public AccountData? Account { get; set; }
    public List<Contact> Contacts { get; set; } = new();
}

public static class AccountFactory
{
    public static AccountData NewAccount(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) name = "Me";
        if (name.Length > 40) name = name[..40];

        var (edPub, edSecret) = SodiumBox.NewIdentity();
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
