using System.Text;
using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;
using Xunit;

namespace Kestrel.Core.Tests;

internal static class MediaTestDir
{
    public static string New()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kestrel-media-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}

public class MediaStoreTests
{

    [Fact]
    public void MediaFileIsEncryptedInTheUserMediaFolder()
    {
        var dir = MediaTestDir.New();
        try
        {
            var readKey = Bytes.BytesToHex(Bytes.Random(32));
            var store = new MediaStore(dir, readKey);
            var mediaId = Bytes.BytesToHex(Bytes.Random(16));
            var data = Encoding.UTF8.GetBytes("SECRET_PHOTO_MARKER_12345 and more bytes");
            store.Save(mediaId, data);

            Assert.True(store.Exists(mediaId));
            var file = Path.Combine(dir, "media", mediaId + ".kmedia");
            Assert.True(File.Exists(file));
            Assert.Equal(dir, Path.GetDirectoryName(Path.GetDirectoryName(file)));

            var raw = File.ReadAllBytes(file);
            Assert.DoesNotContain("SECRET_PHOTO_MARKER", Encoding.UTF8.GetString(raw));
            Assert.Equal(data, store.Read(mediaId));

            // Another user's read key cannot open the file.
            var other = new MediaStore(dir, Bytes.BytesToHex(Bytes.Random(32)));
            Assert.Throws<MediaStoreException>(() => other.Read(mediaId));

            // A changed file is rejected.
            raw[^1] ^= 0x01;
            File.WriteAllBytes(file, raw);
            Assert.Throws<MediaStoreException>(() => store.Read(mediaId));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void MissingMediaAndBadIdAreRejected()
    {
        var dir = MediaTestDir.New();
        try
        {
            var store = new MediaStore(dir, Bytes.BytesToHex(Bytes.Random(32)));
            Assert.Throws<MediaStoreException>(() => store.Read(new string('a', 32)));
            Assert.Throws<ArgumentException>(() => store.Read("../kestrel.vault"));
            Assert.Throws<ArgumentException>(() => store.Save("not-hex", new byte[1]));
            Assert.False(MediaStore.IsValidMediaId("not-hex"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FileTypesAndNamesAreChecked()
    {
        Assert.True(MediaTypes.TryGet("Holiday.JPG", out var image));
        Assert.Equal("image", image.Kind);
        Assert.Equal("image/jpeg", image.Mime);
        Assert.True(MediaTypes.TryGet("clip.mp4", out var video));
        Assert.Equal("video", video.Kind);
        Assert.True(MediaTypes.TryGet("Backup.ZIP", out var zip));
        Assert.Equal("file", zip.Kind);
        Assert.Equal("application/zip", zip.Mime);
        Assert.True(MediaTypes.TryGet("photos.rar", out var rar));
        Assert.Equal("file", rar.Kind);
        Assert.Equal("application/vnd.rar", rar.Mime);
        Assert.True(MediaTypes.IsAllowed("file", "application/zip"));
        Assert.True(MediaTypes.IsAllowed("file", "application/vnd.rar"));
        Assert.True(MediaTypes.IsAllowed("file", "application/octet-stream"));
        Assert.False(MediaTypes.IsAllowed("image", "application/octet-stream"));
        Assert.False(MediaTypes.TryGet("archive.7z", out _));
        Assert.False(MediaTypes.TryGet("program.exe", out _));
        Assert.False(MediaTypes.IsAllowed("image", "video/mp4"));
        Assert.False(MediaTypes.IsAllowed("file", "image/jpeg"));
        Assert.Equal("photo.jpg", MediaTypes.CleanFileName(@"C:\Users\Ole\Pictures\photo.jpg"));
        Assert.Equal("clip.mp4", MediaTypes.CleanFileName("../../clip.mp4"));
        Assert.Equal("media", MediaTypes.CleanFileName("   "));

        // Split parts have numbers 001 to 999. .zip and .rar parts keep their archive type.
        Assert.True(MediaTypes.TryGet("backup.zip.001", out var zipPart));
        Assert.Equal("file", zipPart.Kind);
        Assert.Equal("application/zip", zipPart.Mime);
        Assert.True(MediaTypes.TryGet("BACKUP.ZIP.999", out var zipLast));
        Assert.Equal("file", zipLast.Kind);
        Assert.Equal("application/zip", zipLast.Mime);
        Assert.True(MediaTypes.TryGet("photos.RAR.042", out var rarPart));
        Assert.Equal("file", rarPart.Kind);
        Assert.Equal("application/vnd.rar", rarPart.Mime);
        // Other split parts are plain files: name.001, name.7z.001, name.mp4.001.
        Assert.True(MediaTypes.TryGet("Backup.001", out var plainFirst));
        Assert.Equal("file", plainFirst.Kind);
        Assert.Equal("application/octet-stream", plainFirst.Mime);
        Assert.True(MediaTypes.TryGet("Backup.999", out var plainLast));
        Assert.Equal("file", plainLast.Kind);
        Assert.Equal("application/octet-stream", plainLast.Mime);
        Assert.True(MediaTypes.TryGet("archive.7z.001", out var sevenZipPart));
        Assert.Equal("file", sevenZipPart.Kind);
        Assert.Equal("application/octet-stream", sevenZipPart.Mime);
        Assert.True(MediaTypes.TryGet("movie.mp4.001", out var videoPart));
        Assert.Equal("file", videoPart.Kind);
        Assert.Equal("application/octet-stream", videoPart.Mime);
        // Part numbers must be 3 digits from 001 to 999.
        Assert.False(MediaTypes.TryGet("backup.zip.000", out _));
        Assert.False(MediaTypes.TryGet("backup.zip.01", out _));
        Assert.False(MediaTypes.TryGet("backup.zip.1000", out _));
        Assert.False(MediaTypes.TryGet("backup.zip.abc", out _));
        Assert.False(MediaTypes.TryGet(".001", out _));
        Assert.Equal("archive.zip.007", MediaTypes.CleanFileName(@"C:\Users\Ole\archive.zip.007"));
        Assert.Equal("Backup.003", MediaTypes.CleanFileName("Backup.003"));
        var longZipPart = MediaTypes.CleanFileName(new string('a', 140) + ".zip.007");
        Assert.Equal(120, longZipPart.Length);
        Assert.EndsWith(".zip.007", longZipPart);
        var longPlainPart = MediaTypes.CleanFileName(new string('a', 140) + ".007");
        Assert.Equal(120, longPlainPart.Length);
        Assert.EndsWith(".007", longPlainPart);
    }
}

public class MediaSelectionTests
{

    [Fact]
    public void SeveralImagesPassTheChecksInOrder()
    {
        var dir = MediaTestDir.New();
        try
        {
            var first = Path.Combine(dir, "first.jpg");
            var second = Path.Combine(dir, "second.PNG");
            var third = Path.Combine(dir, "clip.mp4");
            File.WriteAllBytes(first, new byte[101]);
            File.WriteAllBytes(second, new byte[202]);
            File.WriteAllBytes(third, new byte[303]);

            var ok = MediaSelection.TryCheck(new[] { first, second, third }, out var files, out var error);

            Assert.True(ok, error);
            Assert.Equal(3, files.Count);
            Assert.Equal("first.jpg", files[0].FileName);
            Assert.Equal(101, files[0].Size);
            Assert.Equal("image", files[0].Kind);
            Assert.Equal("image/jpeg", files[0].Mime);
            Assert.Equal("second.PNG", files[1].FileName);
            Assert.Equal("image/png", files[1].Mime);
            Assert.Equal("clip.mp4", files[2].FileName);
            Assert.Equal("video", files[2].Kind);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void OneBadFileRejectsTheWholeSelection()
    {
        var dir = MediaTestDir.New();
        try
        {
            var good = Path.Combine(dir, "good.jpg");
            var bad = Path.Combine(dir, "notes.exe");
            var alsoGood = Path.Combine(dir, "also-good.png");
            File.WriteAllBytes(good, new byte[10]);
            File.WriteAllBytes(bad, new byte[10]);
            File.WriteAllBytes(alsoGood, new byte[10]);

            var ok = MediaSelection.TryCheck(new[] { good, bad, alsoGood }, out var files, out var error);

            Assert.False(ok);
            Assert.Empty(files);
            Assert.Contains("notes.exe", error);
            Assert.Contains("not a supported file type", error);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FileChecksRejectBadTypeSizeAndEmpty()
    {
        Assert.False(MediaSelection.TryCheckFile("notes.exe", 10, out _, out var typeError));
        Assert.Contains("notes.exe", typeError);
        Assert.Contains("not a supported file type", typeError);

        Assert.False(MediaSelection.TryCheckFile("empty.jpg", 0, out _, out var emptyError));
        Assert.Contains("empty.jpg", emptyError);
        Assert.Contains("is empty", emptyError);

        Assert.False(MediaSelection.TryCheckFile("huge.jpg", MediaLimits.MaxMediaBytes + 1, out _, out var sizeError));
        Assert.Contains("huge.jpg", sizeError);
        Assert.Contains("too large", sizeError);

        Assert.True(MediaSelection.TryCheckFile("small.PNG", 1, out var info, out var okError), okError);
        Assert.Equal("image", info.Kind);
        Assert.Equal("image/png", info.Mime);
    }

    [Fact]
    public void MissingAndEmptyFilesAreReportedByName()
    {
        var dir = MediaTestDir.New();
        try
        {
            var missing = Path.Combine(dir, "missing.jpg");
            Assert.False(MediaSelection.TryCheck(new[] { missing }, out _, out var missingError));
            Assert.Contains("missing.jpg", missingError);
            Assert.Contains("does not exist", missingError);

            var empty = Path.Combine(dir, "empty.png");
            File.WriteAllBytes(empty, Array.Empty<byte>());
            Assert.False(MediaSelection.TryCheck(new[] { empty }, out _, out var emptyError));
            Assert.Contains("empty.png", emptyError);
            Assert.Contains("is empty", emptyError);

            Assert.False(MediaSelection.TryCheck(Array.Empty<string>(), out _, out var noneError));
            Assert.Contains("No files", noneError);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class MediaMessengerTests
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
        var dir = MediaTestDir.New();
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
        var c = new Contact
        {
            Name = name,
            UserId = invite.UserId,
            MailboxId = invite.MailboxId,
            SignedPreKey = invite.SignedPreKey,
            SignedPreKeySig = invite.SignedPreKeySig,
            SignedPreKeyId = invite.SignedPreKeyId,
            OneTimePreKey = invite.OneTimePreKey,
            OneTimePreKeyId = invite.OneTimePreKeyId,
        };
        store.Contacts.Add(c);
        return c;
    }

    private static byte[] MakeFile(int size, string marker)
    {
        var data = new byte[size];
        new Random(12345 + size).NextBytes(data);
        var m = Encoding.UTF8.GetBytes(marker);
        Buffer.BlockCopy(m, 0, data, 0, Math.Min(m.Length, data.Length));
        return data;
    }

    private static List<SelectedMediaFile> SelectFiles(string dir, params (string Name, byte[] Data)[] items)
    {
        var paths = new List<string>();
        foreach (var item in items)
        {
            var path = Path.Combine(dir, item.Name);
            File.WriteAllBytes(path, item.Data);
            paths.Add(path);
        }
        Assert.True(MediaSelection.TryCheck(paths, out var files, out var error), error);
        return files;
    }

    [Fact]
    public async Task ImageIsSentInChunksAndReceivedIntoTheMediaFolder()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();

        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        // 1.5 MiB needs three chunks. Put a marker that must never appear on the relay.
        var image = MakeFile(1536 * 1024 + 17, "SECRET_IMAGE_DATA_MARKER");
        var progress = new List<(int Done, int Total)>();
        await alice.Messenger.SendMediaAsync(bobInAlice, image, "image", "photo.jpg", "image/jpeg",
            progress: (done, total) => progress.Add((done, total)));

        Assert.True(progress.Count >= 3);
        Assert.Equal(progress[^1], progress[^1] with { Done = progress[^1].Total });
        Assert.Equal(progress[^1].Total, relay.Deposited.Count);
        foreach (var packet in relay.Deposited)
        {
            Assert.True(packet.Length <= relay.MaxPacketBytes);
            Assert.True(packet.Length <= 1048576);
            Assert.DoesNotContain("SECRET_IMAGE_DATA_MARKER", Encoding.UTF8.GetString(packet));
        }

        // The sender keeps one message with details and one encrypted copy.
        var sent = Assert.Single(alice.Store.Contacts[0].Messages);
        Assert.Equal("image", sent.Kind);
        Assert.Equal("photo.jpg", sent.FileName);
        Assert.Equal(image.Length, sent.Size);
        Assert.Equal(image, alice.Media.Read(sent.MediaId));
        Assert.False(File.Exists(Path.Combine(alice.Dir, "media", sent.MediaId + ".jpg")));

        var got = await bob.Messenger.ReceiveAsync();
        var received = Assert.Single(got.Messages);
        Assert.Equal("image", received.Message.Kind);
        Assert.Equal("photo.jpg", received.Message.FileName);
        Assert.Equal("image/jpeg", received.Message.Mime);
        Assert.Equal(image.Length, received.Message.Size);
        Assert.Equal(image, bob.Media.Read(received.Message.MediaId));
        Assert.Single(bob.Store.Contacts[0].Messages);

        // The ratchet still works after the media chunks.
        var aliceInBob = bob.Store.Contacts[0];
        await bob.Messenger.SendTextAsync(aliceInBob, "Got the photo");
        var text = Assert.Single((await alice.Messenger.ReceiveAsync()).Messages);
        Assert.Equal("Got the photo", text.Message.Text);
    }

    [Fact]
    public async Task ReceiveReportsMediaChunkProgress()
    {
        using var relay = new FakeRelay { FetchBatchSize = Messenger.MaxPacketsPerFetch };
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var image = MakeFile(2 * MediaLimits.ChunkBytes + 100, "SECRET_PROGRESS_MARKER");
        await alice.Messenger.SendMediaAsync(bobInAlice, image, "image", "photo.jpg", "image/jpeg");

        var progress = new List<ReceiveProgress>();
        var got = await bob.Messenger.ReceiveAsync(progress: progress.Add);
        var received = Assert.Single(got.Messages);
        Assert.Equal(image, bob.Media.Read(received.Message.MediaId));
        Assert.Equal(1, got.FilesCompleted);
        Assert.Equal(0, got.PendingFiles);
        Assert.Equal(3, got.PacketsReceived);
        Assert.False(got.BatchFull);
        Assert.Contains(progress, p => p.Phase == ReceivePhase.Processing &&
            p.FileName == "photo.jpg" && p.FileKind == "image" &&
            p.FileChunk == 1 && p.FileChunksTotal == 3 && !p.FileFinished);
        Assert.Contains(progress, p => p.Phase == ReceivePhase.Processing &&
            p.FileName == "photo.jpg" && p.FileChunk == 3 && p.FileChunksTotal == 3 && p.FileFinished);
        Assert.Equal(1, progress[^1].FilesCompleted);
    }

    [Fact]
    public async Task TenImagesSentInOneGoArriveInOrder()
    {
        using var relay = new FakeRelay { FetchBatchSize = Messenger.MaxPacketsPerFetch };
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var filesDir = MediaTestDir.New();
        try
        {
            var images = Enumerable.Range(0, 10)
                .Select(i => MakeFile(512 + i * 117, $"SECRET_BATCH_PHOTO_{i:00}"))
                .ToList();
            var selected = SelectFiles(filesDir, images
                .Select((data, i) => (Name: $"photo-{i:00}.jpg", Data: data)).ToArray());
            var progress = new List<MediaBatchProgress>();
            var started = new List<string>();
            var finished = new List<string>();

            var result = await alice.Messenger.SendMediaFilesAsync(
                bobInAlice, null, selected,
                runLocked: action => action(),
                progress: progress.Add,
                transferStarted: started.Add,
                transferFinished: finished.Add);

            Assert.Equal(10, result.TotalFiles);
            Assert.Equal(10, result.SentFiles);
            Assert.Equal(-1, result.FailedIndex);
            Assert.False(result.Stopped);
            Assert.Equal(10, started.Count);
            Assert.Equal(started.OrderBy(x => x), finished.OrderBy(x => x));
            Assert.Contains(progress, p => p.Stage == MediaBatchStage.FileSent &&
                p.FileIndex == 9 && p.FileCount == 10 && p.FileName == "photo-09.jpg");
            Assert.Contains(progress, p => p.Stage == MediaBatchStage.Sending &&
                p.FileIndex == 1 && p.FileName == "photo-01.jpg" && p.Chunk == 1 && p.Chunks == 1);
            Assert.Equal(10, alice.Store.Contacts[0].Messages.Count);

            var received = new List<ChatMessage>();
            for (var guard = 0; guard < 4; guard++)
            {
                var got = await bob.Messenger.ReceiveAsync();
                received.AddRange(got.Messages.Select(m => m.Message));
                if (!got.BatchFull) break;
            }
            Assert.Equal(10, received.Count);
            for (var i = 0; i < 10; i++)
            {
                Assert.Equal("image", received[i].Kind);
                Assert.Equal($"photo-{i:00}.jpg", received[i].FileName);
                Assert.Equal("image/jpeg", received[i].Mime);
                Assert.Equal(images[i].Length, received[i].Size);
                Assert.Equal(images[i], bob.Media.Read(received[i].MediaId));
            }
            Assert.All(relay.Deposited, p =>
                Assert.DoesNotContain("SECRET_BATCH_PHOTO", Encoding.UTF8.GetString(p)));
        }
        finally { Directory.Delete(filesDir, true); }
    }

    [Fact]
    public async Task BatchStopsOnErrorAndCancelsCurrentFile()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");
        var filesDir = MediaTestDir.New();
        try
        {
            var selected = SelectFiles(filesDir,
                ("one.jpg", MakeFile(1000, "SECRET_BATCH_ONE")),
                ("two.jpg", MakeFile(1100, "SECRET_BATCH_TWO")),
                ("three.jpg", MakeFile(1200, "SECRET_BATCH_THREE")));
            var calls = 0;
            var started = new List<string>();
            var finished = new List<string>();

            var result = await alice.Messenger.SendMediaFilesAsync(
                bobInAlice, null, selected,
                runLocked: action =>
                {
                    calls++;
                    if (calls == 2) throw new InvalidOperationException("network down");
                    return action();
                },
                delay: _ => Task.CompletedTask,
                transferStarted: started.Add,
                transferFinished: finished.Add);

            Assert.Equal(3, result.TotalFiles);
            Assert.Equal(1, result.SentFiles);
            Assert.Equal(1, result.FailedIndex);
            Assert.Equal("two.jpg", result.FailedFileName);
            Assert.Equal("network down", result.Error);
            Assert.False(result.Stopped);
            Assert.Equal(2, started.Count);
            Assert.Equal(started.OrderBy(x => x), finished.OrderBy(x => x));
            var sent = Assert.Single(alice.Store.Contacts[0].Messages);
            Assert.Equal("one.jpg", sent.FileName);
            var sealedFile = Assert.Single(alice.Media.ListFiles());
            Assert.Equal(sent.MediaId, sealedFile.MediaId);
            var got = await bob.Messenger.ReceiveAsync();
            Assert.Equal("one.jpg", Assert.Single(got.Messages).Message.FileName);
        }
        finally { Directory.Delete(filesDir, true); }
    }

    [Fact]
    public async Task BatchStopsAndCancelsCurrentFileWhenSessionEnds()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");
        var filesDir = MediaTestDir.New();
        try
        {
            var selected = SelectFiles(filesDir,
                ("first.jpg", MakeFile(900, "SECRET_STOP_ONE")),
                ("second.jpg", MakeFile(1000, "SECRET_STOP_TWO")));
            var stop = false;
            var calls = 0;
            var progress = new List<MediaBatchProgress>();
            var started = new List<string>();
            var finished = new List<string>();

            var result = await alice.Messenger.SendMediaFilesAsync(
                bobInAlice, null, selected,
                runLocked: action =>
                {
                    calls++;
                    if (calls == 2)
                    {
                        stop = true;
                        return Task.CompletedTask;
                    }
                    return action();
                },
                canContinue: () => !stop,
                progress: progress.Add,
                delay: _ => Task.CompletedTask,
                transferStarted: started.Add,
                transferFinished: finished.Add);

            Assert.True(result.Stopped);
            Assert.Equal(2, result.TotalFiles);
            Assert.Equal(1, result.SentFiles);
            Assert.Equal(-1, result.FailedIndex);
            Assert.Equal(2, started.Count);
            Assert.Equal(started.OrderBy(x => x), finished.OrderBy(x => x));
            var sent = Assert.Single(alice.Store.Contacts[0].Messages);
            Assert.Equal("first.jpg", sent.FileName);
            Assert.Equal(sent.MediaId, Assert.Single(alice.Media.ListFiles()).MediaId);
            Assert.DoesNotContain(progress, p => p.Stage == MediaBatchStage.FileSent && p.FileIndex == 1);
        }
        finally { Directory.Delete(filesDir, true); }
    }

    [Fact]
    public async Task BatchWaitsAndRetriesWhenMailboxIsFull()
    {
        using var relay = new FakeRelay { MaxMessagesPerMailbox = 1 };
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");
        var filesDir = MediaTestDir.New();
        try
        {
            var image = MakeFile(MediaLimits.ChunkBytes + 100, "SECRET_BATCH_RETRY");
            var selected = SelectFiles(filesDir, ("retry.jpg", image));
            var progress = new List<MediaBatchProgress>();
            var waits = 0;

            var result = await alice.Messenger.SendMediaFilesAsync(
                bobInAlice, null, selected,
                runLocked: action => action(),
                progress: progress.Add,
                delay: async _ =>
                {
                    waits++;
                    await bob.Messenger.ReceiveAsync();
                });

            Assert.Equal(1, result.TotalFiles);
            Assert.Equal(1, result.SentFiles);
            Assert.False(result.Stopped);
            Assert.Equal(1, waits);
            Assert.Contains(progress, p => p.Stage == MediaBatchStage.Waiting && p.Chunk == 1 && p.Chunks == 2);
            Assert.Contains(progress, p => p.Stage == MediaBatchStage.Sending && p.Chunk == 2 && p.Chunks == 2);
            var got = await bob.Messenger.ReceiveAsync();
            var received = Assert.Single(got.Messages);
            Assert.Equal("retry.jpg", received.Message.FileName);
            Assert.Equal(image, bob.Media.Read(received.Message.MediaId));
        }
        finally { Directory.Delete(filesDir, true); }
    }

    [Fact]
    public async Task BatchReportsGroupMembersThatGotFewerFiles()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        using var cara = NewUser("Cara", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        // Cara has no mailbox yet.
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        var caraInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(cara.Account).ToCode()), "Cara");
        var group = alice.Messenger.CreateGroup("Friends", new[] { bobInAlice, caraInAlice });
        var filesDir = MediaTestDir.New();
        try
        {
            var selected = SelectFiles(filesDir,
                ("group-one.jpg", MakeFile(1000, "SECRET_GROUP_ONE")),
                ("group-two.jpg", MakeFile(1200, "SECRET_GROUP_TWO")));
            var progress = new List<MediaBatchProgress>();

            var result = await alice.Messenger.SendMediaFilesAsync(
                null, group, selected,
                runLocked: action => action(),
                progress: progress.Add,
                delay: _ => Task.CompletedTask);

            Assert.Equal(2, result.TotalFiles);
            Assert.Equal(2, result.SentFiles);
            Assert.True(result.GroupIncomplete);
            Assert.Equal(1, result.WorstGroupSentMembers);
            Assert.Equal(2, result.GroupMembersTotal);
            Assert.Equal(2, group.Messages.Count);
            Assert.Contains(progress, p => p.IsGroup && p.Stage == MediaBatchStage.Sending &&
                p.SentMembers == 1 && p.TotalMembers == 2);
        }
        finally { Directory.Delete(filesDir, true); }
    }

    [Fact]
    public async Task VideoIsSentAndReceived()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();

        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var video = MakeFile(2200 * 1024 + 5, "SECRET_VIDEO_DATA_MARKER");
        await alice.Messenger.SendMediaAsync(bobInAlice, video, "video", "clip.mp4", "video/mp4");
        Assert.True(relay.Deposited.Count >= 4);

        var got = await bob.Messenger.ReceiveAsync();
        var received = Assert.Single(got.Messages);
        Assert.Equal("video", received.Message.Kind);
        Assert.Equal("clip.mp4", received.Message.FileName);
        Assert.Equal("video/mp4", received.Message.Mime);
        Assert.Equal(video.Length, received.Message.Size);
        Assert.Equal(video, bob.Media.Read(received.Message.MediaId));

        // The sender history has the message details only, not the 2 MB file bytes.
        var vaultJson = System.Text.Json.JsonSerializer.Serialize(alice.Store);
        Assert.True(vaultJson.Length < 20000);
    }

    [Fact]
    public async Task ZipAndRarFilesAreSentAndReceived()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();

        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var zip = MakeFile(1300 * 1024 + 3, "SECRET_ZIP_DATA_MARKER");
        await alice.Messenger.SendMediaAsync(bobInAlice, zip, "file", "archive.zip", "application/zip");
        var rar = MakeFile(1200 * 1024 + 9, "SECRET_RAR_DATA_MARKER");
        await alice.Messenger.SendMediaAsync(bobInAlice, rar, "file", "photos.rar", "application/vnd.rar");

        var got = await bob.Messenger.ReceiveAsync();
        Assert.Equal(2, got.Messages.Count);
        var gotZip = got.Messages[0].Message;
        Assert.Equal("file", gotZip.Kind);
        Assert.Equal("archive.zip", gotZip.FileName);
        Assert.Equal("application/zip", gotZip.Mime);
        Assert.Equal(zip.Length, gotZip.Size);
        Assert.Equal(zip, bob.Media.Read(gotZip.MediaId));
        var gotRar = got.Messages[1].Message;
        Assert.Equal("file", gotRar.Kind);
        Assert.Equal("photos.rar", gotRar.FileName);
        Assert.Equal("application/vnd.rar", gotRar.Mime);
        Assert.Equal(rar.Length, gotRar.Size);
        Assert.Equal(rar, bob.Media.Read(gotRar.MediaId));

        // The sender keeps the archive messages in the history.
        Assert.Equal(2, alice.Store.Contacts[0].Messages.Count);
        Assert.All(alice.Store.Contacts[0].Messages, m => Assert.True(m.IsMedia));
    }

    [Fact]
    public async Task SplitArchivePartsAreSentAndReceived()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();

        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        // One ZIP part needs two chunks. The other parts are small.
        var zipPart1 = MakeFile(MediaLimits.ChunkBytes + 123, "SECRET_SPLIT_ZIP_ONE");
        var zipPart2 = MakeFile(2048, "SECRET_SPLIT_ZIP_TWO");
        var rarPart1 = MakeFile(4096, "SECRET_SPLIT_RAR");
        var plainPart1 = MakeFile(1024, "SECRET_SPLIT_PLAIN");
        var sevenZipPart1 = MakeFile(3072, "SECRET_SPLIT_7Z");
        await alice.Messenger.SendMediaAsync(bobInAlice, zipPart1, "file", "backup.zip.001", "application/zip");
        await alice.Messenger.SendMediaAsync(bobInAlice, zipPart2, "file", "backup.zip.002", "application/zip");
        await alice.Messenger.SendMediaAsync(bobInAlice, rarPart1, "file", "photos.rar.001", "application/vnd.rar");
        await alice.Messenger.SendMediaAsync(bobInAlice, plainPart1, "file", "Backup.001", MediaTypes.SplitPartMime);
        await alice.Messenger.SendMediaAsync(bobInAlice, sevenZipPart1, "file", "archive.7z.001", MediaTypes.SplitPartMime);

        var got = await bob.Messenger.ReceiveAsync();
        Assert.Equal(5, got.Messages.Count);
        var expected = new[]
        {
            (Name: "backup.zip.001", Mime: "application/zip", Data: zipPart1),
            (Name: "backup.zip.002", Mime: "application/zip", Data: zipPart2),
            (Name: "photos.rar.001", Mime: "application/vnd.rar", Data: rarPart1),
            (Name: "Backup.001", Mime: "application/octet-stream", Data: plainPart1),
            (Name: "archive.7z.001", Mime: "application/octet-stream", Data: sevenZipPart1),
        };
        for (var i = 0; i < expected.Length; i++)
        {
            var message = got.Messages[i].Message;
            Assert.Equal("file", message.Kind);
            Assert.Equal(expected[i].Name, message.FileName);
            Assert.Equal(expected[i].Mime, message.Mime);
            Assert.Equal(expected[i].Data.Length, message.Size);
            Assert.Equal(expected[i].Data, bob.Media.Read(message.MediaId));
            Assert.True(message.IsMedia);
        }
        Assert.Equal(5, alice.Store.Contacts[0].Messages.Count);
    }

    [Fact]
    public async Task BadMediaInputIsRejected()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(AccountFactory.NewAccount("Bob")).ToCode()), "Bob");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            alice.Messenger.SendMediaAsync(bobInAlice, Array.Empty<byte>(), "image", "empty.jpg", "image/jpeg"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            alice.Messenger.SendMediaAsync(bobInAlice, new byte[10], "image", "photo.exe", "application/octet-stream"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            alice.Messenger.SendMediaAsync(bobInAlice, new byte[10], "text", "photo.jpg", "image/jpeg"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            alice.Messenger.SendMediaAsync(bobInAlice, new byte[10], "file", "archive.7z", "application/x-7z-compressed"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            alice.Messenger.SendMediaAsync(bobInAlice, new byte[10], "file", "archive.zip", "image/jpeg"));
        Assert.Empty(relay.Deposited);
        Assert.Empty(alice.Store.Contacts[0].Messages);
    }

    [Fact]
    public async Task ContactRequestGoesOutBeforeImage()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();

        // Bob sends an image to a new contact. The contact request goes first.
        var aliceInBob = AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");
        aliceInBob.ContactRequestPending = true;
        var image = MakeFile(2400, "SECRET_IMAGE_DATA_MARKER");
        await bob.Messenger.SendMediaAsync(aliceInBob, image, "image", "photo.jpg", "image/jpeg");
        Assert.False(aliceInBob.ContactRequestPending);
        Assert.Equal(2, relay.Deposited.Count);

        var got = await alice.Messenger.ReceiveAsync();
        var bobInAlice = Assert.Single(got.AddedContacts);
        var received = Assert.Single(got.Messages);
        Assert.Equal(bobInAlice.Id, received.Contact.Id);
        Assert.Equal("image", received.Message.Kind);
        Assert.Equal(image, alice.Media.Read(received.Message.MediaId));
    }

    [Fact]
    public async Task TextCanBeSentBetweenMediaChunks()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var image = MakeFile(1500 * 1024 + 7, "SECRET_IMAGE_DATA_MARKER");
        var transfer = alice.Messenger.PrepareMedia(bobInAlice, image, "image", "photo.jpg", "image/jpeg");
        Assert.Equal(3, transfer.TotalChunks);

        // One chunk, then a text message, then the rest of the image.
        Assert.Null(await alice.Messenger.SendNextMediaChunkAsync(transfer));
        Assert.Equal(1, transfer.SentChunks);
        await alice.Messenger.SendTextAsync(bobInAlice, "Between the chunks");
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        var finished = await alice.Messenger.SendNextMediaChunkAsync(transfer);
        Assert.NotNull(finished);
        Assert.Equal(3, transfer.SentChunks);

        var got = await bob.Messenger.ReceiveAsync();
        Assert.Equal(2, got.Messages.Count);
        Assert.Equal("Between the chunks", got.Messages[0].Message.Text);
        Assert.Equal("image", got.Messages[1].Message.Kind);
        Assert.Equal(image, bob.Media.Read(got.Messages[1].Message.MediaId));
    }

    [Fact]
    public async Task TextMessageIsHighPriorityAndArrivesBeforeQueuedFileChunks()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        // Start the chat session first.
        await alice.Messenger.SendTextAsync(bobInAlice, "Hello");
        Assert.Single((await bob.Messenger.ReceiveAsync()).Messages);
        relay.Deposited.Clear();
        relay.DepositPriority.Clear();

        var image = MakeFile(2 * MediaLimits.ChunkBytes + 100, "SECRET_PRIORITY_IMAGE");
        var transfer = alice.Messenger.PrepareMedia(bobInAlice, image, "image", "photo.jpg", "image/jpeg");
        Assert.Equal(3, transfer.TotalChunks);
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        await alice.Messenger.SendTextAsync(bobInAlice, "Quick message");
        await alice.Messenger.SendNextMediaChunkAsync(transfer);

        Assert.Equal(new[] { false, false, true, false }, relay.DepositPriority);
        var got = await bob.Messenger.ReceiveAsync();
        Assert.Equal(2, got.Messages.Count);
        Assert.Equal("Quick message", got.Messages[0].Message.Text);
        Assert.Equal("image", got.Messages[1].Message.Kind);
        Assert.Equal(image, bob.Media.Read(got.Messages[1].Message.MediaId));
    }

