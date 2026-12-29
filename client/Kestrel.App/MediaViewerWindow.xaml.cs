using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Kestrel.Core.Storage;
using LibVLCSharp.Shared;

namespace Kestrel.App;

/// <summary>
/// Internal viewer for one image or video message. The sealed media file is
/// read into memory. Images use the bundled SkiaSharp codecs. Video and audio
/// use the bundled LibVLC player and codecs, fed from a MemoryStream. No
/// temporary file is written.
/// </summary>
public partial class MediaViewerWindow : Window
{
    private static readonly object VideoInitLock = new();
    private static bool _videoCoreReady;

    private readonly MediaStore _media;
    private readonly ChatMessage _message;
    private LibVLC? _libVlc;
    private MediaPlayer? _mediaPlayer;
    private Media? _videoMedia;
    private StreamMediaInput? _mediaInput;
    private MemoryStream? _stream;
    private DispatcherTimer? _timer;
    private long _lengthMs;
    private bool _playing;
    private bool _ended;
    private bool _closing;
    private bool _settingSlider;
    private bool _dragging;

    public MediaViewerWindow(MediaStore media, ChatMessage message)
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        _media = media;
        _message = message;
        var kindText = message.Kind == "video" ? "Video" : "Image";
        Title = $"{kindText} - {message.FileName} - Kestrel";
        Loaded += (_, _) => OpenMedia();
    }

    private static void EnsureVideoCodecs()
    {
        lock (VideoInitLock)
        {
            if (_videoCoreReady) return;
            var dir = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
            if (!File.Exists(Path.Combine(dir, "libvlc.dll")))
                throw new InvalidOperationException("The bundled video codecs are missing from the Kestrel folder.");
            LibVLCSharp.Shared.Core.Initialize(dir);
            _videoCoreReady = true;
        }
    }

    private void OpenMedia()
    {
        byte[] bytes;
        try
        {
            bytes = _media.Read(_message.MediaId);
        }
        catch (Exception ex)
        {
            ShowMessage("Kestrel cannot open this file. " + ex.Message);
            return;
        }

        if (_message.Kind == "image")
        {
            var bitmap = ImageCodec.Decode(bytes);
            if (bitmap is null)
            {
                ShowMessage("This image cannot be shown. The file may be damaged or use an unknown image format.");
                return;
            }
            ImageView.Source = bitmap;
            ImageView.Visibility = Visibility.Visible;
            return;
        }

        // Video: bundled LibVLC reads the decrypted bytes from memory.
        try
        {
            EnsureVideoCodecs();
            _libVlc = new LibVLC("--no-video-title-show");
            _stream = new MemoryStream(bytes, writable: false);
            _mediaInput = new StreamMediaInput(_stream);
            _videoMedia = new Media(_libVlc, _mediaInput);
            _mediaPlayer = new MediaPlayer(_libVlc);
            _mediaPlayer.Volume = 80;
            _mediaPlayer.Playing += (_, _) => OnPlayerThread(() =>
            {
                if (_closing) return;
                _playing = true;
                _ended = false;
                PlayPauseButton.Content = "Pause";
            });
            _mediaPlayer.Paused += (_, _) => OnPlayerThread(() =>
            {
                if (_closing) return;
                _playing = false;
                PlayPauseButton.Content = "Play";
            });
            _mediaPlayer.LengthChanged += (_, e) => OnPlayerThread(() =>
            {
                if (_closing) return;
                _lengthMs = e.Length;
                if (_lengthMs > 0)
                {
                    _settingSlider = true;
                    PositionSlider.Maximum = Math.Max(1, _lengthMs / 1000.0);
                    _settingSlider = false;
                }
                UpdateTimeText();
            });
            _mediaPlayer.EndReached += (_, _) => OnPlayerThread(() =>
            {
                if (_closing) return;
                _playing = false;
                _ended = true;
                PlayPauseButton.Content = "Play";
                if (_lengthMs > 0)
                {
                    _settingSlider = true;
                    PositionSlider.Value = PositionSlider.Maximum;
                    _settingSlider = false;
                }
                TimeText.Text = $"{Format(_lengthMs)} / {Format(_lengthMs)}";
            });
            _mediaPlayer.EncounteredError += (_, _) => OnPlayerThread(() =>
            {
                if (_closing) return;
                ShowMessage("This video cannot be played. The file may be damaged or use an unknown format.");
                CleanupPlayer();
            });

            VideoView.MediaPlayer = _mediaPlayer;
            VideoView.Visibility = Visibility.Visible;
            VideoControls.Visibility = Visibility.Visible;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _timer.Tick += Timer_Tick;
            _timer.Start();
            _mediaPlayer.Play(_videoMedia);
        }
        catch (Exception ex)
        {
            ShowMessage("This video cannot be played. " + ex.Message);
            CleanupPlayer();
        }
    }

    private void OnPlayerThread(Action action)
    {
        if (_closing) return;
        Dispatcher.BeginInvoke(action);
    }

    private void ShowMessage(string text)
    {
        ImageView.Visibility = Visibility.Collapsed;
        VideoView.Visibility = Visibility.Collapsed;
        VideoControls.Visibility = Visibility.Collapsed;
        MessageText.Text = text;
        MessagePanel.Visibility = Visibility.Visible;
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_closing || _mediaPlayer is null || _dragging) return;
        try
        {
            var pos = _mediaPlayer.Time;
            var length = _mediaPlayer.Length;
            if (length > 0 && _lengthMs != length)
            {
                _lengthMs = length;
                _settingSlider = true;
                PositionSlider.Maximum = Math.Max(1, _lengthMs / 1000.0);
                _settingSlider = false;
            }
            if (_lengthMs > 0 && pos >= 0 && !_ended)
            {
                _settingSlider = true;
                PositionSlider.Value = Math.Clamp(pos / 1000.0, PositionSlider.Minimum, PositionSlider.Maximum);
                _settingSlider = false;
            }
            UpdateTimeText(pos);
        }
        catch
        {
            // The player is closing.
        }
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer is null) return;
        try
        {
            if (_playing)
            {
                _mediaPlayer.SetPause(true);
            }
            else if (_ended)
            {
                _ended = false;
                // LibVLC needs the media again to replay after EndReached.
                if (_videoMedia is not null) _mediaPlayer.Play(_videoMedia);
            }
            else
            {
                _mediaPlayer.Play();
            }
        }
        catch
        {
            ShowMessage("This video cannot be played.");
        }
    }

    private void PositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingSlider || _dragging || _lengthMs <= 0 || _mediaPlayer is null) return;
        try { _mediaPlayer.Time = (long)Math.Round(e.NewValue * 1000.0); }
        catch { /* the player is not ready */ }
        UpdateTimeText((long)Math.Round(e.NewValue * 1000.0));
    }

    private void PositionSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
    }

    private void PositionSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_lengthMs > 0 && _mediaPlayer is not null)
        {
            try { _mediaPlayer.Time = (long)Math.Round(PositionSlider.Value * 1000.0); }
            catch { /* the player is not ready */ }
        }
        _dragging = false;
        UpdateTimeText();
    }

    private void UpdateTimeText(long? positionMs = null)
    {
        long pos = positionMs ?? 0;
        if (_mediaPlayer is not null && positionMs is null)
        {
            try { pos = Math.Max(0, _mediaPlayer.Time); } catch { pos = 0; }
        }
        TimeText.Text = $"{Format(pos)} / {Format(_lengthMs)}";
    }

    private static string Format(long ms)
    {
        if (ms < 0) ms = 0;
        var t = TimeSpan.FromMilliseconds(ms);
        return $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    private void CleanupPlayer()
    {
        try { VideoView.MediaPlayer = null; } catch { /* ignore */ }
        try { _mediaPlayer?.Stop(); } catch { /* ignore */ }
        try { _mediaPlayer?.Dispose(); } catch { /* ignore */ }
        _mediaPlayer = null;
        try { _videoMedia?.Dispose(); } catch { /* ignore */ }
        _videoMedia = null;
        _mediaInput = null;
        try { _stream?.Dispose(); } catch { /* ignore */ }
        _stream = null;
        try { _libVlc?.Dispose(); } catch { /* ignore */ }
        _libVlc = null;
    }

    private void Cleanup()
    {
        if (_closing) return;
        _closing = true;
        _timer?.Stop();
        _timer = null;
        CleanupPlayer();
        ImageView.Source = null;
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => Cleanup();
}
