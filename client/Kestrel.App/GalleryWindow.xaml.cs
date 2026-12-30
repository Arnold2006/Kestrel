using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using Kestrel.Core.Storage;
using Microsoft.Win32;

namespace Kestrel.App;

/// <summary>One row in the Gallery list. Image previews load one at a time in the background.</summary>
public sealed class GalleryItem : INotifyPropertyChanged
{
    /// <summary>Larger files are not read in the background. The user can check them with View.</summary>
    public const long AutoInspectLimitBytes = 64L * 1024 * 1024;

    private readonly GalleryEntry _entry;
    private string _kind;
    private string _mime;
    private string _fileName;
    private long _size;
    private ImageSource? _thumbnail;
    private bool _inspectionDone;
    private bool _manualCheck;
    private bool _unreadable;

    public GalleryItem(GalleryEntry entry)
    {
        _entry = entry;
        _kind = entry.Kind ?? "";
        _mime = entry.Mime ?? "";
        _fileName = entry.FileName ?? "";
        _size = entry.Size;
        // Video and archive files do not need a preview read. Images get a preview
        // unless they are very large. Files with no saved message details are checked
        // in the background only when they are small enough.
        _inspectionDone = _kind is MediaTypes.VideoKind or MediaTypes.FileKind;
        if (_kind == MediaTypes.ImageKind && entry.Size > AutoInspectLimitBytes) _inspectionDone = true;
        if (_kind.Length == 0 && entry.Size > AutoInspectLimitBytes)
        {
            _inspectionDone = true;
            _manualCheck = true;
        }
    }

    public string MediaId => _entry.MediaId;
    public long Timestamp => _entry.Timestamp;
    public string UsageText => _entry.UsageText;
    public int Messages => _entry.Messages;
    public bool OwnAvatar => _entry.OwnAvatar;
    public int ContactAvatars => _entry.ContactAvatars;
    public bool IsSending => _entry.IsSending;
    public string Kind => _kind;
    public string Mime => _mime;
    public string FileName => _fileName;
    public long Size => _size;
    public bool NeedsInspection => !_inspectionDone;
    public bool IsUnchecked => !_unreadable && _manualCheck && _kind.Length == 0;
    public ImageSource? Thumbnail => _thumbnail;
    public Visibility ThumbnailVisibility => _thumbnail is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility PlaceholderVisibility => _thumbnail is null ? Visibility.Visible : Visibility.Collapsed;
    public bool CanView => !_unreadable && (_kind is MediaTypes.ImageKind or MediaTypes.VideoKind || IsUnchecked);
    public string ViewTip => _unreadable
        ? "This file cannot be read."
        : CanView && _kind.Length > 0
            ? "Open in Kestrel"
            : IsUnchecked
                ? "Check this file and open it if it is an image or video."
                : _kind.Length == 0
                    ? "Kestrel is still checking this file."
                    : "Only images and videos open in Kestrel. Use Export for other files.";
    public string PlaceholderText => _unreadable
        ? "UNREADABLE"
        : IsUnchecked
            ? "CHECK"
            : _kind switch
            {
                MediaTypes.ImageKind => "IMAGE",
                MediaTypes.VideoKind => "VIDEO",
                MediaTypes.FileKind => "FILE",
                _ => "CHECKING",
            };
    public string FileSizeText => FormatSize(_size);
    public string DateText => DateTimeOffset.FromUnixTimeSeconds(_entry.Timestamp).ToLocalTime().ToString("dd-MM-yyyy HH:mm");
    public string DetailsText => $"{TypeName} | {FileSizeText} | {DateText}";

    private string TypeName => _unreadable
        ? "Unreadable"
        : _kind switch
        {
            MediaTypes.ImageKind => "Image",
            MediaTypes.VideoKind => "Video",
            MediaTypes.FileKind => "File",
            _ => _manualCheck ? "Media file" : "Checking...",
        };

    public void SetInspected(string kind, string mime, string fileName, long size, ImageSource? thumbnail)
    {
        _inspectionDone = true;
        _unreadable = false;
        _kind = kind;
        _mime = mime;
        if (!string.IsNullOrWhiteSpace(fileName)) _fileName = fileName;
        _size = size;
        _thumbnail = thumbnail;
        OnPropertyChanged(string.Empty);
    }