    [Fact]
    public async Task FirstFileThenTextArrivesWhenReceiverWasOffline()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        // No earlier session: the first file chunk carries the session start.
        var image = MakeFile(2 * MediaLimits.ChunkBytes + 100, "SECRET_OFFLINE_IMAGE");
        var transfer = alice.Messenger.PrepareMedia(bobInAlice, image, "image", "photo.jpg", "image/jpeg");
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        await alice.Messenger.SendTextAsync(bobInAlice, "Quick message");
        await alice.Messenger.SendNextMediaChunkAsync(transfer);

        Assert.Equal(new[] { true, false, true, false }, relay.DepositPriority);
        var got = await bob.Messenger.ReceiveAsync();
        Assert.Equal(2, got.Messages.Count);
        Assert.Equal("Quick message", got.Messages[0].Message.Text);
        Assert.Equal("image", got.Messages[1].Message.Kind);
        Assert.Equal(image, bob.Media.Read(got.Messages[1].Message.MediaId));
    }

    [Fact]
    public void MediaLimitsCoverA500MbFile()
    {
        Assert.Equal(500, MediaLimits.MaxMediaMegabytes);
        Assert.Equal(500L * 1024 * 1024, MediaLimits.MaxMediaBytes);
        var needed = (int)((MediaLimits.MaxMediaBytes + MediaLimits.ChunkBytes - 1) / MediaLimits.ChunkBytes);
        Assert.Equal(854, needed);
        Assert.Equal(MediaLimits.MaxChunks, needed);
        Assert.True((long)MediaLimits.MaxChunks * MediaLimits.ChunkBytes >= MediaLimits.MaxMediaBytes);
        Assert.True((long)(MediaLimits.MaxChunks - 1) * MediaLimits.ChunkBytes < MediaLimits.MaxMediaBytes);
    }

    [Fact]
    public async Task MailboxFullLeavesChunkToRetry()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        relay.MaxMessagesPerMailbox = 2;
        var image = MakeFile(3 * MediaLimits.ChunkBytes + 100, "SECRET_RETRY_MARKER");
        var transfer = alice.Messenger.PrepareMedia(bobInAlice, image, "image", "photo.jpg", "image/jpeg");
        Assert.Equal(4, transfer.TotalChunks);

        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        var ex = await Assert.ThrowsAsync<RelayException>(() =>
            alice.Messenger.SendNextMediaChunkAsync(transfer));
        Assert.Equal(507, ex.StatusCode);
        Assert.Equal(2, transfer.SentChunks);

        // The receiver drains the mailbox. The same chunk can then be sent again.
        var first = await bob.Messenger.ReceiveAsync();
        Assert.Empty(first.Messages);
        Assert.Equal(1, first.PendingFiles);
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        var done = await alice.Messenger.SendNextMediaChunkAsync(transfer);
        Assert.NotNull(done);
        Assert.Equal(4, transfer.SentChunks);

        var second = await bob.Messenger.ReceiveAsync();
        var received = Assert.Single(second.Messages);
        Assert.Equal(0, second.PendingFiles);
        Assert.Equal(image, bob.Media.Read(received.Message.MediaId));
    }

    [Fact]
    public async Task IncompleteIncomingMediaIsDroppedAfterIdleTime()
    {
        using var relay = new FakeRelay();
        var now = DateTimeOffset.UtcNow;
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl, () => now);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var image = MakeFile(2 * MediaLimits.ChunkBytes + 100, "SECRET_IDLE_MARKER");
        var transfer = alice.Messenger.PrepareMedia(bobInAlice, image, "image", "photo.jpg", "image/jpeg");
        Assert.Equal(3, transfer.TotalChunks);
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);

        // After a long idle time, the first chunk is dropped. The later chunks cannot complete it.
        now += TimeSpan.FromHours(7);
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        await alice.Messenger.SendNextMediaChunkAsync(transfer);
        Assert.Empty((await bob.Messenger.ReceiveAsync()).Messages);
        Assert.False(bob.Store.IsMediaUsed(transfer.MediaId));
    }

    [Fact]
    public async Task CancelMediaRemovesOnlyUnsentFiles()
    {
        using var relay = new FakeRelay();
        using var alice = NewUser("Alice", relay.BaseUrl);
        using var bob = NewUser("Bob", relay.BaseUrl);
        await alice.Messenger.EnsureMailboxAsync();
        await bob.Messenger.EnsureMailboxAsync();
        var bobInAlice = AddContact(alice.Store, Invite.Parse(AccountFactory.MakeInvite(bob.Account).ToCode()), "Bob");
        AddContact(bob.Store, Invite.Parse(AccountFactory.MakeInvite(alice.Account).ToCode()), "Alice");

        var image = MakeFile(4096, "SECRET_CANCEL_MARKER");
        var unsent = alice.Messenger.PrepareMedia(bobInAlice, image, "image", "photo.jpg", "image/jpeg");
        Assert.True(alice.Media.Exists(unsent.MediaId));
        alice.Messenger.CancelMedia(unsent);
        Assert.False(alice.Media.Exists(unsent.MediaId));

        var sent = alice.Messenger.PrepareMedia(bobInAlice, image, "image", "photo.jpg", "image/jpeg");
        Assert.NotNull(await alice.Messenger.SendNextMediaChunkAsync(sent));
        alice.Messenger.CancelMedia(sent);
        Assert.True(alice.Media.Exists(sent.MediaId));
    }

    [Fact]
    public void DeleteMediaRemovesTheSealedFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kestrel-media-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MediaStore(dir, new string('a', 64));
            var id = new string('b', 32);
            store.Save(id, new byte[] { 1, 2, 3, 4 });
            Assert.True(store.Exists(id));
            store.Delete(id);
            Assert.False(store.Exists(id));
            Assert.Throws<MediaStoreException>(() => store.Read(id));
            // Deleting a missing file is safe.
            store.Delete(id);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
