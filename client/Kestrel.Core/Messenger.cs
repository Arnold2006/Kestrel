using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;

namespace Kestrel.Core;

/// <summary>Step of one receive call: fetching packets from the server, or processing them.</summary>
public enum ReceivePhase
{
    Fetching,
    Processing,
}

/// <summary>Progress of one receive call. Processing reports the current packet and media chunk.</summary>
public sealed record ReceiveProgress(
    ReceivePhase Phase,
    int BatchCount = 0,
    int Processed = 0,
    int Messages = 0,
    int FilesCompleted = 0,
    string FileName = "",
    string FileKind = "",
    int FileChunk = 0,
    int FileChunksTotal = 0,
    bool FileFinished = false);

/// <summary>Result of one receive call: new messages, contacts, group invites and group changes.</summary>
public sealed class ReceiveResult
{
    public List<(Contact Contact, ChatMessage Message)> Messages { get; } = new();
    public List<Contact> AddedContacts { get; } = new();
    public List<Contact> RemovedContacts { get; } = new();
    public List<string> RemovedMediaIds { get; } = new();
    public List<GroupInvite> AddedGroupInvites { get; } = new();
    public List<GroupInvite> ChangedGroupInvites { get; } = new();
    public List<string> RemovedInviteGroupIds { get; } = new();
    public List<Group> ChangedGroups { get; } = new();
    public List<(Group Group, ChatMessage Message)> GroupMessages { get; } = new();
    public int PacketsReceived { get; internal set; }
    public int PacketsProcessed { get; internal set; }
    public int FilesCompleted { get; internal set; }
    /// <summary>Number of media files that have some chunks but are not complete yet.</summary>
    public int PendingFiles { get; internal set; }
    /// <summary>True when the batch reached the server fetch limit. More packets may be waiting.</summary>
    public bool BatchFull { get; internal set; }
}

/// <summary>Result of one group text send: how many members got it.</summary>
public sealed record GroupSendResult(ChatMessage Message, int Sent, int Total);

/// <summary>Result of the notices sent to contacts and groups before account deletion.</summary>
public sealed class AccountDeletionNoticeResult
{
    public int ContactsTotal { get; internal set; }
    public int ContactsNotified { get; internal set; }
    public List<string> FailedContactNames { get; } = new();
    public int GroupMembersTotal { get; internal set; }
    public int GroupMembersNotified { get; internal set; }
    public List<string> FailedGroupNames { get; } = new();
}

/// <summary>Step of a multi-file media send.</summary>
public enum MediaBatchStage
{
    Preparing,
    Sending,
    Waiting,
    FileSent,
}

/// <summary>Progress of a multi-file media send for one file.</summary>
public sealed record MediaBatchProgress(
    MediaBatchStage Stage,
    int FileIndex,
    int FileCount,
    string FileName,
    string Kind,
    int Chunk = 0,
    int Chunks = 0,
    int SentMembers = 0,
    int TotalMembers = 0,
    bool IsGroup = false);

/// <summary>Result of a multi-file media send.</summary>
public sealed class MediaBatchResult
{
    public int TotalFiles { get; init; }
    public int SentFiles { get; init; }
    /// <summary>Index of the file that failed, or -1 when no file failed.</summary>
    public int FailedIndex { get; init; } = -1;
    public string FailedFileName { get; init; } = "";
    public string Error { get; init; } = "";
    /// <summary>True when the send stopped because the session ended.</summary>
    public bool Stopped { get; init; }
    public bool GroupIncomplete { get; init; }
    /// <summary>Worst member count across the group files that were sent.</summary>
    public int WorstGroupSentMembers { get; init; }
    public int GroupMembersTotal { get; init; }
}

/// <summary>Online state and last heartbeat time of one contact.</summary>
public sealed record ContactPresence(bool Online, long? LastSeen);

/// <summary>One prepared outgoing image, video or file transfer. Send its chunks with
/// <see cref="Messenger.SendNextMediaChunkAsync"/>. The caller can do other work
/// (for example send a text message) between chunks.</summary>
public sealed class OutgoingMedia
{
    internal Contact? Contact;
    internal Group? Group;
    internal List<Contact>? GroupRecipients;
    internal string Kind = "";
    internal string FileName = "";
    internal string Mime = "";
    internal string Caption = "";
    internal byte[] Data = Array.Empty<byte>();
    internal long Timestamp;
    public string MediaId { get; internal set; } = "";
    public int TotalChunks { get; internal set; }
    public int SentChunks { get; internal set; }
    /// <summary>For a group transfer: how many members got every chunk so far.</summary>
    public int SentMembers { get; internal set; }
    public int TotalMembers { get; internal set; }
}

