using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Kestrel.Core;
using Kestrel.Core.Crypto;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;

namespace Kestrel.App;

public sealed class ContactItem
{
    public required Contact Contact { get; init; }
    public string Name => Contact.Name;
    public string StatusText { get; set; } = "";
}

public sealed class MessageItem
{
    public string Text { get; init; } = "";
    public string TimeText { get; init; } = "";
    public HorizontalAlignment Alignment { get; init; }
    public Brush Background { get; init; } = Brushes.Transparent;
    public Brush Foreground { get; init; } = Brushes.Black;
    public Brush TimeForeground { get; init; } = Brushes.Gray;
    public Visibility TextVisibility { get; init; } = Visibility.Visible;
    public Visibility MediaVisibility { get; init; } = Visibility.Collapsed;
    public Visibility ImageVisibility { get; init; } = Visibility.Collapsed;
    public ImageSource? Preview { get; init; }
    public string MediaTitle { get; init; } = "";
    public string OpenLabel { get; init; } = "Open";
    public string MediaId { get; init; } = "";
}

public partial class MainWindow : Window
{
    private static readonly Brush MineBrush = new SolidColorBrush(Color.FromRgb(0x2F, 0x62, 0xE8));
    private static readonly Brush TheirBrush = new SolidColorBrush(Color.FromRgb(0x1C, 0x22, 0x30));
    private static readonly Brush MineTimeBrush = new SolidColorBrush(Color.FromRgb(0xC5, 0xD3, 0xFF));
    private static readonly Brush TheirTimeBrush = new SolidColorBrush(Color.FromRgb(0x8E, 0x99, 0xAD));
    private static readonly Brush TheirTextBrush = new SolidColorBrush(Color.FromRgb(0xEE, 0xF2, 0xF8));

