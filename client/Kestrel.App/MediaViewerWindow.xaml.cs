using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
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
    private bool _needsRestart;
    private long? _pendingSeekMs;
    private long? _seekTargetMs;
    private DateTime _seekDeadline;

    public MediaViewerWindow(MediaStore media, ChatMessage message)
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        _media = media;
        _message = message;
        var kindText = MediaTypes.DisplayName(message.Kind);
        Title = $"{kindText} - {message.FileName} - Kestrel";
        // Drag events are reliable even when the mouse leaves the window.
        PositionSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _dragging = true));
        PositionSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            _dragging = false;
            if (_lengthMs > 0 && _mediaPlayer is not null)
                Seek((long)Math.Round(PositionSlider.Value * 1000.0));
        }));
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

        if (_message.Kind == MediaTypes.FileKind)
        {
            ShowMessage("Kestrel cannot show this file here. Use Save to write it to disk.");
            return;
        }

        if (_message.Kind == MediaTypes.ImageKind)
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
                _needsRestart = false;
                PlayPauseButton.Content = "Pause";
                if (_pendingSeekMs is long pending) UpdateTimeText(pending);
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
                // A chosen position must stay on screen while the restarted
                // video is still at 0:00 and the seek is about to run.
                if (_pendingSeekMs is long pending) UpdateTimeText(pending);
                else if (!_dragging) UpdateTimeText();
            });
            _mediaPlayer.EndReached += (_, _) => OnPlayerThread(() =>
            {
                if (_closing) return;
                _playing = false;
                _ended = true;
                _needsRestart = true;
                _pendingSeekMs = null;
                PlayPauseButton.Content = "Play";
                // If the user is dragging at this moment, keep their position.
                // The release then seeks from the ended state.
                if (!_dragging)
                {
                    if (_lengthMs > 0) SetSliderValue(_lengthMs);
                    TimeText.Text = $"{Format(_lengthMs)} / {Format(_lengthMs)}";
                }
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
            // A seek was held until the video starts again after the end.
            if (_playing && _pendingSeekMs is long pending && _lengthMs > 0)
            {
                _pendingSeekMs = null;
                ApplySeek(pending);
                return;
            }
            // A position chosen at the end waits for Play. Keep it on screen.
            if (!_playing && _pendingSeekMs is long waiting)
            {
                UpdateTimeText(waiting);
                return;
            }
            // While a seek is in flight, keep the slider at the chosen place.
            if (_seekTargetMs is long target && DateTime.UtcNow < _seekDeadline)
            {
                var current = _mediaPlayer.Time;
                if (current < 0 || Math.Abs(current - target) > 1500)
                {
                    UpdateTimeText(target);
                    return;
                }
                _seekTargetMs = null;
            }
            _seekTargetMs = null;

            var pos = _mediaPlayer.Time;
            var length = _mediaPlayer.Length;
            if (length > 0 && _lengthMs != length)
            {
                _lengthMs = length;
                _settingSlider = true;
                PositionSlider.Maximum = Math.Max(1, _lengthMs / 1000.0);
                _settingSlider = false;
            }
            if (_ended)
            {
                UpdateTimeText(_lengthMs);
                return;
            }
            if (_playing && _lengthMs > 0 && pos >= 0)
            {
                SetSliderValue(pos);
                UpdateTimeText(pos);
            }
            else if (!_playing)
            {
                UpdateTimeText(pos);
            }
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
            else if (_needsRestart)
            {
                // LibVLC needs the media again after EndReached. The timer applies
                // a slider position chosen while the video was at the end.
                _ended = false;
                _needsRestart = false;
                if (_pendingSeekMs is long chosen) UpdateTimeText(chosen);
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

    private void SetSliderValue(long ms)
    {
        _settingSlider = true;
        PositionSlider.Value = Math.Clamp(ms / 1000.0, PositionSlider.Minimum, PositionSlider.Maximum);
        _settingSlider = false;
    }

    /// <summary>Seek to a position in milliseconds. If the video has ended,
    /// remember the position and apply it when Play starts the video again.</summary>
    private void Seek(long ms)
    {
        if (_mediaPlayer is null || _lengthMs <= 0) return;
        var target = Math.Clamp(ms, 0, Math.Max(0, _lengthMs - 250));
        SetSliderValue(target);
        UpdateTimeText(target);
        if (_ended || _needsRestart)
        {
            _ended = false;
            _pendingSeekMs = target;
            _seekTargetMs = null;
            return;
        }
        ApplySeek(target);
    }

    private void ApplySeek(long target)
    {
        if (_mediaPlayer is null) return;
        _seekTargetMs = target;
        // Hold the chosen position until the player reports a nearby time.
        // The limit only recovers if the player never accepts the seek.
        _seekDeadline = DateTime.UtcNow.AddMilliseconds(2500);
        try { _mediaPlayer.Time = target; }
        catch { /* the player is not ready */ }
    }

    private void PositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingSlider) return;
        var ms = (long)Math.Round(e.NewValue * 1000.0);
        UpdateTimeText(ms);
        if (_dragging || _lengthMs <= 0 || _mediaPlayer is null) return;
        Seek(ms);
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