/// <summary>
/// Connects the local store to the relay: sends messages, fetches and
/// decrypts packets, and sends heartbeats. The relay only sees packets.
/// Images, videos and archive files are split into encrypted chunks, one packet per chunk,
/// and saved encrypted in the user's media folder.
/// </summary>
public sealed class Messenger
{
    internal const string ContactRequestType = "contact_request";
    internal const string ContactRemoveType = "contact_remove";
    /// <summary>The server returns at most 8 packets in one fetch.</summary>
    public const int MaxPacketsPerFetch = 8;
    private readonly StoreData _store;
    private readonly RelayClient _relay;
    private readonly Action _save;
    private readonly MediaStore? _media;
    private readonly InboundProcessor _inbound;
    private readonly RetryTracker _contactRequestRetries = new();
    private readonly RetryTracker _contactRemoveRetries = new();
    private readonly RetryTracker _profileRetries = new();
    private readonly HashSet<string> _missingProfileRequested = new(StringComparer.OrdinalIgnoreCase);
    private readonly RetryTracker _profileRequestRetries = new();
    private readonly RetryTracker _groupRetries = new();
    private readonly Func<DateTimeOffset> _now;

    public Messenger(StoreData store, RelayClient relay, Action save, MediaStore? media = null,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store;
        _relay = relay;
        _save = save;
        _media = media;
        _now = clock ?? (() => DateTimeOffset.UtcNow);
        _inbound = new InboundProcessor(store, relay, save, media, _now);
    }

    public AccountData Account => _store.Account ?? throw new InvalidOperationException("No account loaded.");

    /// <summary>The account with a deposit rate key. Old accounts get one on first use.</summary>
    private AccountData SigningAccount()
    {
        var account = Account;
        if (AccountFactory.EnsureRateKey(account)) _save();
        return account;
    }

    /// <summary>Create the account mailbox on the relay if it does not exist yet.</summary>
    public Task EnsureMailboxAsync(CancellationToken ct = default) =>
        _relay.EnsureMailboxAsync(Account.MailboxId, Account.ReadKey, ct);

