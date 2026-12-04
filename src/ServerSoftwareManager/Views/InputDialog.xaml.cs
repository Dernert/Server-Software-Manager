using System.Windows;

namespace ServerSoftwareManager.Views;

public partial class InputDialog : Window
{
    private readonly Func<string, string?> _validate;

    public string Value => Input.Text.Trim();

    /// <param name="validate">Gibt eine Fehlermeldung zurück oder null, wenn die Eingabe gültig ist.</param>
    public InputDialog(string title, string prompt, Func<string, string?> validate)
    {
        InitializeComponent();
        Title = title;
        Prompt.Text = prompt;
        _validate = validate;
        Loaded += (_, _) => Input.Focus();
        Input.TextChanged += (_, _) => ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var error = _validate(Value);
        if (error != null)
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }
}
