using Kestrel.Core.Crypto;
using Kestrel.Core.Storage;
using Xunit;

namespace Kestrel.Core.Tests;

public class PaddingTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(251)]
    [InlineData(252)]
    [InlineData(253)]
    [InlineData(1000)]
    public void RoundTripAndSizeBucket(int length)
    {
        var data = Bytes.Random(length);
        var padded = Padding.Pad(data);
        Assert.Equal(0, padded.Length % Padding.Bucket);
        Assert.True(padded.Length >= 4 + length);
        Assert.True(padded.Length - (4 + length) < Padding.Bucket);
        Assert.Equal(data, Padding.Unpad(padded));
    }

    [Fact]
    public void HiddenLengthInSameBucket()
    {
        var a = Padding.Pad(new byte[10]);
        var b = Padding.Pad(new byte[200]);
        Assert.Equal(a.Length, b.Length);
    }

    [Fact]
    public void BadPaddedDataIsRejected()
    {
        Assert.Throws<FormatException>(() => Padding.Unpad(new byte[10]));
        var bad = new byte[Padding.Bucket];
        Bytes.WriteUInt32BE(bad, 0, 9999);
        Assert.Throws<FormatException>(() => Padding.Unpad(bad));
    }
}

public class InviteTests
{
    [Fact]
    public void InviteRoundTripAndSignatureCheck()
    {
        var account = AccountFactory.NewAccount("Alice");
        var invite = AccountFactory.MakeInvite(account);
        var code = invite.ToCode();
        Assert.StartsWith(Invite.Prefix, code);

        var parsed = Invite.Parse(code);
        Assert.Equal(account.UserId, parsed.UserId);
        Assert.Equal(account.MailboxId, parsed.MailboxId);
        Assert.Equal(account.SignedPreKeyPublic, parsed.SignedPreKey);
        Assert.Equal(account.Name, parsed.Name);
        Assert.DoesNotContain(account.ReadKey, code);
    }

    [Fact]
    public void TamperedInviteIsRejected()
    {
        var account = AccountFactory.NewAccount("Alice");
        var invite = AccountFactory.MakeInvite(account);
        // Swap the signed prekey but keep the old signature.
        var other = AccountFactory.NewAccount("Mallory");
        invite.SignedPreKey = other.SignedPreKeyPublic;
        var code = invite.ToCode();
        Assert.Throws<FormatException>(() => Invite.Parse(code));
    }

    [Fact]
    public void BadTextIsRejected()
    {
        Assert.Throws<FormatException>(() => Invite.Parse(""));
        Assert.Throws<FormatException>(() => Invite.Parse("hello"));
        Assert.Throws<FormatException>(() => Invite.Parse("kestrel1:notbase64!"));
    }

    [Fact]
    public void NullFieldsGiveFormatExceptionNotNullReference()
    {
        var invite = AccountFactory.MakeInvite(AccountFactory.NewAccount("Alice"));
        invite.SignedPreKeySig = null!;
        Assert.Throws<FormatException>(() => invite.Validate());

        var invite2 = AccountFactory.MakeInvite(AccountFactory.NewAccount("Alice"));
        invite2.SignedPreKey = null!;
        Assert.Throws<FormatException>(() => invite2.Validate());

        var invite3 = AccountFactory.MakeInvite(AccountFactory.NewAccount("Alice"));
        invite3.UserId = null!;
        Assert.Throws<FormatException>(() => invite3.Validate());
    }
}

public class X3dhTests
{
    [Fact]
    public void BothSidesDeriveTheSameSecret()
    {
        var alice = AccountFactory.NewAccount("Alice");
        var bob = AccountFactory.NewAccount("Bob");
        var bobInvite = AccountFactory.MakeInvite(bob);

        var (aResult, _) = X3dh.Initiate(
            Bytes.HexToBytes(alice.EdSecret), Bytes.HexToBytes(alice.UserId), bobInvite);

        var bResult = X3dh.Respond(
            Bytes.HexToBytes(bob.EdSecret), Bytes.HexToBytes(bob.UserId),
            Bytes.HexToBytes(bob.SignedPreKeySecret), bob.PreKeyId,
            Bytes.HexToBytes(bob.OneTimePreKeySecret), bob.OneTimePreKeyId,
            aResult.IdentityPublic, aResult.EphemeralPublic,
            aResult.SignedPreKeyId, aResult.OneTimePreKeyId);

        Assert.Equal(32, aResult.SharedSecret.Length);
        Assert.Equal(aResult.SharedSecret, bResult.SharedSecret);
        Assert.Equal(aResult.AssociatedData, bResult.AssociatedData);
    }