    public async Task SendTextAsync(Contact contact, string text, CancellationToken ct = default)
    {
        text = text ?? "";
        if (text.Length == 0) return;
        await EnsureContactRequestAsync(contact, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var envelope = Protocol.EncodeEnvelope(new ChatEnvelope { Type = "text", Body = text, Timestamp = now });
        await EncryptAndDepositAsync(contact, envelope, ct, highPriority: true).ConfigureAwait(false);
        contact.Messages.Add(new ChatMessage { FromMe = true, Text = text, Timestamp = now });
        _save();
    }

    /// <summary>
    /// Validate one image, video or archive file and save it encrypted in the sender's media
    /// folder. Call this before the first chunk. It does no network work.
    /// </summary>
    public OutgoingMedia PrepareMedia(Contact contact, byte[] data, string kind, string fileName, string mime,
        string caption = "")
    {
        if (contact is null) throw new ArgumentNullException(nameof(contact));
        return PrepareMediaCore(contact, null, data, kind, fileName, mime, caption);
    }

    /// <summary>
    /// Validate one image, video or archive file for a group and save it encrypted in the
    /// sender's media folder. Call it before the first chunk. It does no
    /// network work. Each member gets sealed copies of the chunks.
    /// </summary>
    public OutgoingMedia PrepareGroupMedia(Group group, byte[] data, string kind, string fileName, string mime,
        string caption = "")
    {
        if (group is null) throw new ArgumentNullException(nameof(group));
        if (!_store.Groups.Contains(group)) throw new ArgumentException("The group is not in your list.");
        return PrepareMediaCore(null, group, data, kind, fileName, mime, caption);
    }

    private OutgoingMedia PrepareMediaCore(Contact? contact, Group? group, byte[] data, string kind, string fileName,
        string mime, string caption)
    {
        if (data is null || data.Length == 0) throw new ArgumentException("The file is empty.");
        if (data.Length > MediaLimits.MaxMediaBytes)
            throw new ArgumentException($"The file is too large. Use a file up to {MediaLimits.MaxMediaMegabytes} MB.");
        if (!MediaTypes.IsAllowed(kind, mime)) throw new ArgumentException("This file type is not supported.");
        if (_media is null) throw new InvalidOperationException("Media storage is not ready.");

        var name = MediaTypes.CleanFileName(fileName);
        caption = (caption ?? "").Trim();
        if (caption.Length > 1000) caption = caption[..1000];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var mediaId = Bytes.BytesToHex(Bytes.Random(16));
        _media.Save(mediaId, data);
        var transfer = new OutgoingMedia
        {
            Contact = contact,
            Group = group,
            Kind = kind,
            FileName = name,
            Mime = mime,
            Caption = caption,
            Data = data,
            Timestamp = now,
            MediaId = mediaId,
            TotalChunks = (int)((data.LongLength + MediaLimits.ChunkBytes - 1) / MediaLimits.ChunkBytes),
        };
        if (group is not null)
        {
            var others = group.Members.Count(m => !IsSelf(m));
            transfer.TotalMembers = others;
            transfer.SentMembers = others;
        }
        return transfer;
    }

    /// <summary>Delete the sealed copy of a prepared transfer when it was not sent.</summary>
    public void CancelMedia(OutgoingMedia transfer)
    {
        if (transfer is null) throw new ArgumentNullException(nameof(transfer));
        if (_media is null || !MediaStore.IsValidMediaId(transfer.MediaId)) return;
        if (_store.IsMediaUsed(transfer.MediaId)) return;
        try { _media.Delete(transfer.MediaId); } catch { /* best effort */ }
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
        if (transfer.Group is not null) throw new InvalidOperationException("Use the group send method for a group transfer.");
        var contact = transfer.Contact ?? throw new InvalidOperationException("This is not a direct transfer.");
        if (!_store.Contacts.Contains(contact) || contact.GroupOnly)
            throw new InvalidOperationException("The contact is not in your list.");
        if (transfer.SentChunks >= transfer.TotalChunks) return null;
        await EnsureContactRequestAsync(contact, ct).ConfigureAwait(false);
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
        // A 429 is thrown to the caller, so the rate-limit wait runs outside the send lock.
        await EncryptAndDepositAsync(contact, Protocol.EncodeEnvelope(envelope), ct, waitOnRateLimit: false).ConfigureAwait(false);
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
        contact.Messages.Add(message);
        _save();
        return message;
    }

    /// <summary>
    /// Encrypt and deposit the next chunk of a prepared group transfer to every
    /// member. Returns the new group message on the last chunk, otherwise null.
    /// A member that cannot get a chunk is skipped; SentMembers shows how many
    /// members got every chunk so far.
    /// </summary>
    public async Task<ChatMessage?> SendNextGroupMediaChunkAsync(OutgoingMedia transfer, CancellationToken ct = default)
    {
        if (transfer is null) throw new ArgumentNullException(nameof(transfer));
        var group = transfer.Group ?? throw new InvalidOperationException("This is not a group transfer.");
        if (!_store.Groups.Contains(group)) throw new InvalidOperationException("The group is not in your list.");
        if (transfer.SentChunks >= transfer.TotalChunks) return null;

        if (transfer.SentChunks == 0)
        {
            var recipients = new List<Contact>();
            var total = 0;
            var ready = 0;
            foreach (var member in group.Members.ToList())
            {
                if (IsSelf(member)) continue;
                total++;
                try
                {
                    if (IsPendingInvite(group, member.UserId))
                        await SendGroupInviteAsync(group, member, ct).ConfigureAwait(false);
                    recipients.Add(GetOrCreateGroupPeer(member));
                    ready++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _save();
                    throw;
                }
                catch
                {
                    // This member cannot get the group now. The others still can.
                }
            }
            transfer.TotalMembers = total;
            transfer.SentMembers = ready;
            transfer.GroupRecipients = recipients;
            if (recipients.Count == 0)
                throw new InvalidOperationException("The group media was not sent.");
        }

        var targets = transfer.GroupRecipients ?? new List<Contact>();
        if (targets.Count == 0) throw new InvalidOperationException("The group media was not sent.");
        var index = transfer.SentChunks;
        var offset = index * MediaLimits.ChunkBytes;
        var len = Math.Min(MediaLimits.ChunkBytes, transfer.Data.Length - offset);
        var chunk = new byte[len];
        Buffer.BlockCopy(transfer.Data, offset, chunk, 0, len);
        var envelope = new ChatEnvelope
        {
            Type = "group_media_chunk",
            GroupId = group.Id,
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
        var encoded = Protocol.EncodeEnvelope(envelope);
        var ok = 0;
        Exception? lastError = null;
        foreach (var target in targets)
        {
            try
            {
                await EncryptAndDepositAsync(target, encoded, ct, waitOnRateLimit: false).ConfigureAwait(false);
                ok++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _save();
                throw;
            }
            catch (RelayException ex) when (ex.StatusCode is 507 or 429)
            {
                // Retry this chunk for the group when a member mailbox is full or rate limited.
                _save();
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }
        transfer.SentMembers = Math.Min(transfer.SentMembers, ok);
        if (ok == 0)
            throw lastError ?? new InvalidOperationException("The group media was not sent.");
        transfer.SentChunks++;
        _save();
        if (transfer.SentChunks < transfer.TotalChunks) return null;

        var message = new ChatMessage
        {
            FromMe = true,
            FromUserId = Account.UserId.ToLowerInvariant(),
            SenderName = Account.Name,
            Kind = transfer.Kind,
            MediaId = transfer.MediaId,
            FileName = transfer.FileName,
            Mime = transfer.Mime,
            Size = transfer.Data.LongLength,
            Text = transfer.Caption,
            Timestamp = transfer.Timestamp,
        };
        group.Messages.Add(message);
        _save();
        return message;
    }

    /// <summary>
    /// Send one image, video or archive file. The file is saved encrypted in the sender's
    /// media folder first, then sent as ordered encrypted chunks. A finished
    /// message holds only the media details in the vault.
    /// </summary>
    public async Task SendMediaAsync(Contact contact, byte[] data, string kind, string fileName, string mime,
        string caption = "", Action<int, int>? progress = null, CancellationToken ct = default)
    {
        var transfer = PrepareMedia(contact, data, kind, fileName, mime, caption);
        try
        {
            while (transfer.SentChunks < transfer.TotalChunks)
            {
                try
                {
                    await SendNextMediaChunkAsync(transfer, ct).ConfigureAwait(false);
                }
                catch (RelayException ex) when (ex.StatusCode == 507)
                {
                    await Task.Delay(TimeSpan.FromSeconds(MediaLimits.MailboxFullRetrySeconds), ct).ConfigureAwait(false);
                    continue;
                }
                catch (RelayException ex) when (ex.StatusCode == 429)
                {
                    await Task.Delay(_relay.RateLimitWait(ex.RetryAfter), ct).ConfigureAwait(false);
                    continue;
                }
                progress?.Invoke(transfer.SentChunks, transfer.TotalChunks);
            }
        }
        catch
        {
            CancelMedia(transfer);
            throw;
        }
    }

    /// <summary>
    /// Send several chosen image, video or archive files one after another.
    /// Each file is saved encrypted and sent as its own message. If one file
    /// fails, the files before it stay sent and the batch stops. The progress
    /// callback runs on the calling thread. <paramref name="runLocked"/> runs
    /// one network step under the caller's send lock.
    /// </summary>
    public async Task<MediaBatchResult> SendMediaFilesAsync(
        Contact? contact, Group? group, IReadOnlyList<SelectedMediaFile> files,
        Func<Func<Task>, Task> runLocked,
        Func<bool>? canContinue = null,
        Action<MediaBatchProgress>? progress = null,
        Func<TimeSpan, Task>? delay = null,
        Action<string>? transferStarted = null,
        Action<string>? transferFinished = null,
        CancellationToken ct = default)
    {
        if (contact is null && group is null) throw new ArgumentException("Choose a contact or a group.");
        if (files is null) throw new ArgumentNullException(nameof(files));
        if (runLocked is null) throw new ArgumentNullException(nameof(runLocked));
        canContinue ??= () => true;
        delay ??= span => Task.Delay(span, ct);
        var totalFiles = files.Count;
        var sentFiles = 0;
        var groupIncomplete = false;
        var worstGroupSent = int.MaxValue;
        var groupMembersTotal = 0;

        MediaBatchResult Stopped() => new()
        {
            TotalFiles = totalFiles,
            SentFiles = sentFiles,
            Stopped = true,
            GroupIncomplete = groupIncomplete,
            WorstGroupSentMembers = worstGroupSent == int.MaxValue ? 0 : worstGroupSent,
            GroupMembersTotal = groupMembersTotal,
        };
        MediaBatchResult Failed(int index, string fileName, string error) => new()
        {
            TotalFiles = totalFiles,
            SentFiles = sentFiles,
            FailedIndex = index,
            FailedFileName = fileName,
            Error = error,
            GroupIncomplete = groupIncomplete,
            WorstGroupSentMembers = worstGroupSent == int.MaxValue ? 0 : worstGroupSent,
            GroupMembersTotal = groupMembersTotal,
        };

        for (var index = 0; index < totalFiles; index++)
        {
            if (!canContinue()) return Stopped();
            var file = files[index];
            var isGroup = group is not null;
            OutgoingMedia? transfer = null;
            var sent = false;
            try
            {
                progress?.Invoke(new MediaBatchProgress(MediaBatchStage.Preparing, index, totalFiles,
                    file.FileName, file.Kind, IsGroup: isGroup));
                var bytes = await File.ReadAllBytesAsync(file.Path, ct);
                // Seal the file and prepare the transfer off the UI thread.
                transfer = await Task.Run(() => group is not null
                    ? PrepareGroupMedia(group, bytes, file.Kind, file.FileName, file.Mime, "")
                    : PrepareMedia(contact!, bytes, file.Kind, file.FileName, file.Mime, ""), ct);
                transferStarted?.Invoke(transfer.MediaId);
                var total = transfer.TotalChunks;
                while (transfer.SentChunks < total)
                {
                    if (!canContinue()) return Stopped();
                    var mailboxFull = false;
                    var rateWait = TimeSpan.Zero;
                    await runLocked(async () =>
                    {
                        if (!canContinue()) return;
                        try
                        {
                            if (group is not null) await SendNextGroupMediaChunkAsync(transfer);
                            else await SendNextMediaChunkAsync(transfer);
                        }
                        catch (RelayException ex) when (ex.StatusCode == 507)
                        {
                            // The receiver mailbox is full. Release the lock and wait for it to drain.
                            mailboxFull = true;
                        }
                        catch (RelayException ex) when (ex.StatusCode == 429)
                        {
                            // The server rate limit was reached. Release the lock and wait as asked.
                            rateWait = _relay.RateLimitWait(ex.RetryAfter);
                        }
                    });
                    if (!canContinue()) return Stopped();
                    if (mailboxFull)
                    {
                        progress?.Invoke(new MediaBatchProgress(MediaBatchStage.Waiting, index, totalFiles,
                            file.FileName, file.Kind, transfer.SentChunks, total,
                            transfer.SentMembers, transfer.TotalMembers, isGroup));
                        await delay(TimeSpan.FromSeconds(MediaLimits.MailboxFullRetrySeconds));
                        continue;
                    }
                    if (rateWait > TimeSpan.Zero)
                    {
                        await delay(rateWait);
                        continue;
                    }
                    progress?.Invoke(new MediaBatchProgress(MediaBatchStage.Sending, index, totalFiles,
                        file.FileName, file.Kind, transfer.SentChunks, total,
                        transfer.SentMembers, transfer.TotalMembers, isGroup));
                    await Task.Yield();
                }
                if (!canContinue()) return Stopped();
                sent = true;
                sentFiles++;
                if (group is not null)
                {
                    groupMembersTotal = Math.Max(groupMembersTotal, transfer.TotalMembers);
                    worstGroupSent = Math.Min(worstGroupSent, transfer.SentMembers);
                    if (transfer.SentMembers < transfer.TotalMembers) groupIncomplete = true;
                }
                progress?.Invoke(new MediaBatchProgress(MediaBatchStage.FileSent, index, totalFiles,
                    file.FileName, file.Kind, total, total,
                    transfer.SentMembers, transfer.TotalMembers, isGroup));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Stopped();
            }
            catch (Exception ex)
            {
                return Failed(index, file.FileName, ex.Message);
            }
            finally
            {
                if (transfer is not null)
                {
                    transferFinished?.Invoke(transfer.MediaId);
                    if (!sent) CancelMedia(transfer);
                }
            }
        }

        return new MediaBatchResult
        {
            TotalFiles = totalFiles,
            SentFiles = sentFiles,
            GroupIncomplete = groupIncomplete,
            WorstGroupSentMembers = worstGroupSent == int.MaxValue ? 0 : worstGroupSent,
            GroupMembersTotal = groupMembersTotal,
        };
    }

    /// <summary>Make a new local group with contacts from your list. Invites go out with
    /// <see cref="SendPendingGroupInvitesAsync"/>.</summary>
    public Group CreateGroup(string name, IReadOnlyList<Contact> members)
    {
        var group = Group.Create(_store, name, members, _now().ToUnixTimeSeconds());
        _save();
        return group;
    }

    /// <summary>
    /// Send one group text to every other member. Each member gets a sealed
    /// copy through the one-to-one session. A pending group invite goes first.
    /// The message is saved in your own group history when at least one member
    /// got it. Returns how many members got the message.
    /// </summary>
    public async Task<GroupSendResult> SendGroupTextAsync(Group group, string text, CancellationToken ct = default)
    {
        if (group is null) throw new ArgumentNullException(nameof(group));
        if (!_store.Groups.Contains(group)) throw new InvalidOperationException("The group is not in your list.");
        text = text ?? "";
        if (text.Length == 0) throw new ArgumentException("Write a message.");
        if (text.Length > 8000) throw new ArgumentException("The message is too long.");

        var now = _now().ToUnixTimeSeconds();
        var envelope = Protocol.EncodeEnvelope(new ChatEnvelope
        {
            Type = "group_text",
            GroupId = group.Id,
            Body = text,
            Timestamp = now,
        });
        var sent = 0;
        var total = 0;
        Exception? lastError = null;
        foreach (var member in group.Members.ToList())
        {
            if (IsSelf(member)) continue;
            total++;
            try
            {
                if (IsPendingInvite(group, member.UserId))
                    await SendGroupInviteAsync(group, member, ct).ConfigureAwait(false);
                var contact = GetOrCreateGroupPeer(member);
                await EncryptAndDepositAsync(contact, envelope, ct, highPriority: true).ConfigureAwait(false);
                sent++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _save();
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }
        if (total == 0) throw new InvalidOperationException("The group has no other members.");
        if (sent == 0) throw lastError ?? new InvalidOperationException("The group message was not sent.");
        var message = new ChatMessage
        {
            FromMe = true,
            FromUserId = Account.UserId.ToLowerInvariant(),
            SenderName = Account.Name,
            Text = text,
            Timestamp = now,
        };
        group.Messages.Add(message);
        _save();
        return new GroupSendResult(message, sent, total);
    }

    /// <summary>
    /// Send the group invite to one member as a sealed packet. A pending contact
    /// request goes first. Returns true when a packet was sent. Call it under the
    /// send lock.
    /// </summary>
    public async Task<bool> SendGroupInviteAsync(Group group, Invite member, CancellationToken ct = default)
    {
        if (group is null) throw new ArgumentNullException(nameof(group));
        if (member is null) throw new ArgumentNullException(nameof(member));
        if (!_store.Groups.Contains(group)) throw new InvalidOperationException("The group is not in your list.");
        var userId = member.UserId.ToLowerInvariant();
        if (!IsPendingInvite(group, userId)) return false;
        var contact = _store.Contacts.FirstOrDefault(c => string.Equals(c.UserId, userId, StringComparison.OrdinalIgnoreCase));
        if (contact is null) throw new InvalidOperationException("The contact is not in your list.");
        await EnsureContactRequestAsync(contact, ct).ConfigureAwait(false);
        var envelope = Protocol.EncodeEnvelope(new ChatEnvelope
        {
            Type = "group_invite",
            Timestamp = _now().ToUnixTimeSeconds(),
            GroupId = group.Id,
            GroupName = group.Name,
            GroupMembers = group.Members.ToList(),
        });
        await EncryptAndDepositAsync(contact, envelope, ct, highPriority: true).ConfigureAwait(false);
        group.PendingInvites.RemoveAll(x => string.Equals(x, userId, StringComparison.OrdinalIgnoreCase));
        _save();
        return true;
    }

    /// <summary>Send pending group invites. Returns how many were sent.</summary>
    public async Task<int> SendPendingGroupInvitesAsync(CancellationToken ct = default)
    {
        var sent = 0;
        var now = _now();
        foreach (var group in _store.Groups.ToList())
        {
            foreach (var userId in group.PendingInvites.ToList())
            {
                var member = group.Members.FirstOrDefault(m =>
                    string.Equals(m.UserId, userId, StringComparison.OrdinalIgnoreCase));
                if (member is null)
                {
                    group.PendingInvites.RemoveAll(x => string.Equals(x, userId, StringComparison.OrdinalIgnoreCase));
                    _save();
                    continue;
                }
                var key = group.Id + ":" + userId.ToLowerInvariant();
                if (_groupRetries.IsWaiting(key, now)) continue;
                try
                {
                    if (await SendGroupInviteAsync(group, member, ct).ConfigureAwait(false)) sent++;
                    _groupRetries.Reset(key);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return sent;
                }
                catch (Exception)
                {
                    // The network is not ready. Wait longer between tries up to five minutes.
                    _groupRetries.Fail(key, now);
                }
            }
        }
        return sent;
    }

    /// <summary>
    /// Send leave notices for groups you declined or left to the other members.
    /// Returns how many members got a notice.
    /// </summary>
    public async Task<int> SendPendingGroupLeavesAsync(CancellationToken ct = default)
    {
        var sent = 0;
        var now = _now();
        foreach (var notice in _store.PendingGroupLeaves.ToList())
        {
            if (notice.Members.Count == 0)
            {
                _store.PendingGroupLeaves.Remove(notice);
                _save();
                continue;
            }
            foreach (var member in notice.Members.ToList())
            {
                if (IsSelf(member))
                {
                    notice.Members.Remove(member);
                    _save();
                    continue;
                }
                var key = "leave:" + notice.GroupId + ":" + member.UserId.ToLowerInvariant();
                if (_groupRetries.IsWaiting(key, now)) continue;
                try
                {
                    var contact = GetOrCreateGroupPeer(member);
                    var envelope = Protocol.EncodeEnvelope(new ChatEnvelope
                    {
                        Type = "group_leave",
                        GroupId = notice.GroupId,
                        Timestamp = now.ToUnixTimeSeconds(),
                    });
                    await EncryptAndDepositAsync(contact, envelope, ct, highPriority: true).ConfigureAwait(false);
                    notice.Members.RemoveAll(m => string.Equals(m.UserId, member.UserId, StringComparison.OrdinalIgnoreCase));
                    _save();
                    sent++;
                    _groupRetries.Reset(key);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return sent;
                }
                catch (Exception)
                {
                    // The network is not ready. Wait longer between tries up to five minutes.
                    _groupRetries.Fail(key, now);
                }
            }
            if (notice.Members.Count == 0)
            {
                _store.PendingGroupLeaves.Remove(notice);
                _save();
            }
        }
        return sent;
    }

    /// <summary>
    /// Send removal notices for contacts you removed to those contacts. Each
    /// notice uses a new sealed session, so it also works after the contact
    /// record is gone. Returns how many notices were sent.
    /// </summary>
    public async Task<int> SendPendingContactRemovesAsync(CancellationToken ct = default)
    {
        var sent = 0;
        var now = _now();
        foreach (var target in _store.PendingContactRemoves.ToList())
        {
            var key = "remove:" + target.UserId.ToLowerInvariant();
            if (_contactRemoveRetries.IsWaiting(key, now)) continue;
            try
            {
                var peer = NoticePeer(target);
                var envelope = Protocol.EncodeEnvelope(new ChatEnvelope
                {
                    Type = ContactRemoveType,
                    Timestamp = now.ToUnixTimeSeconds(),
                });
                await EncryptAndDepositAsync(peer, envelope, ct, highPriority: true).ConfigureAwait(false);
                _store.PendingContactRemoves.RemoveAll(x =>
                    string.Equals(x.UserId, target.UserId, StringComparison.OrdinalIgnoreCase));
                _save();
                sent++;
                _contactRemoveRetries.Reset(key);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return sent;
            }
            catch (Exception)
            {
                // The network is not ready. Wait longer between tries up to five minutes.
                _contactRemoveRetries.Fail(key, now);
            }
        }
        return sent;
    }

    /// <summary>
    /// Tell your contacts that you removed them and tell group members that you
    /// left, before the account is deleted. A failed send does not stop the
    /// others. The result names the contacts and groups that could not be told.
    /// </summary>
    public async Task<AccountDeletionNoticeResult> SendAccountDeletionNoticesAsync(CancellationToken ct = default)
    {
        var result = new AccountDeletionNoticeResult();
        var now = _now();
        var contacts = _store.Contacts.Where(c => !c.GroupOnly).ToList();
        result.ContactsTotal = contacts.Count;
        var groupNotices = new List<(string GroupName, string GroupId, Invite Member)>();
        foreach (var group in _store.Groups.ToList())
        {
            foreach (var member in group.Members)
            {
                if (!IsSelf(member)) groupNotices.Add((group.Name, group.Id, member));
            }
        }
        foreach (var invite in _store.GroupInvites.ToList())
        {
            foreach (var member in invite.Members)
            {
                if (!IsSelf(member)) groupNotices.Add((invite.GroupName, invite.GroupId, member));
            }
        }
        result.GroupMembersTotal = groupNotices.Count;

        var failedGroups = new List<string>();
        var failedGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddFailedGroup(string name, string id)
        {
            var label = GroupLabel(name, id);
            if (failedGroupNames.Add(label)) failedGroups.Add(label);
        }
        for (var i = 0; i < groupNotices.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                for (var j = i; j < groupNotices.Count; j++)
                    AddFailedGroup(groupNotices[j].GroupName, groupNotices[j].GroupId);
                break;
            }
            var item = groupNotices[i];
            try
            {
                var contact = GetOrCreateGroupPeer(item.Member);
                var envelope = Protocol.EncodeEnvelope(new ChatEnvelope
                {
                    Type = "group_leave",
                    GroupId = item.GroupId,
                    Timestamp = now.ToUnixTimeSeconds(),
                });
                await EncryptAndDepositAsync(contact, envelope, ct, highPriority: true).ConfigureAwait(false);
                _save();
                result.GroupMembersNotified++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                for (var j = i; j < groupNotices.Count; j++)
                    AddFailedGroup(groupNotices[j].GroupName, groupNotices[j].GroupId);
                break;
            }
            catch
            {
                AddFailedGroup(item.GroupName, item.GroupId);
            }
        }
        result.FailedGroupNames.AddRange(failedGroups);

        for (var i = 0; i < contacts.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                for (var j = i; j < contacts.Count; j++)
                    result.FailedContactNames.Add(contacts[j].Name);
                break;
            }
            var contact = contacts[i];
            try
            {
                var peer = NoticePeer(contact.ToInvite());
                var envelope = Protocol.EncodeEnvelope(new ChatEnvelope
                {
                    Type = ContactRemoveType,
                    Timestamp = now.ToUnixTimeSeconds(),
                });
                await EncryptAndDepositAsync(peer, envelope, ct, highPriority: true).ConfigureAwait(false);
                _save();
                result.ContactsNotified++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                for (var j = i; j < contacts.Count; j++)
                    result.FailedContactNames.Add(contacts[j].Name);
                break;
            }
            catch
            {
                result.FailedContactNames.Add(contact.Name);
            }
        }
        return result;
    }

    private static string GroupLabel(string? name, string id)
    {
        var clean = Group.CleanName(name);
        if (clean.Length > 0) return clean;
        var shortId = (id ?? "").Trim();
        return shortId.Length == 0 ? "Group" : "Group " + shortId[..Math.Min(8, shortId.Length)];
    }

    private static Contact NoticePeer(Invite target)
    {
        var peer = Contact.FromInvite(target);
        peer.GroupOnly = true;
        peer.ProfilePending = false;
        peer.ContactRequestPending = false;
        return peer;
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
        if (contact.GroupOnly) return false;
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
        var account = SigningAccount();
        await _relay.DepositAsync(contact.MailboxId, packet, true,
            account.RateKeyPublic, account.RateKeySecret, ct).ConfigureAwait(false);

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
            if (contact.GroupOnly || !contact.ContactRequestPending) continue;
            if (_contactRequestRetries.IsWaiting(contact.Id, now)) continue;
            try
            {
                if (await SendContactRequestAsync(contact, ct).ConfigureAwait(false)) sent++;
                _contactRequestRetries.Reset(contact.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // The network is not ready. Wait longer between tries up to five minutes.
                _contactRequestRetries.Fail(contact.Id, now);
            }
        }
        return sent;
    }

    /// <summary>
    /// Send your profile picture to one contact as a sealed profile update.
    /// Your contact request goes first if it is still pending. Returns true
    /// when a packet was sent. Call it under the send lock.
    /// </summary>
    public async Task<bool> SendProfileAsync(Contact contact, CancellationToken ct = default)
    {
        if (contact is null) throw new ArgumentNullException(nameof(contact));
        if (contact.GroupOnly) return false;
        if (!contact.ProfilePending) return false;
        if (_media is null) throw new InvalidOperationException("Media storage is not ready.");

        var avatarId = Account.AvatarId ?? "";
        byte[]? avatar = null;
        if (avatarId.Length > 0)
        {
            if (!MediaStore.IsValidMediaId(avatarId)) avatarId = "";
            else
            {
                try { avatar = _media.Read(avatarId); }
                catch (MediaStoreException) { avatar = null; }
                // A temporary file read error must keep the picture. Let the
                // caller retry later instead of clearing your profile.
            }
            if (avatar is null || avatar.Length == 0 || avatar.Length > AvatarLimits.MaxBytes ||
                !AvatarLimits.IsValidImage(avatar))
            {
                avatar = null;
                avatarId = "";
                _store.RemoveOwnAvatar(_media);
            }
        }

        await EnsureContactRequestAsync(contact, ct).ConfigureAwait(false);
        var envelope = Protocol.EncodeEnvelope(new ChatEnvelope
        {
            Type = "profile",
            Timestamp = _now().ToUnixTimeSeconds(),
            AvatarId = avatarId,
            Avatar = avatar,
            ProfileRevision = Account.ProfileRevision,
        });
        await EncryptAndDepositAsync(contact, envelope, ct, highPriority: true).ConfigureAwait(false);
        contact.ProfilePending = false;
        _save();
        return true;
    }

    /// <summary>Send pending profile updates. Returns how many were sent.</summary>
    public async Task<int> SendPendingProfilesAsync(CancellationToken ct = default)
    {
        var sent = 0;
        var now = _now();
        foreach (var contact in _store.Contacts.ToList())
        {
            if (contact.GroupOnly || !contact.ProfilePending) continue;
            if (_profileRetries.IsWaiting(contact.Id, now)) continue;
            try
            {
                if (await SendProfileAsync(contact, ct).ConfigureAwait(false)) sent++;
                _profileRetries.Reset(contact.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // The network is not ready. Wait longer between tries up to five minutes.
                _profileRetries.Fail(contact.Id, now);
            }
        }
        return sent;
    }

    /// <summary>Ask contacts for their picture when this copy is missing or damaged.
    /// Returns how many requests were sent. Call it under the send lock.</summary>
    public async Task<int> SendMissingProfileRequestsAsync(CancellationToken ct = default)
    {
        var sent = 0;
        var now = _now();
        foreach (var contact in _store.Contacts.ToList())
        {
            if (contact.GroupOnly || _missingProfileRequested.Contains(contact.Id)) continue;
            var hasId = !string.IsNullOrWhiteSpace(contact.AvatarId);
            if (hasId && AvatarLimits.IsUsableStoredAvatar(_media, contact.AvatarId)) continue;
            // A stored revision with no picture is a real removal, not a missing copy.
            if (!hasId && contact.AvatarRevision > 0) continue;
            if (_profileRequestRetries.IsWaiting(contact.Id, now)) continue;
            try
            {
                var envelope = Protocol.EncodeEnvelope(new ChatEnvelope
                {
                    Type = "profile_request",
                    Timestamp = _now().ToUnixTimeSeconds(),
                });
                await EncryptAndDepositAsync(contact, envelope, ct, highPriority: true).ConfigureAwait(false);
                _missingProfileRequested.Add(contact.Id);
                _profileRequestRetries.Reset(contact.Id);
                sent++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                _profileRequestRetries.Fail(contact.Id, now);
            }
        }
        return sent;
    }

    private async Task EnsureContactRequestAsync(Contact contact, CancellationToken ct)
    {
        if (contact.ContactRequestPending)
            await SendContactRequestAsync(contact, ct).ConfigureAwait(false);
    }

    private bool IsSelf(Invite member) =>
        string.Equals(member.UserId, Account.UserId, StringComparison.OrdinalIgnoreCase);

    private static bool IsPendingInvite(Group group, string userId) =>
        group.PendingInvites.Any(x => string.Equals(x, userId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Find the contact record for a group member, or make a hidden one from the member invite.</summary>
    private Contact GetOrCreateGroupPeer(Invite member)
    {
        var userId = member.UserId.ToLowerInvariant();
        var contact = _store.Contacts.FirstOrDefault(c =>
            string.Equals(c.UserId, userId, StringComparison.OrdinalIgnoreCase));
        if (contact is not null) return contact;
        var peer = Contact.FromInvite(member, member.Name);
        peer.UserId = userId;
        peer.GroupOnly = true;
        peer.ProfilePending = false;
        peer.ContactRequestPending = false;
        _store.Contacts.Add(peer);
        _save();
        return peer;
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

    private async Task EncryptAndDepositAsync(Contact contact, byte[] envelope, CancellationToken ct,
        bool highPriority = false, bool waitOnRateLimit = true)
    {
        RatchetState next;
        byte[] packet;
        if (contact.Ratchet is null)
        {
            // The first packet of a new session must go before later high-priority text.
            highPriority = true;
            packet = EncryptNewSession(contact, envelope, out next);
        }
        else
        {
            var (nextState, ratchetPacket) = DoubleRatchet.Encrypt(contact.Ratchet, envelope);
            next = nextState;
            packet = Protocol.BuildMessagePacket(ratchetPacket);
        }

        var account = SigningAccount();
        await _relay.DepositAsync(contact.MailboxId, packet, highPriority,
            account.RateKeyPublic, account.RateKeySecret, ct, waitOnRateLimit).ConfigureAwait(false);
        // Keep the new ratchet state only after the relay has the packet.
        contact.Ratchet = next;
    }

    /// <summary>Fetch up to one batch of waiting packets and decrypt them. Returns new messages and contacts.
    /// The optional progress callback runs on the calling thread for each step.</summary>
    public Task<ReceiveResult> ReceiveAsync(CancellationToken ct = default, Action<ReceiveProgress>? progress = null) =>
        _inbound.ReceiveAsync(ct, progress);

    public Task HeartbeatAsync(CancellationToken ct = default) =>
        _relay.HeartbeatAsync(Account.MailboxId, Account.ReadKey, ct);

    /// <summary>Get the online state and last heartbeat time of a contact. Returns null if unknown.</summary>
    public async Task<ContactPresence?> GetPresenceAsync(Contact contact, CancellationToken ct = default)
    {
        if (contact is null) throw new ArgumentNullException(nameof(contact));
        try
        {
            var (online, lastSeen) = await _relay.StatusAsync(contact.MailboxId, ct).ConfigureAwait(false);
            return new ContactPresence(online, lastSeen is > 0 ? lastSeen : null);
        }
        catch (Exception)
        {
            // Unknown mailbox, Tor is off or the relay is down.
            return null;
        }
    }

    /// <summary>Check whether a contact is online. Returns null if unknown.</summary>
    public async Task<bool?> IsOnlineAsync(Contact contact, CancellationToken ct = default)
    {
        var presence = await GetPresenceAsync(contact, ct).ConfigureAwait(false);
        return presence?.Online;
    }
}
