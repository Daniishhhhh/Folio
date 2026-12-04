using Folio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Folio.App.Controls;

/// <summary>
/// Displays application version resolved dynamically from assembly metadata alongside local-privacy
/// guarantees and SigLIP Apache 2.0 license attribution (Task 5.6B).
/// </summary>
public sealed partial class AboutDialog : ContentDialog
{
    public AboutDialog()
    {
        VersionHeading = AppMetadata.FormatVersionHeading(typeof(AboutDialog).Assembly);
        InitializeComponent();
    }

    public string VersionHeading { get; }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        Hide();
    }
}
