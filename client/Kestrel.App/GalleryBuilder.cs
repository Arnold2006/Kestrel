using Kestrel.Core.Storage;

namespace Kestrel.App;

/// <summary>One media file to show in the Gallery, built from the store and the media folder.</summary>
public sealed record GalleryEntry(
    string MediaId,
    string Kind,
    string Mime,
    string FileName,
    long Size,
    long Timestamp,
    string UsageText,
    int DirectMessages,
    int GroupMessages,
    bool OwnAvatar,
    int ContactAvatars,
    bool IsSending)
{
    public int Messages => DirectMessages + GroupMessages;
}

/// <summary>Combines the sealed files in the media folder with the chat and profile picture links in the store.</summary>
public static class GalleryBuilder
{
    public static IReadOnlyList<GalleryEntry> Build(StoreData store, IReadOnlyList<MediaFileInfo> files,
        Func<string, bool> isSending)
    {
        var info = new Dictionary<string, ChatMessage>(StringComparer.OrdinalIgnoreCase);
        var usage = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var directCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var groupCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var contactAvatarCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ownAvatarIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUsage(string id, string label)
        {
            if (!MediaStore.IsValidMediaId(id)) return;
            if (!usage.TryGetValue(id, out var labels)) usage[id] = labels = new List<string>();
            if (!labels.Contains(label)) labels.Add(label);
        }

        void AddMessage(ChatMessage message, string label, bool group)
        {
            if (!message.IsMedia || !MediaStore.IsValidMediaId(message.MediaId)) return;
            var id = message.MediaId.ToLowerInvariant();
            if (!info.TryGetValue(id, out var previous) || message.Timestamp > previous.Timestamp)
                info[id] = message;
            AddUsage(id, label);
            var counts = group ? groupCounts : directCounts;
            counts[id] = counts.TryGetValue(id, out var count) ? count + 1 : 1;
        }

        foreach (var contact in store.Contacts)
        {
            var name = string.IsNullOrWhiteSpace(contact.Name) ? "Contact" : contact.Name;
            var label = contact.GroupOnly ? "Group member: " + name : "Chat: " + name;
            foreach (var message in contact.Messages) AddMessage(message, label, group: false);
            if (MediaStore.IsValidMediaId(contact.AvatarId))
            {
                var id = contact.AvatarId.ToLowerInvariant();
                AddUsage(id, "Profile picture: " + name);
                contactAvatarCounts[id] = contactAvatarCounts.TryGetValue(id, out var count) ? count + 1 : 1;
            }
        }
        foreach (var group in store.Groups)
        {
            var name = string.IsNullOrWhiteSpace(group.Name) ? "Group" : group.Name;
            foreach (var message in group.Messages) AddMessage(message, "Group: " + name, group: true);
        }
        if (MediaStore.IsValidMediaId(store.Account?.AvatarId))
        {
            var id = store.Account!.AvatarId.ToLowerInvariant();
            AddUsage(id, "Your profile picture");
            ownAvatarIds.Add(id);
        }

        var entries = new List<GalleryEntry>();
        foreach (var file in files)
        {
            var id = file.MediaId.ToLowerInvariant();
            var kind = "";
            var mime = "";
            var fileName = "media-" + id[..8];
            var size = file.SealedLength;
            var timestamp = new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds();
            if (info.TryGetValue(id, out var message))
            {
                kind = message.Kind;
                mime = message.Mime;
                fileName = MediaTypes.CleanFileName(message.FileName);
                if (message.Size > 0) size = message.Size;
                if (message.Timestamp > 0) timestamp = message.Timestamp;
            }
            var labels = usage.TryGetValue(id, out var found) ? found.ToList() : new List<string>();
            var sending = isSending(id);
            if (sending) labels.Add("Being sent");
            var usageText = labels.Count == 0 ? "Not in a chat" : string.Join("; ", labels);
            entries.Add(new GalleryEntry(
                id,
                kind,
                mime,
                fileName,
                size,
                timestamp,
                usageText,
                directCounts.GetValueOrDefault(id),
                groupCounts.GetValueOrDefault(id),
                ownAvatarIds.Contains(id),
                contactAvatarCounts.GetValueOrDefault(id),
                sending));
        }
        return entries
            .OrderByDescending(entry => entry.Timestamp)
            .ThenBy(entry => entry.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