    private string _rootDataDir = "";
    private string _dataDir = "";
    private string _vaultPath = "";
    private AppSettings _settings = new();
    private Vault? _vault;
    private StoreData? _store;
    private RelayClient? _relay;
    private Messenger? _messenger;
    private MediaStore? _mediaStore;
    private readonly Dictionary<string, ImageSource?> _previewCache = new();
    private readonly ObservableCollection<ContactItem> _contacts = new();
    private readonly List<MessageItem> _messages = new();
    private Contact? _selected;
    private DispatcherTimer? _receiveTimer;
    private DispatcherTimer? _heartbeatTimer;
    private readonly Random _rng = new();
    private readonly SemaphoreSlim _netLock = new(1, 1);
    private TorRunner? _tor;
    private TorState _torState = TorState.Disconnected;
    private bool _closing;
    private static readonly Brush TorOnBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
    private static readonly Brush TorWaitBrush = new SolidColorBrush(Color.FromRgb(0x8E, 0x99, 0xAD));
    private static readonly Brush TorOffBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B));

    public MainWindow()
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        ContactsList.ItemsSource = _contacts;
        Loaded += MainWindow_Loaded;
        Closed += (_, _) => StopSession();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _rootDataDir = AppSettings.BaseDataDir(AppSettings.ReadInstallerDataDir());
        try { Directory.CreateDirectory(_rootDataDir); } catch { /* shown when the user logs in or creates a user */ }
        ShowPanel(LoginPanel);
        LoginNameBox.Focus();
    }

    private void PrepareNewUser()
    {
        NameBox.Text = "";
        PassBox.Password = "";
        PassBox2.Password = "";
        SetError(SetupError, "");
    }

    private void ClearLogin()
    {
        LoginNameBox.Text = "";
        UnlockBox.Password = "";
        SetError(UnlockError, "");
    }

    // ---------- Tor ----------

    private void StartTor()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "Tor", "tor.exe");
        if (!File.Exists(exe))
        {
            _torState = TorState.Failed;
            SetTorUi(TorState.Failed, 0);
            StatusText.Text = "Tor is missing from the Kestrel folder.";
            return;
        }
        try
        {
            _tor?.Dispose();
            _tor = new TorRunner(exe, Path.Combine(_dataDir, "tor"));
            _tor.StateChanged += s => Dispatcher.InvokeAsync(() => OnTorState(s));
            _tor.Progress += p => Dispatcher.InvokeAsync(() =>
            {
                if (_torState == TorState.Connecting) SetTorUi(TorState.Connecting, p);
            });
            _torState = TorState.Connecting;
            SetTorUi(TorState.Connecting, 0);
            _tor.Start();
        }
        catch
        {
            OnTorState(TorState.Failed);
        }
    }

    private async void OnTorState(TorState state)
    {
        _torState = state;
        SetTorUi(state, 0);
        if (state == TorState.Connected)
        {
            await ResumeWithTorAsync();
        }
        else
        {
            StopTimersOnly();
            _relay?.Dispose();
            _relay = null;
            _messenger = null;
            if (_store?.Account is not null && MainPanel.Visibility == Visibility.Visible)
                StatusText.Text = state == TorState.Failed ? "Tor is off. Kestrel will try again." : "Connecting to Tor…";
            if (state == TorState.Failed && !_closing) RetryTorLater();
        }
    }

    private void StopTor()
    {
        _tor?.Dispose();
        _tor = null;
        _torState = TorState.Disconnected;
        StopTimersOnly();
        _relay?.Dispose();
        _relay = null;
        _messenger = null;
    }

    private void RetryTorLater()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_closing && _store?.Account is not null && _dataDir.Length > 0) StartTor();
        };
        timer.Start();
    }

    private void SetTorUi(TorState state, int percent)
    {
        switch (state)
        {
            case TorState.Connected:
                TorLight.Fill = TorOnBrush;
                TorText.Text = "Tor connected";
                break;
            case TorState.Failed:
                TorLight.Fill = TorOffBrush;
                TorText.Text = "Tor is off";
                break;
            default:
                TorLight.Fill = TorWaitBrush;
                TorText.Text = percent > 0 ? $"Connecting to Tor… {percent}%" : "Connecting to Tor…";
                break;
        }
        TorLight.ToolTip = TorText.Text;
    }

    private void ShowPanel(UIElement panel)
    {
        SetupPanel.Visibility = panel == SetupPanel ? Visibility.Visible : Visibility.Collapsed;
        LoginPanel.Visibility = panel == LoginPanel ? Visibility.Visible : Visibility.Collapsed;
        MainPanel.Visibility = panel == MainPanel ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetError(TextBlock target, string message) => target.Text = message;

    // ---------- Create account ----------

    private async void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var pass = PassBox.Password;
        var pass2 = PassBox2.Password;
        if (name.Length == 0) { SetError(SetupError, "Write a username."); return; }
        if (pass.Length < 8) { SetError(SetupError, "The passphrase must be at least 8 characters."); return; }
        if (pass != pass2) { SetError(SetupError, "The two passphrases are not the same."); return; }

        CreateButton.IsEnabled = false;
        SetError(SetupError, "");
        try
        {
            CreatedAccount? created = null;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(_rootDataDir);
                created = AccountStore.CreateAccount(_rootDataDir, name, pass);
            });
            _dataDir = created!.Account.FolderPath;
            _vaultPath = Path.Combine(_dataDir, AccountStore.VaultFileName);
            _vault = created!.Vault;
            _store = created.Store;
            _settings = AppSettings.Load(_dataDir);
            PassBox.Password = "";
            PassBox2.Password = "";
            StopTor();
            StartTor();
            await StartSessionAsync();
            await ShowServerAddressReminderAsync();
        }
        catch (Exception ex)
        {
            SetError(SetupError, ex.Message);
        }
        finally
        {
            CreateButton.IsEnabled = true;
        }
    }

    // ---------- Login ----------

    private void UnlockBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) UnlockButton_Click(sender, e);
    }

    private async void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        var name = LoginNameBox.Text.Trim();
        var pass = UnlockBox.Password;
        if (name.Length == 0) { SetError(UnlockError, "Write your username."); return; }
        if (pass.Length == 0) { SetError(UnlockError, "Write your passphrase."); return; }
        UnlockButton.IsEnabled = false;
        SetError(UnlockError, "");
        try
        {
            OpenedAccount? opened = null;
            await Task.Run(() => { opened = AccountStore.Login(_rootDataDir, name, pass); });
            _dataDir = opened!.Account.FolderPath;
            _vaultPath = Path.Combine(_dataDir, AccountStore.VaultFileName);
            _vault = opened!.Vault;
            _store = opened.Store;
            _settings = AppSettings.Load(_dataDir);
            UnlockBox.Password = "";
            StopTor();
            StartTor();
            await StartSessionAsync();
            await ShowServerAddressReminderAsync();
        }
        catch (VaultException ex)
        {
            SetError(UnlockError, ex.Message);
        }
        catch (Exception ex)
        {
            SetError(UnlockError, "Could not open the user: " + ex.Message);
        }
        finally
        {
            UnlockButton.IsEnabled = true;
        }
    }

    // ---------- Session ----------

    private async Task StartSessionAsync()
    {
        if (_store?.Account is null || _vault is null) return;

        _mediaStore = new MediaStore(_dataDir, _store.Account.ReadKey);
        _previewCache.Clear();
        HeaderName.Text = _store.Account.Name;
        HeaderId.Text = "Your private messenger";
        _contacts.Clear();
        foreach (var c in _store.Contacts) _contacts.Add(new ContactItem { Contact = c });
        ContactsList.SelectedIndex = _contacts.Count > 0 ? 0 : -1;
        ShowPanel(MainPanel);
        UpdateEmptyHint();
        await ResumeWithTorAsync();
    }

    private async Task ResumeWithTorAsync()
    {
        if (_store?.Account is null || _vault is null) return;
        if (_torState != TorState.Connected)
        {
            if (MainPanel.Visibility == Visibility.Visible)
                StatusText.Text = _torState == TorState.Failed ? "Tor is off. Kestrel will try again." : "Connecting to Tor…";
            return;
        }
        if (!_settings.HasRelayUrl)
        {
            StatusText.Text = "Connected to Tor. Open Settings and enter your Kestrel server address.";
            return;
        }
        if (!Connect())
        {
            StatusText.Text = "Cannot connect to the server. Check the server address in Settings.";
            return;
        }
        StartTimers();
        var messenger = _messenger!;
        try
        {
            await messenger.EnsureMailboxAsync();
            StatusText.Text = "Connected. You can send and receive messages.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Cannot reach the server now. Kestrel will try again. (" + ex.Message + ")";
        }
        await Task.Run(() => ReceiveTick());
    }

    private bool Connect()
    {
        _relay?.Dispose();
        _relay = null;
        _messenger = null;
        if (_store is null || _store.Account is null || !_settings.HasRelayUrl) return false;
        if (_torState != TorState.Connected || _tor is null) return false;
        try
        {
            _relay = new RelayClient(_settings.RelayUrl, _tor.SocksUrl);
            _messenger = new Messenger(_store, _relay, SaveStore, _mediaStore);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SaveStore()
    {
        if (_store is null || _vault is null) return;
        var json = JsonSerializer.Serialize(_store);
        lock (_vault) _vault.SaveStoreJson(json);
    }

    private void StartTimers()
    {
        _receiveTimer?.Stop();
        _heartbeatTimer?.Stop();

        _receiveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _receiveTimer.Tick += async (_, _) => await Task.Run(ReceiveTick);
        _receiveTimer.Start();

        _heartbeatTimer = new DispatcherTimer();
        _heartbeatTimer.Tick += async (_, _) => await HeartbeatTick();
        _heartbeatTimer.Interval = HeartbeatSchedule.NextDelay(_rng);
        _heartbeatTimer.Start();
    }

    private void StopSession()
    {
        _receiveTimer?.Stop();
        _heartbeatTimer?.Stop();
        _relay?.Dispose();
        _relay = null;
        _messenger = null;
        _mediaStore = null;
        _previewCache.Clear();
        lock (_vault ?? new object()) _vault?.Lock();
        _vault = null;
        _store = null;
    }

    private async Task ReceiveTick()
    {
        var messenger = _messenger;
        if (messenger is null) return;
        if (!await _netLock.WaitAsync(0)) return;
        try
        {
            ReceiveResult got;
            string? error = null;
            try
            {
                got = await messenger.ReceiveAsync();
            }
            catch (Exception ex)
            {
                got = new ReceiveResult();
                error = ex.Message;
            }
            // Try pending contact requests even when receiving failed.
            var sentRequests = await messenger.SendPendingContactRequestsAsync();
            await Dispatcher.InvokeAsync(() =>
            {
                if (_store is null) return;
                if (error is not null)
                {
                    if (MainPanel.Visibility == Visibility.Visible)
                        StatusText.Text = "Cannot reach the server: " + error;
                    return;
                }
                var addedNames = new List<string>();
                ContactItem? firstAdded = null;
                foreach (var contact in got.AddedContacts)
                {
                    if (_contacts.Any(i => i.Contact.UserId == contact.UserId)) continue;
                    var item = new ContactItem { Contact = contact };
                    _contacts.Add(item);
                    addedNames.Add(contact.Name);
                    firstAdded ??= item;
                }
                if (_selected is null && firstAdded is not null)
                    ContactsList.SelectedItem = firstAdded;
                if (got.Messages.Count > 0)
                {
                    RefreshMessages();
                    StatusText.Text = "New message received.";
                }
                else if (addedNames.Count == 1)
                {
                    StatusText.Text = $"New contact added: {addedNames[0]}.";
                }
                else if (addedNames.Count > 1)
                {
                    StatusText.Text = "New contacts added.";
                }
                else if (sentRequests > 0)
                {
                    StatusText.Text = sentRequests == 1
                        ? "Your invite was sent to a new contact."
                        : "Your invite was sent to new contacts.";
                }
                UpdateOnlineStatus();
            });
        }
        finally
        {
            _netLock.Release();
        }
    }

    private void UpdateOnlineStatus()
    {
        // Status endpoint is public in API v1. It shows the mailbox heartbeat.
        // We refresh it in the background so it never blocks the UI.
        var messenger = _messenger;
        var contacts = _contacts.ToList();
        if (messenger is null || contacts.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var item in contacts)
            {
                var online = await messenger.IsOnlineAsync(item.Contact);
                await Dispatcher.InvokeAsync(() =>
                {
                    item.StatusText = online == true ? "Online" : online == false ? "Offline" : "";
                });
            }
        });
    }

    private async Task HeartbeatTick()
    {
        if (_heartbeatTimer is null) return;
        _heartbeatTimer.Interval = HeartbeatSchedule.NextDelay(_rng);
        var messenger = _messenger;
        if (messenger is null) return;
        if (!await _netLock.WaitAsync(0)) return;
        try
        {
            await messenger.HeartbeatAsync();
        }
        catch
        {
            // Next heartbeat tries again.
        }
        finally
        {
            _netLock.Release();
        }
    }

    // ---------- Contacts and messages ----------

    private void ContactsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selected = (ContactsList.SelectedItem as ContactItem)?.Contact;
        RefreshMessages();
        UpdateComposerState();
        UpdateEmptyHint();
    }

    private void UpdateComposerState()
    {
        var can = _selected is not null;
        InputBox.IsEnabled = can;
        SendButton.IsEnabled = can;
        MediaButton.IsEnabled = can;
    }

    private void UpdateEmptyHint()
    {
        if (_selected is null)
        {
            EmptyHint.Text = _contacts.Count == 0
                ? "No contacts yet.\nClick Add contact to add a friend."
                : "No contact selected.";
            EmptyHint.Visibility = Visibility.Visible;
        }
        else if (_selected.Messages.Count == 0)
        {
            EmptyHint.Text = "No messages yet.\nWrite a message below.";
            EmptyHint.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyHint.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshMessages()
    {
        _messages.Clear();
        if (_selected is not null)
        {
            foreach (var m in _selected.Messages)
            {
                var time = DateTimeOffset.FromUnixTimeSeconds(m.Timestamp).ToLocalTime().ToString("dd-MM HH:mm");
                if (m.IsMedia)
                {
                    var kindText = m.Kind == "video" ? "Video" : "Image";
                    ImageSource? preview = null;
                    var imageVisibility = Visibility.Collapsed;
                    if (m.Kind == "image")
                    {
                        preview = LoadPreview(m.MediaId);
                        if (preview is not null) imageVisibility = Visibility.Visible;
                    }
                    _messages.Add(new MessageItem
                    {
                        TimeText = time,
                        Alignment = m.FromMe ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                        Background = m.FromMe ? MineBrush : TheirBrush,
                        Foreground = m.FromMe ? Brushes.White : TheirTextBrush,
                        TimeForeground = m.FromMe ? MineTimeBrush : TheirTimeBrush,
                        TextVisibility = Visibility.Collapsed,
                        MediaVisibility = Visibility.Visible,
                        ImageVisibility = imageVisibility,
                        Preview = preview,
                        MediaTitle = $"{kindText}: {m.FileName} ({FormatSize(m.Size)})",
                        OpenLabel = m.Kind == "video" ? "Open video" : "Open image",
                        MediaId = m.MediaId,
                    });
                }
                else
                {
                    _messages.Add(new MessageItem
                    {
                        Text = m.Text,
                        TimeText = time,
                        Alignment = m.FromMe ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                        Background = m.FromMe ? MineBrush : TheirBrush,
                        Foreground = m.FromMe ? Brushes.White : TheirTextBrush,
                        TimeForeground = m.FromMe ? MineTimeBrush : TheirTimeBrush,
                    });
                }
            }
        }
        MessagesList.ItemsSource = null;
        MessagesList.ItemsSource = _messages;
        MessageScroll.ScrollToEnd();
        UpdateEmptyHint();
    }

    private ImageSource? LoadPreview(string mediaId)
    {
        if (_previewCache.TryGetValue(mediaId, out var cached)) return cached;
        ImageSource? result = null;
        if (_mediaStore is not null)
        {
            try
            {
                var bytes = _mediaStore.Read(mediaId);
                result = ImageCodec.Decode(bytes, 360);
            }
            catch
            {
                result = null;
            }
        }
        _previewCache[mediaId] = result;
        return result;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " bytes";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        return (bytes / (1024.0 * 1024.0)).ToString("0.0") + " MB";
    }

    private void MediaOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _mediaStore is null) return;
        if ((sender as FrameworkElement)?.Tag is not string mediaId) return;
        var msg = _selected.Messages.FirstOrDefault(m => m.IsMedia && m.MediaId == mediaId);
        if (msg is null) return;
        var win = new MediaViewerWindow(_mediaStore, msg) { Owner = this };
        win.ShowDialog();
    }

    private async void MediaSave_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaStore is null) return;
        if ((sender as FrameworkElement)?.Tag is not string mediaId) return;
        if (_selected is null) return;
        var msg = _selected.Messages.FirstOrDefault(m => m.IsMedia && m.MediaId == mediaId);
        if (msg is null) return;
        var kindText = msg.Kind == "video" ? "video" : "image";
        var fileName = MediaTypes.CleanFileName(msg.FileName);
        var ext = Path.GetExtension(fileName);
        var filter = ext.Length > 1
            ? $"{char.ToUpperInvariant(kindText[0])}{kindText[1..]}|*{ext}|All files|*.*"
            : "All files|*.*";
        var dlg = new SaveFileDialog
        {
            Title = "Save " + kindText,
            Filter = filter,
            FileName = fileName,
            DefaultExt = ext.TrimStart('.'),
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var media = _mediaStore;
            var bytes = await Task.Run(() => media.Read(mediaId));
            await File.WriteAllBytesAsync(dlg.FileName, bytes);
            StatusText.Text = $"{char.ToUpperInvariant(kindText[0])}{kindText[1..]} saved: {Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"{char.ToUpperInvariant(kindText[0])}{kindText[1..]} not saved: {ex.Message}";
        }
    }

    private async void MediaDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaStore is null || _store is null || _selected is null) return;
        if ((sender as FrameworkElement)?.Tag is not string mediaId) return;
        var contact = _selected;
        var msg = contact.Messages.FirstOrDefault(m => m.IsMedia && m.MediaId == mediaId);
        if (msg is null) return;
        var kindText = msg.Kind == "video" ? "video" : "image";
        var answer = MessageBox.Show(
            $"Delete this {kindText} from Kestrel?\nThe message and the sealed file are removed from your user folder.",
            "Kestrel", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        await _netLock.WaitAsync();
        try
        {
            if (_store is null || _mediaStore is null) return;
            // Receiving can add messages while the question is open. Check again.
            if (!contact.Messages.Contains(msg)) return;
            contact.Messages.Remove(msg);
            // Keep the sealed file if another message still points to the same media.
            var stillUsed = _store.Contacts.Any(c => c.Messages.Any(m => m.IsMedia && m.MediaId == mediaId));
            if (!stillUsed) _mediaStore.Delete(mediaId);
            SaveStore();
            _previewCache.Remove(mediaId);
            RefreshMessages();
            UpdateComposerState();
            StatusText.Text = $"{char.ToUpperInvariant(kindText[0])}{kindText[1..]} deleted.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"{char.ToUpperInvariant(kindText[0])}{kindText[1..]} not deleted: {ex.Message}";
        }
        finally
        {
            _netLock.Release();
        }
    }

    private void MessageBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SendButton_Click(sender, e);
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _messenger is null) return;
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        if (text.Length > 8000)
        {
            StatusText.Text = "The message is too long.";
            return;
        }
        var contact = _selected;
        var messenger = _messenger;
        // Clear the box now so the user can type and send the next message.
        // The lock is held only for one packet, so text goes out between media chunks.
        InputBox.Text = "";
        await _netLock.WaitAsync();
        try
        {
            await messenger.SendTextAsync(contact, text);
            RefreshMessages();
            StatusText.Text = "Message sent.";
        }
        catch (Exception ex)
        {
            if (InputBox.Text.Length == 0) InputBox.Text = text;
            StatusText.Text = "Message not sent: " + ex.Message;
        }
        finally
        {
            _netLock.Release();
        }
        if (InputBox.IsEnabled) InputBox.Focus();
    }

    private async void MediaButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _messenger is null || _mediaStore is null) return;
        var dlg = new OpenFileDialog
        {
            Title = "Send image or video",
            Filter = "Images and videos|*.jpg;*.jpeg;*.png;*.gif;*.bmp;*.webp;*.tif;*.tiff;*.mp4;*.m4v;*.mov;*.wmv;*.webm;*.mkv;*.avi|" +
                     "Images|*.jpg;*.jpeg;*.png;*.gif;*.bmp;*.webp;*.tif;*.tiff|" +
                     "Videos|*.mp4;*.m4v;*.mov;*.wmv;*.webm;*.mkv;*.avi",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dlg.ShowDialog(this) != true) return;
        var path = dlg.FileName;
        if (!MediaTypes.TryGet(Path.GetFileName(path), out var info))
        {
            StatusText.Text = "This file type is not supported. Use common image or video files.";
            return;
        }
        FileInfo fileInfo;
        try { fileInfo = new FileInfo(path); }
        catch
        {
            StatusText.Text = "Kestrel cannot read this file.";
            return;
        }
        if (!fileInfo.Exists)
        {
            StatusText.Text = "The file does not exist.";
            return;
        }
        if (fileInfo.Length == 0)
        {
            StatusText.Text = "The file is empty.";
            return;
        }
        if (fileInfo.Length > MediaLimits.MaxMediaBytes)
        {
            StatusText.Text = "The file is too large. Use a file up to 50 MB.";
            return;
        }

        var contact = _selected;
        var messenger = _messenger;
        var kind = info.Kind;
        var kindText = kind == "video" ? "Video" : "Image";
        var fileName = fileInfo.Name;
        var mime = info.Mime;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            // Seal the file and prepare the transfer off the UI thread.
            var transfer = await Task.Run(() => messenger.PrepareMedia(contact, bytes, kind, fileName, mime, ""));
            var total = transfer.TotalChunks;
            while (transfer.SentChunks < total)
            {
                if (_store is null || _messenger is null) return;
                // Take the send lock for one chunk only, then let other sends go.
                await _netLock.WaitAsync();
                try
                {
                    if (_store is null || _messenger is null) return;
                    await messenger.SendNextMediaChunkAsync(transfer);
                }
                finally
                {
                    _netLock.Release();
                }
                if (MainPanel.Visibility == Visibility.Visible)
                    StatusText.Text = $"Sending {kindText.ToLowerInvariant()}… {transfer.SentChunks}/{total}";
                await Task.Yield();
            }
            RefreshMessages();
            StatusText.Text = kindText + " sent.";
        }
        catch (Exception ex)
        {
            StatusText.Text = kindText + " not sent: " + ex.Message;
        }
    }

    // ---------- Buttons ----------

    private void InviteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store?.Account is null) return;
        var code = AccountFactory.MakeInvite(_store.Account).ToCode();
        var win = new InviteWindow(code, _store.Account.Name) { Owner = this };
        win.ShowDialog();
    }

    private async void AddContactButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null) return;
        var win = new AddContactWindow { Owner = this };
        if (win.ShowDialog() != true || win.ResultInvite is null) return;
        var invite = win.ResultInvite;
        if (_store.Account?.UserId == invite.UserId)
        {
            MessageBox.Show("That is your own invite code.", "Kestrel", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var contact = Contact.FromInvite(invite, win.ResultName);
        // Kestrel sends your invite so the contact adds you automatically.
        contact.ContactRequestPending = true;
        var alreadyAdded = false;
        await _netLock.WaitAsync();
        try
        {
            if (_store is null) return;
            // A contact request may have added this contact while the dialog was open.
            alreadyAdded = _store.Contacts.Any(c => c.UserId == contact.UserId);
            if (!alreadyAdded)
            {
                _store.Contacts.Add(contact);
                SaveStore();
            }
        }
        finally
        {
            _netLock.Release();
        }
        if (alreadyAdded)
        {
            MessageBox.Show("This contact is already in your list.", "Kestrel", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var item = new ContactItem { Contact = contact };
        _contacts.Add(item);
        ContactsList.SelectedItem = item;
        UpdateOnlineStatus();
        StatusText.Text = $"Contact added. Sending your invite to {contact.Name}…";
        await SendContactRequestAsync(contact);
    }

    private async Task SendContactRequestAsync(Contact contact)
    {
        var messenger = _messenger;
        if (messenger is null)
        {
            if (MainPanel.Visibility == Visibility.Visible)
                StatusText.Text = "Contact added. Kestrel will send your invite when it connects.";
            return;
        }
        await _netLock.WaitAsync();
        try
        {
            if (_store is null || _messenger is null) return;
            var sent = await messenger.SendContactRequestAsync(contact);
            if (MainPanel.Visibility == Visibility.Visible)
            {
                if (sent)
                    StatusText.Text = $"Contact added. Your invite was sent to {contact.Name}.";
                else if (!contact.ContactRequestPending)
                    StatusText.Text = "Contact added.";
            }
        }
        catch (Exception)
        {
            if (MainPanel.Visibility == Visibility.Visible)
                StatusText.Text = "Contact added. Kestrel will send your invite when it can.";
        }
        finally
        {
            _netLock.Release();
        }
    }

    private async Task ShowServerAddressReminderAsync()
    {
        if (_store?.Account is null || _vault is null) return;
        if (_settings.HasRelayUrl) return;
        var reminder = new ServerReminderWindow { Owner = this };
        if (reminder.ShowDialog() != true) return;
        await OpenSettingsAsync();
    }

    private async Task OpenSettingsAsync()
    {
        if (_store is null || _vault is null) return;
        var win = new SettingsWindow(_settings) { Owner = this };
        if (win.ShowDialog() != true) return;
        try
        {
            win.Result.Save(_dataDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Settings not saved: " + ex.Message, "Kestrel",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _settings = win.Result;
        StopTimersOnly();
        StatusText.Text = "Settings saved. Connecting…";
        await ResumeWithTorAsync();
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        await OpenSettingsAsync();
    }

    private void StopTimersOnly()
    {
        _receiveTimer?.Stop();
        _heartbeatTimer?.Stop();
    }

    private void NewUserButton_Click(object sender, RoutedEventArgs e)
    {
        PrepareNewUser();
        ShowPanel(SetupPanel);
        NameBox.Focus();
    }

    private void BackToLoginButton_Click(object sender, RoutedEventArgs e)
    {
        ClearLogin();
        ShowPanel(LoginPanel);
        LoginNameBox.Focus();
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        StopSession();
        StopTor();
        _contacts.Clear();
        _messages.Clear();
        MessagesList.ItemsSource = null;
        ContactsList.ItemsSource = null;
        ContactsList.ItemsSource = _contacts;
        HeaderName.Text = "";
        HeaderId.Text = "";
        InputBox.Text = "";
        _selected = null;
        UpdateComposerState();
        EmptyHint.Visibility = Visibility.Collapsed;
        _dataDir = "";
        _vaultPath = "";
        _settings = new AppSettings();
        ClearLogin();
        ShowPanel(LoginPanel);
        LoginNameBox.Focus();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        StopSession();
        StopTor();
    }
}
