using Kestrel.Core.Storage;
using Xunit;

namespace Kestrel.Core.Tests;

public class GalleryTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kestrel-gallery-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ListFilesReturnsOnlyValidSealedMediaFilesNewestFirst()
    {
        var dir = TempDir();
        try
        {
            var store = new MediaStore(dir, new string('a', 64));
            var older = new string('b', 32);
            var newer = new string('c', 32);
            store.Save(older, new byte[] { 1, 2, 3 });
            store.Save(newer, new byte[] { 4, 5, 6, 7 });
            var mediaDir = Path.Combine(dir, "media");
            File.WriteAllText(Path.Combine(mediaDir, "not-a-media-id.kmedia"), "skip");
            File.WriteAllText(Path.Combine(mediaDir, "notes.txt"), "skip");
            File.WriteAllText(Path.Combine(mediaDir, newer + ".kmedia.tmp-abc"), "skip");
            var oldTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var newTime = new DateTime(2026, 1, 3, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(mediaDir, older + ".kmedia"), oldTime);
            File.SetLastWriteTimeUtc(Path.Combine(mediaDir, newer + ".kmedia"), newTime);

            var files = store.ListFiles();

            Assert.Equal(2, files.Count);
            Assert.Equal(newer, files[0].MediaId);
            Assert.Equal(newTime, files[0].LastWriteTimeUtc);
            Assert.Equal(new FileInfo(Path.Combine(mediaDir, newer + ".kmedia")).Length, files[0].SealedLength);
            Assert.Equal(older, files[1].MediaId);
            Assert.Equal(oldTime, files[1].LastWriteTimeUtc);

            // A user with no media folder gets an empty list.
            var empty = new MediaStore(TempDir(), new string('d', 64));
            Assert.Empty(empty.ListFiles());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SniffFindsSupportedImageVideoAndArchiveTypes()
    {
        Assert.True(MediaTypes.TrySniff(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, out var jpeg));
        Assert.Equal(("image", "image/jpeg", ".jpg"), (jpeg.Kind, jpeg.Mime, jpeg.Extension));

        Assert.True(MediaTypes.TrySniff(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, out var png));
        Assert.Equal(("image", "image/png", ".png"), (png.Kind, png.Mime, png.Extension));
        Assert.True(MediaTypes.TrySniff(System.Text.Encoding.ASCII.GetBytes("GIF89a...."), out var gif));
        Assert.Equal("image/gif", gif.Mime);
        Assert.True(MediaTypes.TrySniff(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P' }, out var webp));
        Assert.Equal("image/webp", webp.Mime);
        Assert.True(MediaTypes.TrySniff(new byte[] { 0, 0, 0, 20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2' }, out var mp4));
        Assert.Equal(("video", "video/mp4", ".mp4"), (mp4.Kind, mp4.Mime, mp4.Extension));
        Assert.True(MediaTypes.TrySniff(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0, 0 }, out var mkv));
        Assert.Equal("video/x-matroska", mkv.Mime);
        Assert.True(MediaTypes.TrySniff(new byte[] { (byte)'P', (byte)'K', 3, 4, 0 }, out var zip));
        Assert.Equal(("file", "application/zip", ".zip"), (zip.Kind, zip.Mime, zip.Extension));
        Assert.True(MediaTypes.TrySniff(new byte[] { (byte)'R', (byte)'a', (byte)'r', (byte)'!', 0x1A, 0x07, 0x00 }, out var rar));
        Assert.Equal(("file", "application/vnd.rar", ".rar"), (rar.Kind, rar.Mime, rar.Extension));

        foreach (var info in new[] { jpeg, png, gif, webp, mp4, mkv, zip, rar })
            Assert.True(MediaTypes.IsAllowed(info.Kind, info.Mime));

        Assert.False(MediaTypes.TrySniff(new byte[] { 1, 2, 3, 4 }, out _));
        Assert.False(MediaTypes.TrySniff(Array.Empty<byte>(), out _));
        Assert.False(MediaTypes.TrySniff(null, out _));
    }

    [Fact]
    public void RemoveMediaReferencesRemovesMessagesAndAvatars()
    {
        var target = new string('a', 32);
        var other = new string('b', 32);
        var store = new StoreData
        {
            Account = new AccountData { Name = "Alice", AvatarId = target },
            Contacts = new List<Contact>
            {
                new()
                {
                    Name = "Bob",
                    AvatarId = target,
                    AvatarVersion = "v1",
                    Messages = new List<ChatMessage>
                    {
                        new() { Kind = "image", MediaId = target, FileName = "a.jpg", Timestamp = 1 },
                        new() { Kind = "text", Text = "hello", Timestamp = 2 },
                        new() { Kind = "video", MediaId = other, FileName = "b.mp4", Timestamp = 3 },
                    },
                },
                new()
                {
                    Name = "Carol",
                    AvatarId = other,
                    AvatarVersion = "v2",
                    Messages = new List<ChatMessage>(),
                },
            },
            Groups = new List<Group>
            {
                new()
                {
                    Name = "Family",
                    Messages = new List<ChatMessage>
                    {
                        new() { Kind = "image", MediaId = target.ToUpperInvariant(), FileName = "a.jpg", Timestamp = 4 },
                        new() { Kind = "text", Text = "keep", Timestamp = 5 },
                    },
                },
            },
        };

        var removed = store.RemoveMediaReferences(target);

        Assert.Equal(1, removed.DirectMessages);
        Assert.Equal(1, removed.GroupMessages);
        Assert.Equal(2, removed.Messages);
        Assert.True(removed.OwnAvatar);
        Assert.Equal(1, removed.ContactAvatars);
        Assert.True(removed.Changed);
        Assert.Equal("", store.Account!.AvatarId);
        Assert.Equal("", store.Contacts[0].AvatarId);
        Assert.Equal("", store.Contacts[0].AvatarVersion);
        Assert.Equal(other, store.Contacts[1].AvatarId);
        Assert.Equal("v2", store.Contacts[1].AvatarVersion);
        Assert.Equal(2, store.Contacts[0].Messages.Count);
        Assert.Equal("hello", store.Contacts[0].Messages[0].Text);
        Assert.Equal(other, store.Contacts[0].Messages[1].MediaId);
        Assert.Single(store.Groups[0].Messages);
        Assert.Equal("keep", store.Groups[0].Messages[0].Text);
        Assert.False(store.IsMediaUsed(target));
        Assert.True(store.IsMediaUsed(other));

        var again = store.RemoveMediaReferences(target);
        Assert.False(again.Changed);
        var bad = store.RemoveMediaReferences("not-an-id");
        Assert.False(bad.Changed);
    }
}