    [Fact]
    public void WrongRecipientKeyGivesDifferentSecret()
    {
        var alice = AccountFactory.NewAccount("Alice");
        var bob = AccountFactory.NewAccount("Bob");
        var eve = AccountFactory.NewAccount("Eve");
        var bobInvite = AccountFactory.MakeInvite(bob);

        var (aResult, _) = X3dh.Initiate(
            Bytes.HexToBytes(alice.EdSecret), Bytes.HexToBytes(alice.UserId), bobInvite);
        var eveResult = X3dh.Respond(
            Bytes.HexToBytes(eve.EdSecret), Bytes.HexToBytes(eve.UserId),
            Bytes.HexToBytes(eve.SignedPreKeySecret), eve.PreKeyId,
            Bytes.HexToBytes(eve.OneTimePreKeySecret), eve.OneTimePreKeyId,
            aResult.IdentityPublic, aResult.EphemeralPublic,
            aResult.SignedPreKeyId, aResult.OneTimePreKeyId);

        Assert.NotEqual(aResult.SharedSecret, eveResult.SharedSecret);
    }

    [Fact]
    public void WrongPreKeyIdIsRejected()
    {
        var alice = AccountFactory.NewAccount("Alice");
        var bob = AccountFactory.NewAccount("Bob");
        var invite = AccountFactory.MakeInvite(bob);
        var (aResult, _) = X3dh.Initiate(Bytes.HexToBytes(alice.EdSecret), Bytes.HexToBytes(alice.UserId), invite);

        Assert.Throws<KestrelCryptoException>(() => X3dh.Respond(
            Bytes.HexToBytes(bob.EdSecret), Bytes.HexToBytes(bob.UserId),
            Bytes.HexToBytes(bob.SignedPreKeySecret), 99,
            Bytes.HexToBytes(bob.OneTimePreKeySecret), bob.OneTimePreKeyId,
            aResult.IdentityPublic, aResult.EphemeralPublic,
            aResult.SignedPreKeyId, aResult.OneTimePreKeyId));
    }

    [Fact]
    public void InvalidIdentityKeyIsCryptoException()
    {
        var bob = AccountFactory.NewAccount("Bob");
        var badIdentity = new byte[32];
        var ephemeral = Bytes.Random(32);
        var e = Assert.Throws<KestrelCryptoException>(() => X3dh.Respond(
            Bytes.HexToBytes(bob.EdSecret), Bytes.HexToBytes(bob.UserId),
            Bytes.HexToBytes(bob.SignedPreKeySecret), bob.PreKeyId,
            Bytes.HexToBytes(bob.OneTimePreKeySecret), bob.OneTimePreKeyId,
            badIdentity, ephemeral, bob.PreKeyId, bob.OneTimePreKeyId));
        Assert.IsType<KestrelCryptoException>(e);
    }
}

public class DoubleRatchetTests
{
    private static (RatchetState Alice, RatchetState Bob) Handshake()
    {
        var alice = AccountFactory.NewAccount("Alice");
        var bob = AccountFactory.NewAccount("Bob");
        var invite = AccountFactory.MakeInvite(bob);
        var (aResult, _) = X3dh.Initiate(Bytes.HexToBytes(alice.EdSecret), Bytes.HexToBytes(alice.UserId), invite);
        var bResult = X3dh.Respond(
            Bytes.HexToBytes(bob.EdSecret), Bytes.HexToBytes(bob.UserId),
            Bytes.HexToBytes(bob.SignedPreKeySecret), bob.PreKeyId,
            Bytes.HexToBytes(bob.OneTimePreKeySecret), bob.OneTimePreKeyId,
            aResult.IdentityPublic, aResult.EphemeralPublic,
            aResult.SignedPreKeyId, aResult.OneTimePreKeyId);
        var aState = DoubleRatchet.InitInitiator(aResult, Bytes.HexToBytes(bob.SignedPreKeyPublic));
        var bState = DoubleRatchet.InitResponder(bResult,
            Bytes.HexToBytes(bob.SignedPreKeySecret), Bytes.HexToBytes(bob.SignedPreKeyPublic));
        return (aState, bState);
    }

    [Fact]
    public void BackAndForthConversation()
    {
        var (alice, bob) = Handshake();

        // Alice sends 3, Bob reads 3.
        for (int i = 0; i < 3; i++)
        {
            byte[] p;
            (alice, p) = DoubleRatchet.Encrypt(alice, Pad($"alice {i}"));
            (bob, var pt) = DoubleRatchet.Decrypt(bob, p);
            Assert.Equal($"alice {i}", Unpad(pt));
        }
        // Bob replies 2, Alice reads 2 (this triggers the DH ratchet on both sides).
        for (int i = 0; i < 2; i++)
        {
            byte[] p;
            (bob, p) = DoubleRatchet.Encrypt(bob, Pad($"bob {i}"));
            (alice, var pt) = DoubleRatchet.Decrypt(alice, p);
            Assert.Equal($"bob {i}", Unpad(pt));
        }
        // Alice sends again.
        byte[] last;
        (alice, last) = DoubleRatchet.Encrypt(alice, Pad("again"));
        (bob, var plain) = DoubleRatchet.Decrypt(bob, last);
        Assert.Equal("again", Unpad(plain));
    }

