using System.Windows;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.Views;

public partial class CredentialDialog : Window
{
    /// <summary>Ergebnis: null = aktueller Benutzer.</summary>
    public SessionCredential? Result { get; private set; }

    public CredentialDialog(SessionCredential? current)
    {
        InitializeComponent();
        CurrentUser.Content = $"Aktueller Benutzer ({Environment.UserDomainName}\\{Environment.UserName})";
        if (current != null)
        {
            OtherUser.IsChecked = true;
            UserBox.Text = current.UserName;
        }
        else
        {
            CurrentUser.IsChecked = true;
        }
        Loaded += (_, _) => { if (OtherUser.IsChecked == true) PasswordBox.Focus(); };
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (Fields != null) Fields.IsEnabled = OtherUser.IsChecked == true;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (CurrentUser.IsChecked == true)
        {
            Result = null;
            DialogResult = true;
            return;
        }

        var user = UserBox.Text.Trim();
        if (user.Length == 0 || (!user.Contains('\\') && !user.Contains('@')))
        {
            ShowError("Benutzer im Format DOMÄNE\\benutzer oder benutzer@domäne eingeben.");
            return;
        }
        if (PasswordBox.SecurePassword.Length == 0)
        {
            ShowError("Passwort eingeben.");
            return;
        }

        Result = new SessionCredential(user, PasswordBox.SecurePassword);
        DialogResult = true;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
