using System.IO;
using System.Windows;
using Kestrel.Core.Storage;
using Microsoft.Win32;

namespace Kestrel.App;

public partial class ProfileWindow : Window
{
    private byte[]? _selected;

    /// <summary>New picture bytes after Save, or null when the user removed the picture.</summary>
    public byte[]? ResultAvatar { get; private set; }

    public ProfileWindow(string name, byte[]? currentAvatar)
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        _selected = currentAvatar;
        NameText.Text = string.IsNullOrWhiteSpace(name) ? "Your profile" : name;
        PreviewInitial.Text = AvatarImage.InitialOf(name);
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (_selected is null)
        {
            PreviewBrush.ImageSource = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewPlaceholder.Visibility = Visibility.Visible;
            PreviewInitial.Visibility = Visibility.Visible;
            RemoveButton.IsEnabled = false;
            return;
        }
        var preview = ImageCodec.Decode(_selected, 256);
        if (preview is null)
        {
            PreviewBrush.ImageSource = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewPlaceholder.Visibility = Visibility.Visible;
            PreviewInitial.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewBrush.ImageSource = preview;
            PreviewImage.Visibility = Visibility.Visible;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
            PreviewInitial.Visibility = Visibility.Collapsed;
        }
        RemoveButton.IsEnabled = true;
    }

    private async void ChooseButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose a profile picture",
            Filter = "Images|*.jpg;*.jpeg;*.png;*.gif;*.webp;*.bmp;*.tif;*.tiff|All files|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var file = new FileInfo(dlg.FileName);
            if (!file.Exists) { ErrorText.Text = "The file does not exist."; return; }
            if (file.Length == 0) { ErrorText.Text = "The file is empty."; return; }
            if (file.Length > AvatarLimits.MaxInputBytes)
            {
                ErrorText.Text = "The image is too large. Use an image up to 10 MB.";
                return;
            }
            var bytes = await File.ReadAllBytesAsync(dlg.FileName);
            var prepared = await Task.Run(() => AvatarImage.Prepare(bytes));
            if (prepared is null)
            {
                ErrorText.Text = "This image cannot be used. Pick a JPEG, PNG, WebP, BMP, GIF or TIFF image.";
                return;
            }
            _selected = prepared;
            ErrorText.Text = "";
            UpdatePreview();
        }
        catch (Exception ex)
        {
            ErrorText.Text = "Kestrel cannot read this image: " + ex.Message;
        }
    }

    private void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        _selected = null;
        ErrorText.Text = "";
        UpdatePreview();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        // null means "no picture". The caller compares this with the old picture.
        ResultAvatar = _selected;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