    public void SetUnreadable()
    {
        _inspectionDone = true;
        _unreadable = true;
        _thumbnail = null;
        OnPropertyChanged(string.Empty);
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " bytes";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        return (bytes / (1024.0 * 1024.0)).ToString("0.0") + " MB";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Shows every sealed media file in the user folder, including files that no
/// chat message uses. An image or video can open in the media viewer. Export
/// writes the original bytes to a file the user picks. Delete removes the
/// sealed file and its chat messages and profile picture links.
/// </summary>
public partial class GalleryWindow : Window
{
    private sealed record InspectionResult(string Kind, string Mime, string FileName, long Size, ImageSource? Thumbnail);

    private readonly MediaStore _media;
    private readonly Func<Task<IReadOnlyList<GalleryEntry>>> _loadEntries;
    private readonly Func<string, Task<MediaReferenceRemoval>> _deleteMedia;
    private readonly ObservableCollection<GalleryItem> _items = new();
    private CancellationTokenSource? _inspectCts;
    private Task? _inspectTask;
    private bool _closing;
    private bool _busy;

    public GalleryWindow(MediaStore media, Func<Task<IReadOnlyList<GalleryEntry>>> loadEntries,
        Func<string, Task<MediaReferenceRemoval>> deleteMedia)
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        _media = media;
        _loadEntries = loadEntries;
        _deleteMedia = deleteMedia;
        ItemsList.ItemsSource = _items;
        Loaded += async (_, _) => await ReloadAsync();
        Closed += (_, _) =>
        {
            _closing = true;
            CancelInspection();
        };
    }

    private async Task ReloadAsync()
    {
        if (_busy || _closing) return;
        await StopInspectionAsync();
        if (_closing) return;
        RefreshButton.IsEnabled = false;
        StatusText.Text = "Loading...";
        IReadOnlyList<GalleryEntry> entries;
        try
        {
            entries = await _loadEntries();
        }
        catch (Exception ex)
        {
            if (!_closing)
            {
                StatusText.Text = "The Gallery could not load: " + ex.Message;
                RefreshButton.IsEnabled = true;
            }
            return;
        }
        if (_closing) return;
        _items.Clear();
        foreach (var entry in entries) _items.Add(new GalleryItem(entry));
        RefreshButton.IsEnabled = true;
        UpdateSummary();
        StatusText.Text = _items.Count == 0 ? "No media files." : "";
        StartInspection();
    }

    private void UpdateSummary()
    {
        var count = _items.Count;
        CountText.Text = count == 1 ? "1 media file" : $"{count} media files";
        EmptyHint.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartInspection()
    {
        if (_closing) return;
        CancelInspection();
        var pending = _items.Where(i => i.NeedsInspection).ToList();
        if (pending.Count == 0) return;
        var cts = new CancellationTokenSource();
        _inspectCts = cts;
        _inspectTask = InspectAsync(pending, cts);
    }

    private void CancelInspection()
    {
        var cts = _inspectCts;
        _inspectCts = null;
        _inspectTask = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { /* the task has finished */ }
        }
    }

    private async Task StopInspectionAsync()
    {
        var task = _inspectTask;
        CancelInspection();
        if (task is not null)
        {
            try { await task; } catch { /* the Gallery is reloading or closing */ }
        }
    }

    /// <summary>Read sealed files one at a time. This finds the type of small files with no
    /// message details and makes small previews for images without freezing the window.</summary>
    private async Task InspectAsync(List<GalleryItem> pending, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            foreach (var item in pending)
            {
                if (_closing || token.IsCancellationRequested) return;
                var id = item.MediaId;
                var knownKind = item.Kind;
                var knownMime = item.Mime;
                InspectionResult? result = null;
                var failed = false;
                try
                {
                    result = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        var bytes = _media.Read(id);
                        token.ThrowIfCancellationRequested();
                        return InspectData(id, knownKind, knownMime, bytes, makePreview: true);
                    }, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    failed = true;
                }
                if (_closing || token.IsCancellationRequested) return;
                if (failed || result is null) item.SetUnreadable();
                else item.SetInspected(result.Kind, result.Mime, result.FileName, result.Size, result.Thumbnail);
            }
        }
        finally
        {
            try { cts.Dispose(); } catch { /* ignore */ }
        }
    }

    private static InspectionResult InspectData(string id, string knownKind, string knownMime, byte[] bytes, bool makePreview)
    {
        var kind = knownKind;
        var mime = knownMime;
        var fileName = "";
        if (kind is not (MediaTypes.ImageKind or MediaTypes.VideoKind or MediaTypes.FileKind))
        {
            if (MediaTypes.TrySniff(bytes, out var sniffed))
            {
                kind = sniffed.Kind;
                mime = sniffed.Mime;
                fileName = "media-" + id[..8] + sniffed.Extension;
            }
            else
            {
                kind = MediaTypes.FileKind;
                mime = "application/octet-stream";
                fileName = "media-" + id[..8] + ".bin";
            }
        }
        ImageSource? thumbnail = null;
        if (makePreview && kind == MediaTypes.ImageKind)
            thumbnail = ImageCodec.Decode(bytes, 320);
        return new InspectionResult(kind, mime, fileName, bytes.LongLength, thumbnail);
    }

    /// <summary>Check a large file with no saved message details when the user clicks View.</summary>
    private async Task<bool> CheckItemAsync(GalleryItem item)
    {
        if (_busy || _closing) return false;
        SetBusy(true, "Checking file...");
        await StopInspectionAsync();
        if (_closing) return false;
        InspectionResult? result = null;
        var failed = false;
        try
        {
            var id = item.MediaId;
            result = await Task.Run(() =>
            {
                var bytes = _media.Read(id);
                return InspectData(id, "", "", bytes, makePreview: false);
            });
        }
        catch
        {
            failed = true;
        }
        if (_closing) return false;
        if (failed || result is null) item.SetUnreadable();
        else item.SetInspected(result.Kind, result.Mime, result.FileName, result.Size, result.Thumbnail);
        SetBusy(false);
        StartInspection();
        return !failed && result is not null;
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        RefreshButton.IsEnabled = !busy;
        ItemsList.IsEnabled = !busy;
        if (status is not null) StatusText.Text = status;
    }

    private GalleryItem? FindItem(object sender)
    {
        if ((sender as FrameworkElement)?.Tag is not string mediaId) return null;
        return _items.FirstOrDefault(i => string.Equals(i.MediaId, mediaId, StringComparison.OrdinalIgnoreCase));
    }

    private static string KindText(string kind) => kind switch
    {
        MediaTypes.ImageKind => "image",
        MediaTypes.VideoKind => "video",
        MediaTypes.FileKind => "file",
        _ => "media file",
    };

    private static string CapitalizedKind(string kind)
    {
        var text = KindText(kind);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    private async void ViewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing) return;
        var item = FindItem(sender);
        if (item is null) return;
        if (item.IsUnchecked)
        {
            await CheckItemAsync(item);
            if (_closing) return;
        }
        if (!item.CanView)
        {
            StatusText.Text = "This file cannot be shown in Kestrel. Use Export to save it.";
            return;
        }
        var message = new ChatMessage
        {
            Kind = item.Kind,
            MediaId = item.MediaId,
            FileName = item.FileName,
            Mime = item.Mime,
            Size = item.Size,
            Timestamp = item.Timestamp,
        };
        var win = new MediaViewerWindow(_media, message) { Owner = this };
        win.ShowDialog();
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing) return;
        var item = FindItem(sender);
        if (item is null) return;
        var kindText = KindText(item.Kind);
        var fileName = MediaTypes.CleanFileName(item.FileName);
        var ext = Path.GetExtension(fileName);
        var filter = ext.Length > 1
            ? $"{CapitalizedKind(item.Kind)}|*{ext}|All files|*.*"
            : "All files|*.*";
        var dlg = new SaveFileDialog
        {
            Title = "Export " + kindText,
            Filter = filter,
            FileName = fileName,
            DefaultExt = ext.TrimStart('.'),
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        SetBusy(true, "Exporting...");
        try
        {
            var mediaId = item.MediaId;
            var bytes = await Task.Run(() => _media.Read(mediaId));
            await File.WriteAllBytesAsync(dlg.FileName, bytes);
            if (!_closing) StatusText.Text = $"{CapitalizedKind(item.Kind)} exported: {Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            if (!_closing) StatusText.Text = "Not exported: " + ex.Message;
        }
        finally
        {
            if (!_closing) SetBusy(false);
        }
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing) return;
        var item = FindItem(sender);
        if (item is null) return;
        if (item.IsSending)
        {
            MessageBox.Show(this, "This media file is still being sent. Wait until the send finishes.",
                "Kestrel", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var kindText = KindText(item.Kind);
        var text = $"Delete this {kindText} from Kestrel?\n{item.FileName}";
        if (item.Messages > 0)
        {
            text += $"\n\nIt is used by {item.Messages} chat message{(item.Messages == 1 ? "" : "s")}. " +
                    "Those messages will also be removed from your chats.";
        }
        if (item.OwnAvatar)
            text += "\n\nIt is your profile picture. Your profile picture will be removed.";
        if (item.ContactAvatars > 0)
        {
            text += $"\n\nIt is used as a profile picture for {item.ContactAvatars} " +
                    $"contact{(item.ContactAvatars == 1 ? "" : "s")}. That picture will be removed.";
        }
        text += "\n\nThe sealed file will be removed from your user folder. The other person keeps their copy.";
        var answer = MessageBox.Show(this, text, "Delete media", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        SetBusy(true, "Deleting...");
        await StopInspectionAsync();
        try
        {
            if (_closing) return;
            var result = await _deleteMedia(item.MediaId);
            if (_closing) return;
            _items.Remove(item);
            UpdateSummary();
            var messages = result.Messages;
            var kindName = CapitalizedKind(item.Kind);
            StatusText.Text = messages > 0
                ? $"{kindName} deleted. {messages} chat message{(messages == 1 ? "" : "s")} removed."
                : $"{kindName} deleted.";
        }
        catch (Exception ex)
        {
            if (!_closing) StatusText.Text = "Not deleted: " + ex.Message;
        }
        finally
        {
            if (!_closing)
            {
                SetBusy(false);
                StartInspection();
            }
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing) return;
        await ReloadAsync();
    }
}
