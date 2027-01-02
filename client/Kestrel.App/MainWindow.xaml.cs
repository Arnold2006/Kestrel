using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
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

public sealed class ContactItem : INotifyPropertyChanged
{
    private static readonly Brush OnlineBrush = FrozenBrush(0x4A, 0xDE, 0x80);
    private static readonly Brush OfflineBrush = FrozenBrush(0x5A, 0x64, 0x75);
    private string _statusText = "Last seen: unknown";
    private Brush _presenceBrush = OfflineBrush;
    private ImageSource? _avatar;
    private bool _hasUnread;

    public required Contact Contact { get; init; }
    public string Name => Contact.Name;
    public string Initial => AvatarImage.InitialOf(Contact.Name);

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText == value) return;
            _statusText = value;
            OnPropertyChanged();
        }
    }

    public Brush PresenceBrush
    {
        get => _presenceBrush;
        private set
        {
            if (ReferenceEquals(_presenceBrush, value)) return;
            _presenceBrush = value;
            OnPropertyChanged();
        }
    }

    public ImageSource? Avatar
    {
        get => _avatar;
        private set
        {
            if (ReferenceEquals(_avatar, value)) return;
            _avatar = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AvatarVisibility));
            OnPropertyChanged(nameof(InitialVisibility));
        }
    }

    public Visibility AvatarVisibility => _avatar is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InitialVisibility => _avatar is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnreadVisibility => _hasUnread ? Visibility.Visible : Visibility.Collapsed;

    public void SetUnread(bool unread)
    {
        if (_hasUnread == unread) return;
        _hasUnread = unread;
        OnPropertyChanged(nameof(UnreadVisibility));
    }

    public void SetPresence(bool online, string text)
    {
        PresenceBrush = online ? OnlineBrush : OfflineBrush;
        StatusText = text;
    }

    public void SetAvatar(ImageSource? image) => Avatar = image;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class GroupItem : INotifyPropertyChanged
{
    public required Group Group { get; init; }
    public string Name => Group.Name;
    public string Initial => AvatarImage.InitialOf(Group.Name);
    public string CountText => Group.Members.Count == 1 ? "1 member" : $"{Group.Members.Count} members";
    public string MembersText => "Members: " + string.Join(", ", Group.Members.Select(m => Group.MemberName(m.UserId)));
    private bool _hasUnread;
    public Visibility UnreadVisibility => _hasUnread ? Visibility.Visible : Visibility.Collapsed;

    public void SetUnread(bool unread)
    {
        if (_hasUnread == unread) return;
        _hasUnread = unread;
        OnPropertyChanged(nameof(UnreadVisibility));
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Initial));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(MembersText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class InviteItem : INotifyPropertyChanged
{
    public required GroupInvite Invite { get; init; }
    public string GroupName => Invite.GroupName;
    public string Initial => AvatarImage.InitialOf(Invite.GroupName);
    public string FromText => "From " + (string.IsNullOrWhiteSpace(Invite.CreatorName) ? "Contact" : Invite.CreatorName);
    public string MembersText => "Members: " + string.Join(", ", Invite.Members.Select(m => Group.DisplayName(m)));

    public void Refresh()
    {
        OnPropertyChanged(nameof(GroupName));
        OnPropertyChanged(nameof(Initial));
        OnPropertyChanged(nameof(FromText));
        OnPropertyChanged(nameof(MembersText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MessageItem
{
    public string Text { get; init; } = "";
    public string SenderName { get; init; } = "";
    public Visibility SenderVisibility { get; init; } = Visibility.Collapsed;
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
    public Visibility OpenVisibility { get; init; } = Visibility.Visible;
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
    private readonly MessageSoundNotifier _messageSound = new(NotificationSound.Play);
    private Vault? _vault;
    private StoreData? _store;
    private RelayClient? _relay;
    private Messenger? _messenger;
    private MediaStore? _mediaStore;
    private readonly Dictionary<string, ImageSource?> _previewCache = new();
    private readonly Dictionary<string, ImageSource?> _avatarCache = new();
    private readonly HashSet<string> _activeMediaIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _mediaBatchActive;
    private readonly ObservableCollection<ContactItem> _contacts = new();
    private readonly ObservableCollection<GroupItem> _groups = new();
    private readonly ObservableCollection<InviteItem> _invites = new();
    private readonly List<MessageItem> _messages = new();
    private Contact? _selected;
    private Group? _selectedGroup;
    private bool _syncingSelection;
    private static readonly TimeSpan NormalReceiveInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DownloadReceiveInterval = TimeSpan.FromMilliseconds(500);
    private DispatcherTimer? _receiveTimer;
    private DispatcherTimer? _heartbeatTimer;
    private DispatcherTimer? _presenceTimer;
    private bool _loginDownloadActive;
    private int _loginDownloadMessages;
    private int _loginDownloadFiles;
    private bool _showingDownloadStatus;
    private string _currentFileProgress = "";
    private readonly SemaphoreSlim _presenceLock = new(1, 1);
    private readonly Random _rng = new();
    private readonly SemaphoreSlim _netLock = new(1, 1);
    private TorRunner? _tor;
    private TorState _torState = TorState.Disconnected;
    private bool _sessionStarted;
    private bool _serverReady;
    private volatile bool _mailboxReady;
    private bool _closing;
    private bool _deletingAccount;
    private static readonly Brush TorOnBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
    private static readonly Brush TorWaitBrush = new SolidColorBrush(Color.FromRgb(0x8E, 0x99, 0xAD));
    private static readonly Brush TorOffBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B));

    public MainWindow()
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        ContactsList.ItemsSource = _contacts;
        GroupsList.ItemsSource = _groups;
        InvitesList.ItemsSource = _invites;
        Loaded += MainWindow_Loaded;
        Activated += (_, _) => _ = MarkSelectedConversationReadAsync();
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) _ = MarkSelectedConversationReadAsync();
        };
        Closed += (_, _) => StopSession();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _rootDataDir = AppSettings.BaseDataDir(AppSettings.ReadInstallerDataDir());
        try { Directory.CreateDirectory(_rootDataDir); } catch { /* shown when the user logs in or creates a user */ }
        try { AccountStore.ProtectUserFolders(_rootDataDir); } catch { /* login tries again */ }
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
        SetServerReady(false);
        SetTorUi(state, 0);
        if (state == TorState.Connected)
        {
            if (_sessionStarted)
                await ResumeWithTorAsync();
        }
        else
        {
            StopTimersOnly();
            _relay?.Dispose();
            _relay = null;
            _messenger = null;
            _mailboxReady = false;
            UpdateComposerState();
            if (_sessionStarted)
                StatusText.Text = state == TorState.Failed ? "Tor is off. Kestrel will try again." : "Connecting to Tor…";
            if (state == TorState.Failed && !_closing && _sessionStarted) RetryTorLater();
        }
    }

    private void StopTor()
    {
        _tor?.Dispose();
        _tor = null;
        _torState = TorState.Disconnected;
        _serverReady = false;
        _mailboxReady = false;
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
            if (!_closing && _sessionStarted) StartTor();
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
            StopSession();
            StopTor();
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
        if (e.Key == Key.Enter && UnlockButton.IsEnabled) UnlockButton_Click(sender, e);
    }

    private async void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        if (!UnlockButton.IsEnabled) return;
        var name = LoginNameBox.Text.Trim();
        var pass = UnlockBox.Password;
        if (name.Length == 0) { SetError(UnlockError, "Write your username."); return; }
        if (pass.Length == 0) { SetError(UnlockError, "Write your passphrase."); return; }
        UnlockButton.IsEnabled = false;
        NewUserButton.IsEnabled = false;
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
            StopSession();
            StopTor();
            SetError(UnlockError, ex.Message);
        }
        catch (Exception ex)
        {
            StopSession();
            StopTor();
            SetError(UnlockError, "Could not open the user: " + ex.Message);
        }
        finally
        {
            UnlockButton.IsEnabled = true;
            NewUserButton.IsEnabled = true;
        }
    }

    // ---------- Session ----------

    private async Task StartSessionAsync()
    {
        if (_store?.Account is null || _vault is null) return;

        _mediaStore = new MediaStore(_dataDir, _store.Account.ReadKey);
        _previewCache.Clear();
        _avatarCache.Clear();
        HeaderName.Text = _store.Account.Name;
        HeaderId.Text = "Your private messenger";
        UpdateHeaderAvatar();
        _syncingSelection = true;
        try
        {
            _contacts.Clear();
            _groups.Clear();
            _invites.Clear();
            _selected = null;
            _selectedGroup = null;
            ContactsList.SelectedItem = null;
            GroupsList.SelectedItem = null;
            foreach (var c in _store.Contacts.Where(c => !c.GroupOnly))
            {
                var item = new ContactItem { Contact = c };
                item.SetUnread(c.HasUnread);
                ApplyContactAvatar(item);
                _contacts.Add(item);
            }
            foreach (var g in _store.Groups)
            {
                var item = new GroupItem { Group = g };
                item.SetUnread(g.HasUnread);
                _groups.Add(item);
            }
            foreach (var i in _store.GroupInvites) _invites.Add(new InviteItem { Invite = i });
            UpdateGroupsHeader();
            if (_contacts.Count > 0)
            {
                ContactsList.SelectedIndex = 0;
                _selected = (_contacts[0]).Contact;
            }
            else if (_groups.Count > 0)
            {
                GroupsList.SelectedIndex = 0;
                _selectedGroup = _groups[0].Group;
            }
        }
        finally
        {
            _syncingSelection = false;
        }
        RefreshMessages();
        UpdateComposerState();
        ShowPanel(MainPanel);
        _sessionStarted = true;
        UpdateEmptyHint();
        await MarkSelectedConversationReadAsync();
        await ResumeWithTorAsync();
    }

    private void SetServerReady(bool ready)
    {
        if (_serverReady == ready) return;
        _serverReady = ready;
        UpdateComposerState();
    }

    private static bool IsConnectionError(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or IOException ||
        (ex.InnerException is not null && IsConnectionError(ex.InnerException));

    private async Task ResumeWithTorAsync()
    {
        if (_store?.Account is null || _vault is null) return;
        SetServerReady(false);
        _mailboxReady = false;
        if (_torState != TorState.Connected)
        {
            if (_sessionStarted)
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
        var messenger = _messenger!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await messenger.EnsureMailboxAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Cannot reach the server now. Kestrel will try again. (" + ex.Message + ")";
            StartTimers();
            return;
        }
        _mailboxReady = true;
        SetServerReady(true);
        StartTimers();
        ResetDownloadTracking();
        _messageSound.Reset();
        _loginDownloadActive = true;
        _showingDownloadStatus = true;
        StatusText.Text = "Connected. Checking for new messages and files…";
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

        _receiveTimer = new DispatcherTimer { Interval = NormalReceiveInterval };
        _receiveTimer.Tick += async (_, _) => await Task.Run(ReceiveTick);
        _receiveTimer.Start();

        _heartbeatTimer = new DispatcherTimer();
        _heartbeatTimer.Tick += async (_, _) => await HeartbeatTick();
        _heartbeatTimer.Interval = HeartbeatSchedule.NextDelay(_rng);
        _heartbeatTimer.Start();

        _presenceTimer?.Stop();
        _presenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _presenceTimer.Tick += async (_, _) => await RefreshPresenceAsync();
        _presenceTimer.Start();
        _ = RefreshPresenceAsync();
    }

    private void ResetDownloadTracking()
    {
        _loginDownloadActive = false;
        _loginDownloadMessages = 0;
        _loginDownloadFiles = 0;
        _showingDownloadStatus = false;
        _currentFileProgress = "";
    }

    private void StopSession()
    {
        _sessionStarted = false;
        _serverReady = false;
        _mailboxReady = false;
        ResetDownloadTracking();
        _messageSound.Reset();
        _receiveTimer?.Stop();
        _heartbeatTimer?.Stop();
        _presenceTimer?.Stop();
        _presenceTimer = null;
        _relay?.Dispose();
        _relay = null;
        _messenger = null;
        _mediaStore = null;
        _previewCache.Clear();
        _avatarCache.Clear();
        lock (_vault ?? new object()) _vault?.Lock();
        _vault = null;
        _store = null;
    }

    /// <summary>Show download steps from the worker thread on the status bar.</summary>
    private void OnReceiveProgress(Messenger messenger, ReceiveProgress progress)
    {
        _ = Dispatcher.InvokeAsync(() => ShowReceiveProgress(messenger, progress));
    }

    private void ShowReceiveProgress(Messenger messenger, ReceiveProgress progress)
    {
        if (_closing || _store is null || !ReferenceEquals(_messenger, messenger) ||
            MainPanel.Visibility != Visibility.Visible) return;
        if (progress.Phase == ReceivePhase.Fetching)
        {
            _currentFileProgress = "";
            if (_loginDownloadActive)
            {
                StatusText.Text = "Downloading messages and files…";
                _showingDownloadStatus = true;
            }
            return;
        }
        if (progress.FileChunk > 0)
        {
            var kind = KindLower(progress.FileKind);
            _currentFileProgress = progress.FileFinished
                ? $"Downloaded {kind}: {progress.FileName}."
                : $"Downloading {kind}: {progress.FileName} ({progress.FileChunk}/{progress.FileChunksTotal})";
            StatusText.Text = _currentFileProgress;
            _showingDownloadStatus = true;
        }
        else if (_loginDownloadActive && progress.BatchCount > 0)
        {
            StatusText.Text = $"Downloading messages and files… {progress.Processed}/{progress.BatchCount}";
            _showingDownloadStatus = true;
        }
    }

    private static string MessageCountText(int count) => count == 1 ? "1 message" : $"{count} messages";
    private static string FileCountText(int count) => count == 1 ? "1 file" : $"{count} files";

    private static string DownloadedCountText(int messages, int files) =>
        MessageCountText(messages) + (files > 0 ? " including " + FileCountText(files) : "");

    private static string LoginDownloadSummary(int messages, int files) =>
        messages == 0 && files == 0
            ? "Connected. No new messages or files. You can send and receive messages."
            : "Connected. Downloaded " + DownloadedCountText(messages, files) + ". You can send and receive messages.";

    private static string FileWaitText(string current) =>
        current.StartsWith("Downloading ", StringComparison.Ordinal)
            ? current + "… waiting for more parts."
            : "Downloading files… waiting for more parts.";

    private string BatchDownloadStatus()
    {
        if (_loginDownloadActive && (_loginDownloadMessages > 0 || _loginDownloadFiles > 0))
            return "Downloading messages and files… " + DownloadedCountText(_loginDownloadMessages, _loginDownloadFiles) + " so far.";
        if (_currentFileProgress.Length > 0) return _currentFileProgress;
        return "Downloading messages and files…";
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
                if (!_mailboxReady)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await messenger.EnsureMailboxAsync(timeout.Token);
                    _mailboxReady = true;
                }
                got = await messenger.ReceiveAsync(progress: p => OnReceiveProgress(messenger, p));
            }
            catch (Exception ex)
            {
                _mailboxReady = false;
                got = new ReceiveResult();
                error = ex.Message;
            }
            // Try pending contact requests even when receiving failed.
            var sentRequests = await messenger.SendPendingContactRequestsAsync();
            var sentProfiles = await messenger.SendPendingProfilesAsync();
            await messenger.SendMissingProfileRequestsAsync();
            var sentGroupInvites = await messenger.SendPendingGroupInvitesAsync();
            var sentGroupLeaves = await messenger.SendPendingGroupLeavesAsync();
            var sentContactRemoves = await messenger.SendPendingContactRemovesAsync();
            await Dispatcher.InvokeAsync(() =>
            {
                if (_store is null || !ReferenceEquals(_messenger, messenger)) return;
                if (error is not null)
                {
                    ResetDownloadTracking();
                    _messageSound.Reset();
                    if (_receiveTimer is not null) _receiveTimer.Interval = NormalReceiveInterval;
                    SetServerReady(false);
                    if (MainPanel.Visibility == Visibility.Visible)
                        StatusText.Text = "Cannot reach the server: " + error;
                    return;
                }
                var wasServerReady = _serverReady;
                SetServerReady(true);
                if (!wasServerReady)
                {
                    StatusText.Text = "Connected. You can send and receive messages.";
                    _showingDownloadStatus = false;
                }
                var addedNames = new List<string>();
                ContactItem? firstAdded = null;
                foreach (var contact in got.AddedContacts)
                {
                    if (_contacts.Any(i => i.Contact.UserId == contact.UserId)) continue;
                    var item = new ContactItem { Contact = contact };
                    item.SetUnread(contact.HasUnread);
                    ApplyContactAvatar(item);
                    _contacts.Add(item);
                    addedNames.Add(contact.Name);
                    firstAdded ??= item;
                }
                var removedContactNames = got.RemovedContacts.Count == 0
                    ? new List<string>()
                    : RemoveContactsFromUi(got.RemovedContacts);
                foreach (var mediaId in got.RemovedMediaIds) _previewCache.Remove(mediaId);
                if (got.RemovedMediaIds.Count > 0) _avatarCache.Clear();
                var addedInviteNames = new List<string>();
                foreach (var invite in got.AddedGroupInvites)
                {
                    if (_invites.Any(i => string.Equals(i.Invite.GroupId, invite.GroupId, StringComparison.OrdinalIgnoreCase))) continue;
                    _invites.Add(new InviteItem { Invite = invite });
                    addedInviteNames.Add(invite.GroupName);
                }
                foreach (var invite in got.ChangedGroupInvites)
                {
                    var item = _invites.FirstOrDefault(i => string.Equals(i.Invite.GroupId, invite.GroupId, StringComparison.OrdinalIgnoreCase));
                    if (item is null)
                    {
                        _invites.Add(new InviteItem { Invite = invite });
                        addedInviteNames.Add(invite.GroupName);
                    }
                    else item.Refresh();
                }
                var removedInvites = 0;
                foreach (var groupId in got.RemovedInviteGroupIds)
                {
                    var item = _invites.FirstOrDefault(i => string.Equals(i.Invite.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
                    if (item is null) continue;
                    _invites.Remove(item);
                    removedInvites++;
                }
                foreach (var group in got.ChangedGroups)
                {
                    var item = _groups.FirstOrDefault(i => i.Group == group ||
                        string.Equals(i.Group.Id, group.Id, StringComparison.OrdinalIgnoreCase));
                    item?.Refresh();
                }
                UpdateGroupsHeader();
                RefreshGroupHeader();
                RefreshContactAvatars();
                if (_selected is null && _selectedGroup is null)
                {
                    if (firstAdded is not null) ContactsList.SelectedItem = firstAdded;
                }
                UpdateEmptyHint();
                var readNow = IsActive && WindowState != WindowState.Minimized;
                var unreadChanged = false;
                foreach (var (contact, _) in got.Messages)
                {
                    var isOpen = _selected is not null &&
                        string.Equals(_selected.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase);
                    if (readNow && isOpen && contact.HasUnread)
                    {
                        contact.HasUnread = false;
                        unreadChanged = true;
                    }
                    var item = _contacts.FirstOrDefault(i =>
                        string.Equals(i.Contact.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase));
                    item?.SetUnread(contact.HasUnread);
                }
                foreach (var (group, _) in got.GroupMessages)
                {
                    var isOpen = _selectedGroup is not null &&
                        string.Equals(_selectedGroup.Id, group.Id, StringComparison.OrdinalIgnoreCase);
                    if (readNow && isOpen && group.HasUnread)
                    {
                        group.HasUnread = false;
                        unreadChanged = true;
                    }
                    var item = _groups.FirstOrDefault(i =>
                        string.Equals(i.Group.Id, group.Id, StringComparison.OrdinalIgnoreCase));
                    item?.SetUnread(group.HasUnread);
                }
                if (unreadChanged)
                {
                    try { SaveStore(); }
                    catch { /* The dot can show again next login. */ }
                }
                var newMessages = got.Messages.Count + got.GroupMessages.Count;
                if (newMessages > 0) RefreshMessages();
                _messageSound.OnReceiveBatch(newMessages, got.BatchFull, _settings.PlaySoundOnNewMessage);
                if (_receiveTimer is not null)
                    _receiveTimer.Interval = got.BatchFull ? DownloadReceiveInterval : NormalReceiveInterval;
                string? eventNotice = null;
                if (newMessages > 0) eventNotice = "New message received.";
                else if (addedInviteNames.Count == 1) eventNotice = $"New group invite: {addedInviteNames[0]}. Choose Accept or Decline.";
                else if (addedInviteNames.Count > 1) eventNotice = "New group invites. Choose Accept or Decline.";
                else if (removedInvites > 0) eventNotice = removedInvites == 1 ? "A group invite was canceled." : "Group invites were canceled.";
                else if (addedNames.Count == 1) eventNotice = $"New contact added: {addedNames[0]}.";
                else if (addedNames.Count > 1) eventNotice = "New contacts added.";
                else if (removedContactNames.Count == 1) eventNotice = $"{removedContactNames[0]} removed you from their contacts.";
                else if (removedContactNames.Count > 1) eventNotice = "Some contacts removed you from their contacts.";
                else if (sentRequests > 0) eventNotice = sentRequests == 1 ? "Your invite was sent to a new contact." : "Your invite was sent to new contacts.";
                else if (sentProfiles > 0) eventNotice = "Your profile was sent to your contacts.";
                else if (sentGroupInvites > 0) eventNotice = sentGroupInvites == 1 ? "A group invite was sent." : "Group invites were sent.";
                else if (sentGroupLeaves > 0) eventNotice = sentGroupLeaves == 1 ? "Group leave notice sent." : "Group leave notices sent.";
                else if (sentContactRemoves > 0) eventNotice = sentContactRemoves == 1 ? "Contact removal notice sent." : "Contact removal notices sent.";

                if (_loginDownloadActive)
                {
                    _loginDownloadMessages += newMessages;
                    _loginDownloadFiles += got.FilesCompleted;
                    if (got.BatchFull)
                    {
                        StatusText.Text = BatchDownloadStatus();
                        _showingDownloadStatus = true;
                    }
                    else
                    {
                        var messages = _loginDownloadMessages;
                        var files = _loginDownloadFiles;
                        _loginDownloadActive = false;
                        _loginDownloadMessages = 0;
                        _loginDownloadFiles = 0;
                        if (got.PendingFiles > 0)
                        {
                            StatusText.Text = (messages > 0 || files > 0
                                ? "Connected. Downloaded " + DownloadedCountText(messages, files) + ". "
                                : "Connected. ") + FileWaitText(_currentFileProgress);
                            _showingDownloadStatus = true;
                        }
                        else
                        {
                            _showingDownloadStatus = false;
                            StatusText.Text = messages == 0 && files == 0 && eventNotice is not null
                                ? eventNotice
                                : LoginDownloadSummary(messages, files);
                        }
                    }
                }
                else if (got.BatchFull)
                {
                    StatusText.Text = BatchDownloadStatus();
                    _showingDownloadStatus = true;
                }
                else if (got.PendingFiles > 0)
                {
                    StatusText.Text = (newMessages > 0 ? "New message received. " : "Connected. ") +
                                      FileWaitText(_currentFileProgress);
                    _showingDownloadStatus = true;
                }
                else if (eventNotice is not null)
                {
                    StatusText.Text = eventNotice;
                    _showingDownloadStatus = false;
                }
                else if (_showingDownloadStatus)
                {
                    StatusText.Text = "Connected. You can send and receive messages.";
                    _showingDownloadStatus = false;
                }
                if (firstAdded is not null) _ = RefreshPresenceAsync();
            });
        }
        finally
        {
            _netLock.Release();
        }
    }

    private async Task RefreshPresenceAsync()
    {
        // Status endpoint is public in API v1. It shows the mailbox heartbeat
        // and the time of the last heartbeat. Check contacts in parallel with a
        // short timeout so one slow contact cannot block the list. When the
        // status is unknown, the green light is cleared.
        if (!await _presenceLock.WaitAsync(0)) return;
        try
        {
            var items = _contacts.ToList();
            if (items.Count == 0) return;
            var tasks = new List<Task<(ContactItem Item, ContactPresence? Presence)>>();
            foreach (var item in items)
            {
                var messenger = _messenger;
                if (messenger is null) break;
                tasks.Add(GetPresenceWithTimeoutAsync(messenger, item));
            }
            if (tasks.Count == 0) return;
            var results = await Task.WhenAll(tasks);
            foreach (var (item, presence) in results)
            {
                if (_store is null || !_contacts.Contains(item)) continue;
                if (presence is null)
                    item.SetPresence(false, "Last seen: unknown");
                else if (presence.Online)
                    item.SetPresence(true, "Online");
                else
                    item.SetPresence(false, presence.LastSeen is long ts
                        ? "Last seen " + FormatLastSeen(ts)
                        : "Last seen: unknown");
            }
        }
        finally
        {
            _presenceLock.Release();
        }
    }

    private static async Task<(ContactItem Item, ContactPresence? Presence)> GetPresenceWithTimeoutAsync(
        Messenger messenger, ContactItem item)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var presence = await messenger.GetPresenceAsync(item.Contact, cts.Token);
        return (item, presence);
    }

    private void ClearPresence()
    {
        foreach (var item in _contacts) item.SetPresence(false, "Last seen: unknown");
    }

    private static string FormatLastSeen(long unixSeconds)
    {
        var t = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
        var now = DateTimeOffset.Now;
        var diff = now - t;
        if (diff < TimeSpan.Zero) diff = TimeSpan.Zero;
        if (diff.TotalMinutes < 1) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} min ago";
        if (t.Date == now.Date) return "today " + t.ToString("HH:mm");
        if (t.Date == now.Date.AddDays(-1)) return "yesterday " + t.ToString("HH:mm");
        return t.ToString("dd-MM-yyyy HH:mm");
    }

    private ImageSource? LoadAvatarImage(string? mediaId, int maxWidth)
    {
        if (_mediaStore is null || string.IsNullOrWhiteSpace(mediaId) || !MediaStore.IsValidMediaId(mediaId)) return null;
        var key = mediaId.ToLowerInvariant() + ":" + maxWidth;
        if (_avatarCache.TryGetValue(key, out var cached)) return cached;
        ImageSource? result = null;
        try
        {
            result = ImageCodec.Decode(_mediaStore.Read(mediaId), maxWidth);
        }
        catch
        {
            result = null;
        }
        // Do not cache a failed read. The next refresh can try again.
        if (result is not null) _avatarCache[key] = result;
        return result;
    }

    private void ApplyContactAvatar(ContactItem item) =>
        item.SetAvatar(LoadAvatarImage(item.Contact.AvatarId, 96));

    private void RefreshContactAvatars()
    {
        foreach (var item in _contacts) ApplyContactAvatar(item);
    }

    private byte[]? LoadOwnAvatarBytes()
    {
        if (_store?.Account is null || _mediaStore is null) return null;
        var id = _store.Account.AvatarId ?? "";
        if (!MediaStore.IsValidMediaId(id)) return null;
        try
        {
            return _mediaStore.Read(id);
        }
        catch
        {
            return null;
        }
    }

    private void UpdateHeaderAvatar()
    {
        var image = LoadAvatarImage(_store?.Account?.AvatarId, 96);
        HeaderAvatarBrush.ImageSource = image;
        HeaderAvatarImage.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        HeaderAvatarPlaceholder.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
        HeaderAvatarInitial.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
        HeaderAvatarInitial.Text = AvatarImage.InitialOf(_store?.Account?.Name);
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

    private List<ChatMessage>? CurrentMessages => _selectedGroup?.Messages ?? _selected?.Messages;

    private void UpdateGroupsHeader()
    {
        var invitesVisible = _invites.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        InvitesHeader.Visibility = invitesVisible;
        InvitesScroll.Visibility = invitesVisible;
        var groupsVisible = _groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        GroupsHeader.Visibility = groupsVisible;
        GroupsList.Visibility = groupsVisible;
    }

    private void RefreshGroupHeader()
    {
        var group = _selectedGroup;
        if (group is null)
        {
            GroupHeader.Visibility = Visibility.Collapsed;
            GroupHeaderName.Text = "";
            GroupHeaderMembers.Text = "";
        }
        else
        {
            GroupHeader.Visibility = Visibility.Visible;
            GroupHeaderName.Text = group.Name;
            var selfId = _store?.Account?.UserId ?? "";
            var names = group.Members.Select(m =>
                string.Equals(m.UserId, selfId, StringComparison.OrdinalIgnoreCase)
                    ? Group.DisplayName(m) + " (you)"
                    : Group.DisplayName(m));
            GroupHeaderMembers.Text = $"Members ({group.Members.Count}): " + string.Join(", ", names);
        }
        var contact = group is null ? _selected : null;
        ContactHeader.Visibility = contact is null ? Visibility.Collapsed : Visibility.Visible;
        ContactHeaderName.Text = contact?.Name ?? "";
    }

    private void SelectGroup(GroupItem item)
    {
        _syncingSelection = true;
        try
        {
            ContactsList.SelectedItem = null;
            GroupsList.SelectedItem = item;
            _selected = null;
            _selectedGroup = item.Group;
        }
        finally
        {
            _syncingSelection = false;
        }
        _ = MarkConversationReadAsync(null, item.Group);
        RefreshMessages();
        UpdateComposerState();
        UpdateEmptyHint();
    }

    private async Task MarkConversationReadAsync(Contact? contact, Group? group)
    {
        if (contact is null && group is null) return;
        var store = _store;
        if (store is null) return;
        if (contact is not null)
        {
            var item = _contacts.FirstOrDefault(i =>
                string.Equals(i.Contact.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase));
            item?.SetUnread(false);
        }
        if (group is not null)
        {
            var item = _groups.FirstOrDefault(i =>
                string.Equals(i.Group.Id, group.Id, StringComparison.OrdinalIgnoreCase));
            item?.SetUnread(false);
        }
        await _netLock.WaitAsync();
        try
        {
            // The user can lock and open another account while this save waits.
            if (!ReferenceEquals(_store, store)) return;
            var changed = false;
            if (contact is not null)
            {
                var stored = store.Contacts.FirstOrDefault(c => ReferenceEquals(c, contact) ||
                    string.Equals(c.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase));
                if (stored is not null && stored.HasUnread)
                {
                    stored.HasUnread = false;
                    changed = true;
                }
            }
            if (group is not null)
            {
                var stored = store.Groups.FirstOrDefault(g => ReferenceEquals(g, group) ||
                    string.Equals(g.Id, group.Id, StringComparison.OrdinalIgnoreCase));
                if (stored is not null && stored.HasUnread)
                {
                    stored.HasUnread = false;
                    changed = true;
                }
            }
            if (changed)
            {
                try { SaveStore(); }
                catch { /* The dot can show again next login. */ }
            }
            // Receiving can set the dot again while this save waits for the lock.
            if (contact is not null)
            {
                var item = _contacts.FirstOrDefault(i =>
                    string.Equals(i.Contact.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase));
                item?.SetUnread(false);
            }
            if (group is not null)
            {
                var item = _groups.FirstOrDefault(i =>
                    string.Equals(i.Group.Id, group.Id, StringComparison.OrdinalIgnoreCase));
                item?.SetUnread(false);
            }
        }
        finally
        {
            _netLock.Release();
        }
    }

    private async Task MarkSelectedConversationReadAsync()
    {
        if (_store is null || !IsActive || WindowState == WindowState.Minimized) return;
        await MarkConversationReadAsync(_selected, _selectedGroup);
    }

    private void ContactsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        ContactItem? readItem = null;
        _syncingSelection = true;
        try
        {
            if (ContactsList.SelectedItem is ContactItem item)
            {
                _selected = item.Contact;
                _selectedGroup = null;
                GroupsList.SelectedItem = null;
                readItem = item;
            }
            else if (GroupsList.SelectedItem is null)
            {
                _selected = null;
                _selectedGroup = null;
            }
        }
        finally
        {
            _syncingSelection = false;
        }
        RefreshMessages();
        UpdateComposerState();
        UpdateEmptyHint();
        if (readItem is not null) _ = MarkConversationReadAsync(readItem.Contact, null);
    }

    private void GroupsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        GroupItem? readItem = null;
        _syncingSelection = true;
        try
        {
            if (GroupsList.SelectedItem is GroupItem item)
            {
                _selectedGroup = item.Group;
                _selected = null;
                ContactsList.SelectedItem = null;
                readItem = item;
            }
            else if (ContactsList.SelectedItem is null)
            {
                _selected = null;
                _selectedGroup = null;
            }
        }
        finally
        {
            _syncingSelection = false;
        }
        RefreshMessages();
        UpdateComposerState();
        UpdateEmptyHint();
        if (readItem is not null) _ = MarkConversationReadAsync(null, readItem.Group);
    }

    private void UpdateComposerState()
    {
        var can = _selected is not null || _selectedGroup is not null;
        InputBox.IsEnabled = can;
        var canSend = can && _torState == TorState.Connected && _serverReady && _messenger is not null;
        SendButton.IsEnabled = canSend;
        MediaButton.IsEnabled = canSend && !_mediaBatchActive;
        RemoveContactButton.IsEnabled = _selected is not null && !_mediaBatchActive && _mediaStore is not null;
    }

    private void UpdateEmptyHint()
    {
        if (_selected is null && _selectedGroup is null)
        {
            if (_contacts.Count == 0 && _groups.Count == 0)
            {
                EmptyHint.Text = _invites.Count > 0
                    ? "No conversation selected.\nChoose Accept or Decline for the group invite in the sidebar."
                    : "No contacts or groups yet.\nClick Add contact to add a friend, or New group to make a group.";
            }
            else
            {
                EmptyHint.Text = "No conversation selected.";
            }
            EmptyHint.Visibility = Visibility.Visible;
        }
        else if ((CurrentMessages?.Count ?? 0) == 0)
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
        RefreshGroupHeader();
        var group = _selectedGroup;
        var messages = CurrentMessages;
        if (messages is not null)
        {
            foreach (var m in messages)
            {
                var time = DateTimeOffset.FromUnixTimeSeconds(m.Timestamp).ToLocalTime().ToString("dd-MM HH:mm");
                var showSender = group is not null && !m.FromMe;
                var senderName = showSender
                    ? (string.IsNullOrWhiteSpace(m.SenderName) ? group!.MemberName(m.FromUserId) : m.SenderName)
                    : "";
                var senderVisibility = showSender ? Visibility.Visible : Visibility.Collapsed;
                if (m.IsMedia)
                {
                    var kindText = MediaTypes.DisplayName(m.Kind);
                    ImageSource? preview = null;
                    var imageVisibility = Visibility.Collapsed;
                    if (m.Kind == MediaTypes.ImageKind)
                    {
                        preview = LoadPreview(m.MediaId);
                        if (preview is not null) imageVisibility = Visibility.Visible;
                    }
                    _messages.Add(new MessageItem
                    {
                        SenderName = senderName,
                        SenderVisibility = senderVisibility,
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
                        OpenLabel = m.Kind == MediaTypes.VideoKind ? "Open video" : "Open image",
                        OpenVisibility = m.Kind == MediaTypes.FileKind ? Visibility.Collapsed : Visibility.Visible,
                        MediaId = m.MediaId,
                    });
                }
                else
                {
                    _messages.Add(new MessageItem
                    {
                        Text = m.Text,
                        SenderName = senderName,
                        SenderVisibility = senderVisibility,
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

    private static string KindLower(string? kind) => MediaTypes.DisplayName(kind).ToLowerInvariant();

    private void MediaOpen_Click(object sender, RoutedEventArgs e)
    {
        var messages = CurrentMessages;
        if (messages is null || _mediaStore is null) return;
        if ((sender as FrameworkElement)?.Tag is not string mediaId) return;
        var msg = messages.FirstOrDefault(m => m.IsMedia && m.MediaId == mediaId);
        if (msg is null) return;
        var win = new MediaViewerWindow(_mediaStore, msg) { Owner = this };
        win.ShowDialog();
    }

    private async void MediaSave_Click(object sender, RoutedEventArgs e)
    {
        var messages = CurrentMessages;
        if (_mediaStore is null || messages is null) return;
        if ((sender as FrameworkElement)?.Tag is not string mediaId) return;
        var msg = messages.FirstOrDefault(m => m.IsMedia && m.MediaId == mediaId);
        if (msg is null) return;
        await SaveMediaAsync(msg);
    }

    private async Task SaveMediaAsync(ChatMessage msg)
    {
        var media = _mediaStore;
        if (media is null) return;
        var kindText = KindLower(msg.Kind);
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
            var mediaId = msg.MediaId;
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
        var messages = CurrentMessages;
        if (_mediaStore is null || _store is null || messages is null) return;
        if ((sender as FrameworkElement)?.Tag is not string mediaId) return;
        var msg = messages.FirstOrDefault(m => m.IsMedia && m.MediaId == mediaId);
        if (msg is null) return;
        var kindText = KindLower(msg.Kind);
        var answer = MessageBox.Show(
            $"Delete this {kindText} from Kestrel?\nThe message and the sealed file are removed from your user folder.",
            "Kestrel", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        await _netLock.WaitAsync();
        try
        {
            if (_store is null || _mediaStore is null) return;
            // Receiving can add messages while the question is open. Check again.
            if (!messages.Contains(msg)) return;
            messages.Remove(msg);
            // Keep the sealed file if a message or profile picture still points to it.
            if (!_store.IsMediaUsed(mediaId)) _mediaStore.Delete(mediaId);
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
        if (e.Key == Key.Enter && SendButton.IsEnabled) SendButton_Click(sender, e);
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        if (!SendButton.IsEnabled || !_serverReady || _torState != TorState.Connected ||
            (_selected is null && _selectedGroup is null) || _messenger is null) return;
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        if (text.Length > 8000)
        {
            StatusText.Text = "The message is too long.";
            return;
        }
        var contact = _selected;
        var group = _selectedGroup;
        var messenger = _messenger;
        // Clear the box now so the user can type and send the next message.
        // The lock is held only for one packet, so text goes out between media chunks.
        InputBox.Text = "";
        await _netLock.WaitAsync();
        try
        {
            if (group is not null)
            {
                var result = await messenger.SendGroupTextAsync(group, text);
                RefreshMessages();
                StatusText.Text = result.Sent == result.Total
                    ? "Message sent to the group."
                    : $"Message sent to {result.Sent} of {result.Total} members.";
            }
            else if (contact is not null)
            {
                await messenger.SendTextAsync(contact, text);
                RefreshMessages();
                StatusText.Text = "Message sent.";
            }
        }
        catch (Exception ex)
        {
            if (IsConnectionError(ex)) SetServerReady(false);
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
        if (!MediaButton.IsEnabled || !_serverReady || _torState != TorState.Connected ||
            (_selected is null && _selectedGroup is null) || _messenger is null || _mediaStore is null || _mediaBatchActive) return;
        var splitParts = MediaTypes.SplitPartPickerPatterns;
        var dlg = new OpenFileDialog
        {
            Title = "Send one or more images, videos, ZIP or RAR files, including split parts",
            Filter = "Images, videos and files|*.jpg;*.jpeg;*.png;*.gif;*.bmp;*.webp;*.tif;*.tiff;*.mp4;*.m4v;*.mov;*.wmv;*.webm;*.mkv;*.avi;*.zip;*.rar;" + splitParts + "|" +
                     "Images|*.jpg;*.jpeg;*.png;*.gif;*.bmp;*.webp;*.tif;*.tiff|" +
                     "Videos|*.mp4;*.m4v;*.mov;*.wmv;*.webm;*.mkv;*.avi|" +
                     "ZIP and RAR files, including split parts|*.zip;*.rar;" + splitParts,
            CheckFileExists = true,
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        if (!MediaSelection.TryCheck(dlg.FileNames, out var selectedFiles, out var selectionError))
        {
            StatusText.Text = "No files were sent. " + selectionError;
            return;
        }
        if (!_serverReady || _torState != TorState.Connected || _messenger is null)
        {
            StatusText.Text = "Not connected. Kestrel will try again.";
            return;
        }
        var contact = _selected;
        var group = _selectedGroup;
        var messenger = _messenger;
        _mediaBatchActive = true;
        UpdateComposerState();
        MediaBatchResult result;
        try
        {
            result = await messenger.SendMediaFilesAsync(
                contact, group, selectedFiles,
                runLocked: async action =>
                {
                    await _netLock.WaitAsync();
                    try
                    {
                        if (_store is null || !ReferenceEquals(_messenger, messenger)) return;
                        await action();
                    }
                    finally
                    {
                        _netLock.Release();
                    }
                },
                canContinue: () => _store is not null && ReferenceEquals(_messenger, messenger),
                progress: MediaBatchProgressShown,
                transferStarted: mediaId => { lock (_activeMediaIds) _activeMediaIds.Add(mediaId); },
                transferFinished: mediaId => { lock (_activeMediaIds) _activeMediaIds.Remove(mediaId); });
        }
        finally
        {
            _mediaBatchActive = false;
            UpdateComposerState();
        }
        if (result.Stopped) return;
        if (result.FailedIndex >= 0)
        {
            SetServerReady(false);
            StatusText.Text = MediaBatchFailureText(result, selectedFiles);
            return;
        }
        StatusText.Text = MediaBatchDoneText(result, group is not null, selectedFiles[0].Kind);
    }

    private void MediaBatchProgressShown(MediaBatchProgress progress)
    {
        if (progress.Stage == MediaBatchStage.FileSent)
        {
            if (!_closing) RefreshMessages();
            return;
        }
        if (MainPanel.Visibility != Visibility.Visible) return;
        var text = MediaBatchStatusText(progress);
        if (text.Length > 0) StatusText.Text = text;
    }

    private static string MediaBatchStatusText(MediaBatchProgress progress)
    {
        var kindText = MediaTypes.DisplayName(progress.Kind);
        if (progress.FileCount > 1)
        {
            var current = $"file {progress.FileIndex + 1} of {progress.FileCount}: {progress.FileName}";
            return progress.Stage switch
            {
                MediaBatchStage.Preparing => $"Preparing {current}…",
                MediaBatchStage.Waiting => (progress.IsGroup
                    ? "Waiting for group members… "
                    : "Waiting for the other person… ") + current + $" {progress.Chunk}/{progress.Chunks}",
                MediaBatchStage.Sending => $"Sending {current}… {progress.Chunk}/{progress.Chunks}",
                _ => "",
            };
        }
        return progress.Stage switch
        {
            MediaBatchStage.Waiting => (progress.IsGroup
                ? "Waiting for group members… "
                : "Waiting for the other person… ") + $"{progress.Chunk}/{progress.Chunks}",
            MediaBatchStage.Sending => $"Sending {kindText.ToLowerInvariant()}… {progress.Chunk}/{progress.Chunks}",
            _ => "",
        };
    }

    private static string MediaBatchFailureText(MediaBatchResult result, IReadOnlyList<SelectedMediaFile> files)
    {
        var kindText = MediaTypes.DisplayName(files[result.FailedIndex].Kind);
        if (result.TotalFiles == 1)
            return kindText + " not sent: " + result.Error;
        if (result.SentFiles == 0)
            return $"No files were sent. {result.FailedFileName} could not be sent: {result.Error}";
        return $"Sent {result.SentFiles} of {result.TotalFiles} files. {result.FailedFileName} could not be sent: {result.Error}";
    }

    private static string MediaBatchDoneText(MediaBatchResult result, bool isGroup, string singleKind)
    {
        if (result.TotalFiles == 1)
        {
            var kindText = MediaTypes.DisplayName(singleKind);
            if (!isGroup) return kindText + " sent.";
            return result.GroupIncomplete
                ? $"{kindText} sent to {result.WorstGroupSentMembers} of {result.GroupMembersTotal} members."
                : kindText + " sent to the group.";
        }
        if (!isGroup) return $"{result.TotalFiles} files sent.";
        return result.GroupIncomplete
            ? $"{result.TotalFiles} files sent to the group. At least one file reached only {result.WorstGroupSentMembers} of {result.GroupMembersTotal} members."
            : $"{result.TotalFiles} files sent to the group.";
    }

    // ---------- Buttons ----------

    private void GalleryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store?.Account is null || _mediaStore is null || _vault is null) return;
        var win = new GalleryWindow(_mediaStore, LoadGalleryEntriesAsync, DeleteGalleryMediaAsync) { Owner = this };
        win.ShowDialog();
    }

    private async Task<IReadOnlyList<GalleryEntry>> LoadGalleryEntriesAsync()
    {
        await _netLock.WaitAsync();
        try
        {
            if (_store?.Account is null || _mediaStore is null) return Array.Empty<GalleryEntry>();
            return GalleryBuilder.Build(_store, _mediaStore.ListFiles(), IsMediaSending);
        }
        finally
        {
            _netLock.Release();
        }
    }

    private bool IsMediaSending(string mediaId)
    {
        lock (_activeMediaIds) return _activeMediaIds.Contains(mediaId);
    }

    /// <summary>Delete one media file from the Gallery. Chat messages and profile picture links that use it are removed too.</summary>
    private async Task<MediaReferenceRemoval> DeleteGalleryMediaAsync(string mediaId)
    {
        if (!MediaStore.IsValidMediaId(mediaId)) throw new ArgumentException("Bad media ID.");
        await _netLock.WaitAsync();
        try
        {
            if (_store?.Account is null || _mediaStore is null || _vault is null)
                throw new InvalidOperationException("The account is locked.");
            if (IsMediaSending(mediaId))
                throw new InvalidOperationException("This file is still being sent. Wait until the send finishes.");
            // Save the chat and profile changes first. If the save fails, the sealed
            // file stays and no chat message points to a missing file.
            var removed = _store.RemoveMediaReferences(mediaId);
            if (removed.Changed) SaveStore();
            _previewCache.Remove(mediaId);
            _avatarCache.Clear();
            RefreshMessages();
            RefreshContactAvatars();
            UpdateHeaderAvatar();
            _mediaStore.Delete(mediaId);
            StatusText.Text = removed.Messages > 0
                ? "Media deleted from the Gallery and its chat messages were removed."
                : "Media deleted from the Gallery.";
            return removed;
        }
        finally
        {
            _netLock.Release();
        }
    }

    private async void ProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store?.Account is null || _vault is null || _mediaStore is null) return;
        var current = LoadOwnAvatarBytes();
        var win = new ProfileWindow(_store.Account.Name, current) { Owner = this };
        if (win.ShowDialog() != true) return;
        var selected = win.ResultAvatar;
        if (selected is null && current is null) return;
        if (selected is not null && current is not null && selected.AsSpan().SequenceEqual(current)) return;

        await _netLock.WaitAsync();
        try
        {
            if (_store?.Account is null || _vault is null || _mediaStore is null) return;
            try
            {
                if (selected is null) _store.RemoveOwnAvatar(_mediaStore);
                else _store.SetOwnAvatar(_mediaStore, selected);
            }
            catch (Exception ex)
            {
                MessageBox.Show("The profile picture was not saved: " + ex.Message, "Kestrel",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SaveStore();
            _avatarCache.Clear();
            UpdateHeaderAvatar();
            var count = _store.Contacts.Count(c => !c.GroupOnly);
            var messenger = _messenger;
            if (messenger is null)
            {
                StatusText.Text = count > 0 ? "Profile saved. Kestrel will send it when it connects." : "Profile saved.";
                return;
            }
            try
            {
                var sent = await messenger.SendPendingProfilesAsync();
                if (sent > 0)
                    StatusText.Text = sent == 1 ? "Profile saved and sent to 1 contact." : $"Profile saved and sent to {sent} contacts.";
                else
                    StatusText.Text = count > 0 ? "Profile saved. Kestrel will send it to your contacts later." : "Profile saved.";
            }
            catch
            {
                if (MainPanel.Visibility == Visibility.Visible)
                    StatusText.Text = "Profile saved. Kestrel will send it to your contacts later.";
            }
        }
        finally
        {
            _netLock.Release();
        }
    }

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
            // Adding a contact cancels a removal notice that was not sent yet.
            _store.PendingContactRemoves.RemoveAll(x =>
                string.Equals(x.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase));
            // A contact request may have added this contact while the dialog was open.
            var existing = _store.Contacts.FirstOrDefault(c => c.UserId == contact.UserId);
            if (existing is not null && !existing.GroupOnly)
            {
                alreadyAdded = true;
            }
            else if (existing is not null)
            {
                // This person was a hidden group member. Keep the chat session
                // and show the contact in the list.
                existing.Name = contact.Name;
                existing.MailboxId = contact.MailboxId;
                existing.SignedPreKey = contact.SignedPreKey;
                existing.SignedPreKeySig = contact.SignedPreKeySig;
                existing.SignedPreKeyId = contact.SignedPreKeyId;
                existing.OneTimePreKey = contact.OneTimePreKey;
                existing.OneTimePreKeyId = contact.OneTimePreKeyId;
                existing.GroupOnly = false;
                existing.ProfilePending = true;
                existing.ContactRequestPending = true;
                contact = existing;
                SaveStore();
            }
            else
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
        item.SetUnread(contact.HasUnread);
        ApplyContactAvatar(item);
        _contacts.Add(item);
        ContactsList.SelectedItem = item;
        _ = RefreshPresenceAsync();
        StatusText.Text = $"Contact added. Sending your invite to {contact.Name}…";
        await SendContactRequestAsync(contact);
    }

    private async void InviteAccept_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null || _vault is null) return;
        if ((sender as FrameworkElement)?.Tag is not InviteItem item) return;
        var invite = item.Invite;
        Group? group = null;
        await _netLock.WaitAsync();
        try
        {
            if (_store is null) return;
            group = Group.AcceptInvite(_store, invite.GroupId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (group is null) return;
            SaveStore();
        }
        finally
        {
            _netLock.Release();
        }
        _invites.Remove(item);
        var groupItem = new GroupItem { Group = group };
        groupItem.SetUnread(group.HasUnread);
        _groups.Add(groupItem);
        UpdateGroupsHeader();
        SelectGroup(groupItem);
        StatusText.Text = $"You joined {group.Name}.";
    }

    private async void InviteDecline_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null || _vault is null) return;
        if ((sender as FrameworkElement)?.Tag is not InviteItem item) return;
        var invite = item.Invite;
        var answer = MessageBox.Show(
            $"Decline the invite to {invite.GroupName}?\nYou will not join this group. Kestrel will ignore new invites for this group.",
            "Kestrel", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        await _netLock.WaitAsync();
        try
        {
            if (_store is null) return;
            var notice = Group.DeclineInvite(_store, invite.GroupId);
            if (notice is not null) SaveStore();
            var messenger = _messenger;
            if (notice is not null && messenger is not null)
            {
                try { await messenger.SendPendingGroupLeavesAsync(); }
                catch { /* The notice stays in your folder and is sent later. */ }
            }
        }
        finally
        {
            _netLock.Release();
        }
        _invites.Remove(item);
        UpdateGroupsHeader();
        UpdateEmptyHint();
        StatusText.Text = "Group invite declined.";
    }

    private async void LeaveGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null || _vault is null || _mediaStore is null || _selectedGroup is null) return;
        var group = _selectedGroup;
        var answer = MessageBox.Show(
            $"Leave {group.Name}?\nThe group and its messages are removed from your user folder. The other members are told that you left.",
            "Kestrel", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        var left = false;
        await _netLock.WaitAsync();
        try
        {
            if (_store is null || _mediaStore is null) return;
            // Receiving can change the group while the question is open. Check again.
            if (!_store.Groups.Contains(group)) return;
            // Take the media list now, under the lock, so a new image cannot slip in.
            var mediaIds = group.Messages
                .Where(m => m.IsMedia && !string.IsNullOrWhiteSpace(m.MediaId))
                .Select(m => m.MediaId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var notice = Group.Leave(_store, group.Id);
            if (notice is null) return;
            SaveStore();
            foreach (var mediaId in mediaIds)
            {
                if (!_store.IsMediaUsed(mediaId))
                {
                    try { _mediaStore.Delete(mediaId); } catch { /* best effort */ }
                }
                _previewCache.Remove(mediaId);
            }
            _syncingSelection = true;
            try
            {
                var groupItem = _groups.FirstOrDefault(i => i.Group == group);
                if (groupItem is not null) _groups.Remove(groupItem);
                _selected = null;
                _selectedGroup = null;
                GroupsList.SelectedItem = null;
                ContactsList.SelectedItem = null;
                if (_contacts.Count > 0)
                {
                    ContactsList.SelectedIndex = 0;
                    _selected = _contacts[0].Contact;
                }
                else if (_groups.Count > 0)
                {
                    GroupsList.SelectedIndex = 0;
                    _selectedGroup = _groups[0].Group;
                }
            }
            finally
            {
                _syncingSelection = false;
            }
            _ = MarkSelectedConversationReadAsync();
            UpdateGroupsHeader();
            RefreshMessages();
            UpdateComposerState();
            UpdateEmptyHint();
            left = true;
            var messenger = _messenger;
            if (messenger is not null)
            {
                try { await messenger.SendPendingGroupLeavesAsync(); }
                catch { /* The notice stays in your folder and is sent later. */ }
            }
        }
        finally
        {
            _netLock.Release();
        }
        if (left) StatusText.Text = $"You left {group.Name}.";
    }

    private List<string> RemoveContactsFromUi(IReadOnlyList<Contact> contacts)
    {
        var names = new List<string>();
        var removedSelection = false;
        var removed = false;
        _syncingSelection = true;
        try
        {
            foreach (var contact in contacts)
            {
                var item = _contacts.FirstOrDefault(i => i.Contact == contact ||
                    string.Equals(i.Contact.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase));
                if (item is null) continue;
                if (_selected is not null &&
                    string.Equals(_selected.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase))
                    removedSelection = true;
                _contacts.Remove(item);
                names.Add(contact.Name);
                removed = true;
            }
            if (removedSelection)
            {
                _selected = null;
                _selectedGroup = null;
                ContactsList.SelectedItem = null;
                GroupsList.SelectedItem = null;
                if (_contacts.Count > 0)
                {
                    ContactsList.SelectedIndex = 0;
                    _selected = _contacts[0].Contact;
                }
                else if (_groups.Count > 0)
                {
                    GroupsList.SelectedIndex = 0;
                    _selectedGroup = _groups[0].Group;
                }
            }
        }
        finally
        {
            _syncingSelection = false;
        }
        if (removed)
        {
            UpdateGroupsHeader();
            if (removedSelection)
            {
                _ = MarkSelectedConversationReadAsync();
                RefreshMessages();
                UpdateComposerState();
                UpdateEmptyHint();
            }
        }
        return names;
    }

    private async void RemoveContactButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null || _vault is null || _mediaStore is null || _selected is null || _mediaBatchActive) return;
        var contact = _selected;
        var answer = MessageBox.Show(
            $"Remove {contact.Name} from your contacts?\nThe chat and its messages are removed from your user folder. {contact.Name} is told that you removed them. If you share a group, you stay in the group.",
            "Kestrel", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        var removed = false;
        var told = false;
        var pending = false;
        await _netLock.WaitAsync();
        try
        {
            if (_store is null || _mediaStore is null) return;
            if (_mediaBatchActive || contact.GroupOnly || !_store.Contacts.Contains(contact)) return;
            var mediaIds = contact.Messages
                .Where(m => m.IsMedia && !string.IsNullOrWhiteSpace(m.MediaId))
                .Select(m => m.MediaId)
                .ToList();
            if (!string.IsNullOrWhiteSpace(contact.AvatarId)) mediaIds.Add(contact.AvatarId);
            if (!_store.RemoveContact(contact)) return;
            SaveStore();
            removed = true;
            foreach (var mediaId in mediaIds.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!_store.IsMediaUsed(mediaId))
                {
                    try { _mediaStore.Delete(mediaId); } catch { /* best effort */ }
                }
                _previewCache.Remove(mediaId);
            }
            _avatarCache.Clear();
            RemoveContactsFromUi(new[] { contact });
            var messenger = _messenger;
            if (messenger is not null)
            {
                try
                {
                    await messenger.SendPendingContactRemovesAsync();
                    pending = _store.PendingContactRemoves.Any(x =>
                        string.Equals(x.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase));
                    told = !pending;
                }
                catch
                {
                    pending = _store.PendingContactRemoves.Any(x =>
                        string.Equals(x.UserId, contact.UserId, StringComparison.OrdinalIgnoreCase));
                }
            }
            else
            {
                pending = true;
            }
        }
        finally
        {
            _netLock.Release();
        }
        if (!removed) return;
        if (told) StatusText.Text = $"Contact removed. {contact.Name} was told.";
        else if (pending) StatusText.Text = $"Contact removed. Kestrel will tell {contact.Name} when it connects.";
        else StatusText.Text = "Contact removed.";
    }

    private async void NewGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null || _vault is null) return;
        var contacts = _store.Contacts
            .Where(c => !c.GroupOnly)
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (contacts.Count == 0)
        {
            MessageBox.Show("Add a contact first. Then you can make a group.", "Kestrel",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var win = new NewGroupWindow(contacts) { Owner = this };
        if (win.ShowDialog() != true) return;

        Group? group = null;
        await _netLock.WaitAsync();
        try
        {
            if (_store is null) return;
            try
            {
                group = Group.Create(_store, win.ResultName, win.ResultMembers, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            catch (ArgumentException ex)
            {
                MessageBox.Show(ex.Message, "Kestrel", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            SaveStore();
        }
        finally
        {
            _netLock.Release();
        }

        var item = new GroupItem { Group = group };
        item.SetUnread(group.HasUnread);
        _groups.Add(item);
        UpdateGroupsHeader();
        SelectGroup(item);

        var invited = group.Members.Count - 1;
        var messenger = _messenger;
        if (messenger is null)
        {
            StatusText.Text = "Group created. Kestrel will send the invites when it connects.";
            return;
        }
        StatusText.Text = "Group created. Sending invites…";
        await _netLock.WaitAsync();
        try
        {
            if (_store is null || _messenger is null) return;
            await messenger.SendPendingGroupInvitesAsync();
            if (MainPanel.Visibility != Visibility.Visible) return;
            var pending = group.PendingInvites.Count;
            if (pending == 0)
            {
                StatusText.Text = invited == 1
                    ? "Group created. Invite sent to 1 contact."
                    : $"Group created. Invites sent to {invited} contacts.";
            }
            else if (pending == invited)
            {
                StatusText.Text = "Group created. Kestrel will send the invites when it can.";
            }
            else
            {
                StatusText.Text = "Group created. Some invites were sent. Kestrel will send the others later.";
            }
        }
        catch
        {
            if (MainPanel.Visibility == Visibility.Visible)
                StatusText.Text = "Group created. Kestrel will send the invites when it can.";
        }
        finally
        {
            _netLock.Release();
        }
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
            await messenger.SendPendingProfilesAsync();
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
        var accepted = win.ShowDialog();
        if (win.DeleteAccountRequested)
        {
            await DeleteAccountAsync();
            return;
        }
        if (accepted != true) return;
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
        var startupError = "";
        if (win.StartupChanged)
        {
            try
            {
                StartupRegistration.SetEnabled(win.StartWithWindows, Environment.ProcessPath);
            }
            catch (Exception ex)
            {
                startupError = ex.Message;
            }
        }
        _settings = win.Result;
        StopTimersOnly();
        if (startupError.Length > 0)
        {
            MessageBox.Show("Settings saved, but the startup option was not saved: " + startupError,
                "Kestrel", MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusText.Text = "Settings saved. The startup option was not saved.";
        }
        else
        {
            StatusText.Text = "Settings saved. Connecting…";
        }
        await ResumeWithTorAsync();
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        await OpenSettingsAsync();
    }

    private async Task<string?> CheckPassphraseAsync(string passphrase)
    {
        var vault = _vault;
        if (vault is null) return "Account is locked.";
        try
        {
            var ok = await Task.Run(() => vault.CheckPassphrase(passphrase));
            return ok ? null : "Wrong passphrase.";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static string DeletionNoticeWarning(List<string> failedContacts, bool groupsFailed)
    {
        var lines = new List<string>();
        if (failedContacts.Count > 0)
        {
            var names = string.Join(", ", failedContacts.Distinct(StringComparer.CurrentCultureIgnoreCase));
            lines.Add("Kestrel could not tell these contacts that you removed them: " + names +
                ". They may still see you as offline until they remove you.");
        }
        if (groupsFailed)
            lines.Add("Kestrel could not tell all group members that you left. They may still see you in a group.");
        return string.Join("\n", lines);
    }

    private async Task DeleteAccountAsync()
    {
        if (_deletingAccount) return;
        if (_store?.Account is null || _vault is null) return;
        var name = _store.Account.Name;
        var win = new DeleteAccountWindow(name, CheckPassphraseAsync) { Owner = this };
        if (win.ShowDialog() != true) return;
        _deletingAccount = true;
        try
        {
            var failedContacts = new List<string>();
            var groupsFailed = false;
            AccountDeletionNoticeResult? notices = null;
            StatusText.Text = "Telling contacts that you removed them…";
            await _netLock.WaitAsync();
            try
            {
                if (_store is null) return;
                var messenger = _messenger;
                if (messenger is null)
                {
                    failedContacts.AddRange(_store.Contacts.Where(c => !c.GroupOnly).Select(c => c.Name));
                    groupsFailed = _store.Groups.Count > 0 || _store.GroupInvites.Count > 0;
                }
                else
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    try
                    {
                        notices = await messenger.SendAccountDeletionNoticesAsync(cts.Token);
                        failedContacts.AddRange(notices.FailedContactNames);
                        groupsFailed = notices.FailedGroupNames.Count > 0;
                    }
                    catch
                    {
                        failedContacts.AddRange(_store.Contacts.Where(c => !c.GroupOnly).Select(c => c.Name));
                        groupsFailed = _store.Groups.Count > 0 || _store.GroupInvites.Count > 0;
                    }
                }
            }
            finally
            {
                _netLock.Release();
            }
            var noticeWarning = DeletionNoticeWarning(failedContacts, groupsFailed);
            CloseSessionToLogin();
            LoginPanel.IsEnabled = false;
            AccountDeleteResult? result = null;
            string? error = null;
            try
            {
                // Wait for in-flight receive and send work before the folder goes away.
                await _netLock.WaitAsync();
                try
                {
                    result = await Task.Run(() => AccountStore.DeleteAccount(_rootDataDir, name));
                }
                finally
                {
                    _netLock.Release();
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                LoginPanel.IsEnabled = true;
                LoginNameBox.Focus();
            }
            if (error is not null)
            {
                var errorText = "The account was not deleted: " + error;
                if (notices is not null &&
                    (notices.ContactsNotified > 0 || notices.GroupMembersNotified > 0))
                    errorText += "\n\nSome contacts or groups may already have been told that you removed or left them.";
                MessageBox.Show(errorText, "Delete account",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (result is { CleanupComplete: false })
            {
                var warning =
                    $"The account \"{name}\" was deleted from Kestrel, but Kestrel could not remove all its files.\n\n" +
                    $"Close other programs and delete this folder:\n{result.LeftoverFolder}\n\n{result.CleanupError}";
                if (noticeWarning.Length > 0) warning += "\n\n" + noticeWarning;
                MessageBox.Show(warning, "Delete account", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var done = $"The account \"{name}\" was deleted from this computer.";
            if (noticeWarning.Length > 0)
            {
                MessageBox.Show(done + "\n\n" + noticeWarning, "Delete account",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            MessageBox.Show(done, "Delete account", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            _deletingAccount = false;
        }
    }

    private void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        var win = new AboutWindow { Owner = this };
        win.ShowDialog();
    }

    private void StopTimersOnly()
    {
        ResetDownloadTracking();
        _receiveTimer?.Stop();
        _heartbeatTimer?.Stop();
        _presenceTimer?.Stop();
        ClearPresence();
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
        CloseSessionToLogin();
    }

    private void CloseSessionToLogin()
    {
        StopSession();
        StopTor();
        ResetToLogin();
    }

    private void ResetToLogin()
    {
        _syncingSelection = true;
        try
        {
            _contacts.Clear();
            _groups.Clear();
            _invites.Clear();
            _selected = null;
            _selectedGroup = null;
        }
        finally
        {
            _syncingSelection = false;
        }
        _messages.Clear();
        MessagesList.ItemsSource = null;
        ContactsList.ItemsSource = null;
        ContactsList.ItemsSource = _contacts;
        GroupsList.ItemsSource = null;
        GroupsList.ItemsSource = _groups;
        InvitesList.ItemsSource = null;
        InvitesList.ItemsSource = _invites;
        UpdateGroupsHeader();
        RefreshGroupHeader();
        HeaderName.Text = "";
        HeaderId.Text = "";
        HeaderAvatarBrush.ImageSource = null;
        HeaderAvatarImage.Visibility = Visibility.Collapsed;
        HeaderAvatarPlaceholder.Visibility = Visibility.Visible;
        HeaderAvatarInitial.Text = "";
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
