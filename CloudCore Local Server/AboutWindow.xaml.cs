using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;

namespace CloudCoreLocalServer;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        ProductLabel.Text = ProductInfo.Name;
        VersionLabel.Text = $"Version {ProductInfo.Version}";
        PublisherLabel.Text = $"Publisher: {ProductInfo.Publisher}";
        WebsiteLink.NavigateUri = ProductInfo.Website;
        WebsiteLabel.Text = ProductInfo.Website.AbsoluteUri;
    }

    private void OpenWebsite(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, error.Message, "Could not open the publisher website",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }

        e.Handled = true;
    }
}
