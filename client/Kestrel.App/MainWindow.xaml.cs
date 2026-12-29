using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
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
}

public partial class MainWindow : Window
{
    private static readonly Brush MineBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0x6C, 0xB0));
    private static readonly Brush TheirBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xE8));
    private static readonly Brush MineTimeBrush = new SolidColorBrush(Color.FromRgb(0xD6, 0xE4, 0xF0));
    private static readonly Brush TheirTimeBrush = new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77));

    private string _dataDir = "";
    private string _vaultPath = "";
    private AppSettings _settings = new();
    private Vault? _vault;
    private StoreData? _store;
    private RelayClient? _relay;
    private Messenger? _messenger;
    private readonly ObservableCollection<ContactItem> _contacts = new();
    private readonly List<MessageItem> _messages = new();
    private Contact? _selected;
    private DispatcherTimer? _receiveTimer;
    private DispatcherTimer? _heartbeatTimer;
    private readonly Random _rng = new();
    private readonly SemaphoreSlim _netLock = new(1, 1);
    private bool _uiBusy;
    private TorRunner? _tor;
    private TorState _torState = TorState.Disconnected;
    private bool _closing;
    private static readonly Brush TorOnBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x9E, 0x44));
    private static readonly Brush TorWaitBrush = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA));
    private static readonly Brush TorOffBrush = new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B));

    public MainWindow()
    {
        InitializeComponent();
        ContactsList.ItemsSource = _contacts;
        Loaded += MainWindow_Loaded;
        Closed += (_, _) => StopSession();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _dataDir = AppSettings.LoadDataDir(AppSettings.DefaultDataDir(), AppSettings.ReadInstallerDataDir());
        _vaultPath = Path.Combine(_dataDir, "kestrel.vault");
        DataDirBox.Text = _dataDir;
        _settings = AppSettings.Load(_dataDir);
        var vault = new Vault(_vaultPath);
        if (vault.Exists)
        {
            ShowPanel(UnlockPanel);
            UnlockBox.Focus();
        }
        else
        {
            ShowPanel(SetupPanel);
            NameBox.Focus();
        }
        StartTor();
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
            _tor = new TorRunner(exe, Path.Combine(AppSettings.DefaultDataDir(), "tor"));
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

    private void RetryTorLater()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_closing) StartTor();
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
        UnlockPanel.Visibility = panel == UnlockPanel ? Visibility.Visible : Visibility.Collapsed;
        MainPanel.Visibility = panel == MainPanel ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetError(TextBlock target, string message) => target.Text = message;

    // ---------- Create account ----------

    private async void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var pass = PassBox.Password;
        var pass2 = PassBox2.Password;
        var dataDir = DataDirBox.Text.Trim();
        if (name.Length == 0) { SetError(SetupError, "Write a name."); return; }
        if (pass.Length < 8) { SetError(SetupError, "The passphrase must be at least 8 characters."); return; }
        if (pass != pass2) { SetError(SetupError, "The two passphrases are not the same."); return; }
        if (dataDir.Length == 0 || !Path.IsPathFullyQualified(dataDir))
        {
            SetError(SetupError, "Write a full folder path, for example C:\\Users\\YourName\\KestrelData.");
            return;
        }
        dataDir = Path.GetFullPath(dataDir);
        var vaultPath = Path.Combine(dataDir, "kestrel.vault");

        CreateButton.IsEnabled = false;
        SetError(SetupError, "");
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(dataDir);
                var vault = new Vault(vaultPath);
                var account = AccountFactory.NewAccount(name);
                var store = new StoreData { Account = account };
                vault.Create(pass, Bytes.Random(32));
                vault.SaveStoreJson(JsonSerializer.Serialize(store));
                AppSettings.SaveDataDir(AppSettings.DefaultDataDir(), dataDir);
                _vault = vault;
                _store = store;
            });
            _dataDir = dataDir;
            _vaultPath = vaultPath;
            _settings = AppSettings.Load(_dataDir);
            PassBox.Password = "";
            PassBox2.Password = "";
            await StartSessionAsync();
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

    private void DataDirButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose the folder for your encrypted data",
            InitialDirectory = Directory.Exists(DataDirBox.Text.Trim()) ? DataDirBox.Text.Trim() : AppSettings.DefaultDataDir(),
        };
        if (dialog.ShowDialog(this) == true)
            DataDirBox.Text = dialog.FolderName;
    }

    // ---------- Unlock ----------

    private void UnlockBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) UnlockButton_Click(sender, e);
    }

    private async void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        var pass = UnlockBox.Password;
        if (pass.Length == 0) { SetError(UnlockError, "Write your passphrase."); return; }
        UnlockButton.IsEnabled = false;
        SetError(UnlockError, "");
        try
        {
            await Task.Run(() =>
            {
                var vault = new Vault(_vaultPath);
                vault.Unlock(pass);
                var json = vault.ReadStoreJson();
                var store = JsonSerializer.Deserialize<StoreData>(json) ?? new StoreData();
                if (store.Account is null) throw new VaultException("The account file has no account.");
                _vault = vault;
                _store = store;
            });
            UnlockBox.Password = "";
            await StartSessionAsync();
        }
        catch (VaultException ex)
        {
            SetError(UnlockError, ex.Message);
        }
        catch (Exception ex)
        {
            SetError(UnlockError, "Could not open the account: " + ex.Message);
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
        if (string.IsNullOrWhiteSpace(_settings.RelayUrl))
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
        if (_store is null || _store.Account is null || string.IsNullOrWhiteSpace(_settings.RelayUrl)) return false;
        if (_torState != TorState.Connected || _tor is null) return false;
        try
        {
            _relay = new RelayClient(_settings.RelayUrl, _tor.SocksUrl);
            _messenger = new Messenger(_store, _relay, SaveStore);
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
            var got = await messenger.ReceiveAsync();
            await Dispatcher.InvokeAsync(() =>
            {
                if (_store is null) return;
                if (got.Count > 0)
                {
                    RefreshMessages();
                    StatusText.Text = "New message received.";
                }
                UpdateOnlineStatus();
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (MainPanel.Visibility == Visibility.Visible)
                    StatusText.Text = "Cannot reach the server: " + ex.Message;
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
        InputBox.IsEnabled = _selected is not null;
        SendButton.IsEnabled = _selected is not null;
        UpdateEmptyHint();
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
                _messages.Add(new MessageItem
                {
                    Text = m.Text,
                    TimeText = time,
                    Alignment = m.FromMe ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                    Background = m.FromMe ? MineBrush : TheirBrush,
                    Foreground = m.FromMe ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
                    TimeForeground = m.FromMe ? MineTimeBrush : TheirTimeBrush,
                });
            }
        }
        MessagesList.ItemsSource = null;
        MessagesList.ItemsSource = _messages;
        MessageScroll.ScrollToEnd();
        UpdateEmptyHint();
    }

    private void MessageBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SendButton_Click(sender, e);
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        if (_uiBusy || _selected is null || _messenger is null) return;
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        if (text.Length > 8000)
        {
            StatusText.Text = "The message is too long.";
            return;
        }
        _uiBusy = true;
        SendButton.IsEnabled = false;
        InputBox.IsEnabled = false;
        var contact = _selected;
        await _netLock.WaitAsync();
        try
        {
            await _messenger.SendTextAsync(contact, text);
            InputBox.Text = "";
            RefreshMessages();
            StatusText.Text = "Message sent.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Message not sent: " + ex.Message;
        }
        finally
        {
            _netLock.Release();
            _uiBusy = false;
            SendButton.IsEnabled = true;
            InputBox.IsEnabled = true;
            InputBox.Focus();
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

    private void AddContactButton_Click(object sender, RoutedEventArgs e)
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
        if (_store.Contacts.Any(c => c.UserId == invite.UserId))
        {
            MessageBox.Show("This contact is already in your list.", "Kestrel", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var name = win.ResultName;
        if (string.IsNullOrWhiteSpace(name)) name = string.IsNullOrWhiteSpace(invite.Name) ? "Contact" : invite.Name;
        var contact = new Contact
        {
            Name = name.Trim(),
            UserId = invite.UserId,
            MailboxId = invite.MailboxId,
            SignedPreKey = invite.SignedPreKey,
            SignedPreKeySig = invite.SignedPreKeySig,
            SignedPreKeyId = invite.SignedPreKeyId,
            OneTimePreKey = invite.OneTimePreKey,
            OneTimePreKeyId = invite.OneTimePreKeyId,
        };
        _store.Contacts.Add(contact);
        SaveStore();
        var item = new ContactItem { Contact = contact };
        _contacts.Add(item);
        ContactsList.SelectedItem = item;
        UpdateOnlineStatus();
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_settings) { Owner = this };
        if (win.ShowDialog() != true) return;
        _settings = win.Result;
        _settings.Save(_dataDir);
        StopTimersOnly();
        StatusText.Text = "Settings saved. Connecting…";
        await ResumeWithTorAsync();
    }

    private void StopTimersOnly()
    {
        _receiveTimer?.Stop();
        _heartbeatTimer?.Stop();
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        StopSession();
        _contacts.Clear();
        _messages.Clear();
        MessagesList.ItemsSource = null;
        ContactsList.ItemsSource = null;
        ContactsList.ItemsSource = _contacts;
        HeaderName.Text = "";
        HeaderId.Text = "";
        InputBox.Text = "";
        _selected = null;
        EmptyHint.Visibility = Visibility.Collapsed;
        ShowPanel(UnlockPanel);
        UnlockBox.Focus();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        StopSession();
        _tor?.Dispose();
        _tor = null;
    }
}