    [Fact]
    public void OutOfOrderMessagesDecrypt()
    {
        var (alice, bob) = Handshake();
        var packets = new List<byte[]>();
        for (int i = 0; i < 5; i++)
        {
            (alice, var p) = DoubleRatchet.Encrypt(alice, Pad($"m{i}"));
            packets.Add(p);
        }
        // Deliver 4, 1, 3, 0, 2.
        foreach (var idx in new[] { 4, 1, 3, 0, 2 })
        {
            (bob, var pt) = DoubleRatchet.Decrypt(bob, packets[idx]);
            Assert.Equal($"m{idx}", Unpad(pt));
        }
        // A replayed packet must fail.
        Assert.Throws<KestrelCryptoException>(() => DoubleRatchet.Decrypt(bob, packets[2]));
    }

    [Fact]
    public void TamperedPacketIsRejected()
    {
        var (alice, bob) = Handshake();
        (alice, var p) = DoubleRatchet.Encrypt(alice, Pad("secret"));
        p[^1] ^= 0x01;
        Assert.Throws<KestrelCryptoException>(() => DoubleRatchet.Decrypt(bob, p));
    }

    [Fact]
    public void WrongRecipientCannotDecrypt()
    {
        var (alice, _) = Handshake();
        var (_, other) = Handshake();
        (alice, var p) = DoubleRatchet.Encrypt(alice, Pad("secret"));
        Assert.Throws<KestrelCryptoException>(() => DoubleRatchet.Decrypt(other, p));
    }

    [Fact]
    public void StateDoesNotChangeOnFailedDecrypt()
    {
        var (alice, bob) = Handshake();
        (alice, var good) = DoubleRatchet.Encrypt(alice, Pad("good"));
        var bad = (byte[])good.Clone();
        bad[^2] ^= 0x80;
        Assert.Throws<KestrelCryptoException>(() => DoubleRatchet.Decrypt(bob, bad));
        // Bob can still decrypt the real packet.
        (bob, var pt) = DoubleRatchet.Decrypt(bob, good);
        Assert.Equal("good", Unpad(pt));
    }

    [Fact]
    public void HighPriorityMessageAfterFullMailboxQueueDecrypts()
    {
        var (alice, bob) = Handshake();
        // The last packet skips 10,000 queued packets, like a full default mailbox.
        const int count = 10001;
        byte[] first = Array.Empty<byte>(), middle = Array.Empty<byte>(), last = Array.Empty<byte>();
        for (int i = 0; i < count; i++)
        {
            (alice, var p) = DoubleRatchet.Encrypt(alice, Pad($"m{i}"));
            if (i == 0) first = p;
            if (i == count / 2) middle = p;
            last = p;
        }

        // The last message arrives first, ahead of the other packets.
        (bob, var pt) = DoubleRatchet.Decrypt(bob, last);
        Assert.Equal($"m{count - 1}", Unpad(pt));

        // The skipped packets still decrypt later.
        (bob, var firstPt) = DoubleRatchet.Decrypt(bob, first);
        Assert.Equal("m0", Unpad(firstPt));
        (bob, var middlePt) = DoubleRatchet.Decrypt(bob, middle);
        Assert.Equal($"m{count / 2}", Unpad(middlePt));
    }

    [Fact]
    public void MessageBeyondSkipLimitIsRejected()
    {
        var (alice, bob) = Handshake();
        // 10,502 packets: the last skips 10,501 keys, one more than MaxSkip.
        const int count = 10502;
        byte[] last = Array.Empty<byte>();
        for (int i = 0; i < count; i++)
        {
            (alice, last) = DoubleRatchet.Encrypt(alice, Pad($"m{i}"));
        }
        Assert.Throws<KestrelCryptoException>(() => DoubleRatchet.Decrypt(bob, last));
    }

    private static byte[] Pad(string s) => Padding.Pad(System.Text.Encoding.UTF8.GetBytes(s));
    private static string Unpad(byte[] b) => System.Text.Encoding.UTF8.GetString(Padding.Unpad(b));
}

public class ProtocolTests
{
    [Fact]
    public void EnvelopeRoundTrip()
    {
        var padded = Protocol.EncodeEnvelope(new ChatEnvelope { Body = "hi", Timestamp = 123 });
        var env = Protocol.DecodeEnvelope(padded);
        Assert.Equal("hi", env.Body);
        Assert.Equal(123, env.Timestamp);
    }

    [Fact]
    public void PacketRoundTripAndBadMagicRejected()
    {
        var account = AccountFactory.NewAccount("Bob");
        var invite = AccountFactory.MakeInvite(account);
        var alice = AccountFactory.NewAccount("Alice");
        var (x3dh, _) = X3dh.Initiate(Bytes.HexToBytes(alice.EdSecret), Bytes.HexToBytes(alice.UserId), invite);
        var packet = Protocol.BuildPreKeyPacket(x3dh, new byte[] { 1, 2, 3 });
        var parsed = Protocol.Parse(packet);
        Assert.Equal(Protocol.TypePreKey, parsed.Type);
        Assert.Equal(alice.UserId, Bytes.BytesToHex(parsed.IdentityPublic!));
        Assert.Equal(new byte[] { 1, 2, 3 }, parsed.RatchetPacket);

        Assert.Throws<KestrelCryptoException>(() => Protocol.Parse(new byte[] { 1, 2, 3, 4 }));
    }
}
