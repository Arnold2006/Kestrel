using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Kestrel.Core.Storage;

namespace Kestrel.App;

/// <summary>Internal viewer for one image or video message. Reads the sealed media file into memory.</summary>
public partial class MediaViewerWindow : Window
{
    private readonly MediaStore _media;
    private readonly ChatMessage _message;
    private LoopbackMediaServer? _server;
    private DispatcherTimer? _timer;
    private bool _playing;
    private bool _settingSlider;
    private bool _dragging;

    public MediaViewerWindow(MediaStore media, ChatMessage message)
    {
        InitializeComponent();
        _media = media;
        _message = message;
        var kindText = message.Kind == "video" ? "Video" : "Image";
        Title = $"{kindText} - {message.FileName} - Kestrel";
        Loaded += (_, _) => OpenMedia();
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
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = new MemoryStream(bytes);
                bitmap.EndInit();
                bitmap.Freeze();
                ImageView.Source = bitmap;
                ImageView.Visibility = Visibility.Visible;
            }
            catch
            {
                ShowMessage("This image cannot be shown. The file may use an unsupported image format.");
            }
            return;
        }

        // Video: serve the decrypted bytes from memory on a private loopback address.
        try
        {
            _server = new LoopbackMediaServer(bytes, _message.Mime);
            VideoPlayer.Visibility = Visibility.Visible;
            VideoControls.Visibility = Visibility.Visible;
            VideoPlayer.Source = _server.Uri;
            // LoadedBehavior is Manual: Play() starts loading and then playback.
            VideoPlayer.Play();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _timer.Tick += Timer_Tick;
            _timer.Start();
        }
        catch (Exception ex)
        {
            ShowMessage("This video cannot be played. " + ex.Message);
        }
    }

    private void ShowMessage(string text)
    {
        ImageView.Visibility = Visibility.Collapsed;
        VideoPlayer.Visibility = Visibility.Collapsed;
        VideoControls.Visibility = Visibility.Collapsed;
        MessageText.Text = text;
        MessagePanel.Visibility = Visibility.Visible;
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            var seconds = VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds;
            _settingSlider = true;
            PositionSlider.Maximum = Math.Max(1, seconds);
            PositionSlider.Value = 0;
            _settingSlider = false;
        }
        VideoPlayer.Volume = 0.8;
        VideoPlayer.Play();
        _playing = true;
        PlayPauseButton.Content = "Pause";
        UpdateTimeText();
    }

    private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        _playing = false;
        PlayPauseButton.Content = "Play";
        if (VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            _settingSlider = true;
            PositionSlider.Value = PositionSlider.Maximum;
            _settingSlider = false;
        }
        UpdateTimeText();
    }

    private void VideoPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _playing = false;
        ShowMessage("This video cannot be played. Windows may not have the codec for this video format.");
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.Source is null) return;
        if (_playing)
        {
            VideoPlayer.Pause();
            _playing = false;
            PlayPauseButton.Content = "Play";
        }
        else
        {
            if (VideoPlayer.NaturalDuration.HasTimeSpan &&
                VideoPlayer.Position >= VideoPlayer.NaturalDuration.TimeSpan)
            {
                VideoPlayer.Position = TimeSpan.Zero;
            }
            VideoPlayer.Play();
            _playing = true;
            PlayPauseButton.Content = "Pause";
        }
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_dragging || !VideoPlayer.NaturalDuration.HasTimeSpan) return;
        _settingSlider = true;
        PositionSlider.Value = Math.Min(PositionSlider.Maximum, VideoPlayer.Position.TotalSeconds);
        _settingSlider = false;
        UpdateTimeText();
    }

    private void PositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingSlider || _dragging || !VideoPlayer.NaturalDuration.HasTimeSpan) return;
        try { VideoPlayer.Position = TimeSpan.FromSeconds(e.NewValue); }
        catch { /* the player is not ready */ }
        UpdateTimeText();
    }

    private void PositionSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
    }

    private void PositionSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            try { VideoPlayer.Position = TimeSpan.FromSeconds(PositionSlider.Value); }
            catch { /* the player is not ready */ }
        }
        _dragging = false;
        UpdateTimeText();
    }

    private void UpdateTimeText()
    {
        var pos = VideoPlayer.Position;
        var total = VideoPlayer.NaturalDuration.HasTimeSpan ? VideoPlayer.NaturalDuration.TimeSpan : TimeSpan.Zero;
        TimeText.Text = $"{Format(pos)} / {Format(total)}";
    }

    private static string Format(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private void Cleanup()
    {
        _timer?.Stop();
        _timer = null;
        try
        {
            VideoPlayer.Stop();
            VideoPlayer.Source = null;
            VideoPlayer.Close();
        }
        catch
        {
            // The player may already be closed.
        }
        _server?.Dispose();
        _server = null;
        ImageView.Source = null;
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => Cleanup();
}
