using System.Windows;
using System.Windows.Input;

namespace StalkerPlayer.UI.Views;

/// <summary>Ebeveyn kilidi PIN penceresi (ShowDialog ile; Pin null ise iptal).</summary>
public partial class PinDialog : Window
{
    public PinDialog(string title, string prompt)
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = prompt;
        Loaded += (_, _) => PinBox.Focus();
        PinBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                OkButton_Click(this, e);
            }
        };
    }

    public string? Pin { get; private set; }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        Pin = PinBox.Password;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Pin = null;
        DialogResult = false;
    }
}
