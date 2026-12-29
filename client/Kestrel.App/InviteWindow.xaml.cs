using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using QRCoder;

namespace Kestrel.App;

public partial class InviteWindow : Window
{
    private readonly string _code;

    public InviteWindow(string code, string name)
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        _code = code;
        Title = "My invite code - " + name;
        CodeBox.Text = code;
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(code, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(8);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(png);
            image.EndInit();
            QrImage.Source = image;
        }
        catch
        {
            QrImage.Visibility = Visibility.Collapsed;
        }
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_code);
            MessageBox.Show("Invite code copied.", "Kestrel", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch
        {
            MessageBox.Show("Could not copy. Select the code and press Ctrl+C.", "Kestrel", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
