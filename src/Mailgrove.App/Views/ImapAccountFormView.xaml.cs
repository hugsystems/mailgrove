using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mailgrove.App.Views;

/// <summary>All fields of an IMAP server (see <see cref="ImapAccountForm"/>) with "Check connection". Used in the assistant and in the settings.</summary>
public sealed partial class ImapAccountFormView : UserControl
{
    public static readonly DependencyProperty FormProperty = DependencyProperty.Register(
        nameof(Form), typeof(ImapAccountForm), typeof(ImapAccountFormView), new PropertyMetadata(new ImapAccountForm(), (d, _) => ((ImapAccountFormView)d).FormChanged()));

    public ImapAccountForm Form
    {
        get => (ImapAccountForm)GetValue(FormProperty);
        set => SetValue(FormProperty, value);
    }

    /// <summary>For an IMAP storage target: also asks for the base folder on the server.</summary>
    public static readonly DependencyProperty ShowBaseFolderProperty = DependencyProperty.Register(
        nameof(ShowBaseFolder), typeof(bool), typeof(ImapAccountFormView), new PropertyMetadata(false, (d, _) => ((ImapAccountFormView)d).Bindings?.Update()));

    public bool ShowBaseFolder
    {
        get => (bool)GetValue(ShowBaseFolderProperty);
        set => SetValue(ShowBaseFolderProperty, value);
    }

    /// <summary>false: the password field is not shown here (the host asks for it elsewhere, e.g. directly on the account card).</summary>
    public static readonly DependencyProperty ShowPasswordProperty = DependencyProperty.Register(
        nameof(ShowPassword), typeof(bool), typeof(ImapAccountFormView), new PropertyMetadata(true, (d, _) => ((ImapAccountFormView)d).ApplyShowPassword()));

    public bool ShowPassword
    {
        get => (bool)GetValue(ShowPasswordProperty);
        set => SetValue(ShowPasswordProperty, value);
    }

    private void ApplyShowPassword()
    {
        if (PasswordBox is null) return;
        PasswordBox.Visibility = ShowPassword ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumnSpan(UserBox, ShowPassword ? 1 : 2);
    }

    public ImapAccountFormView()
    {
        InitializeComponent();
        HostBox.TextChanged += (_, _) => HighlightPassword();
        UserBox.TextChanged += (_, _) => HighlightPassword();
        FormChanged();
    }

    private void FormChanged()
    {
        if (Form is null) return;
        Bindings?.Update();
        if (PasswordBox is not null && PasswordBox.Password != Form.Password) PasswordBox.Password = Form.Password;
        HighlightPassword();
    }

    /// <summary>Puts the focus on the first required field that is still empty (server, user, password); false if all are filled.</summary>
    public bool FocusFirstEmptyField()
    {
        Control? target = HostBox.Text.Trim().Length == 0 ? HostBox : UserBox.Text.Trim().Length == 0 ? UserBox
            : ShowPassword && PasswordBox.Password.Length == 0 ? PasswordBox : null;
        return target?.Focus(FocusState.Programmatic) == true;
    }

    private void Password_Changed(object sender, RoutedEventArgs e)
    {
        Form.Password = PasswordBox.Password;
        HighlightPassword();
    }

    /// <summary>
    /// The password gets the caution color around it when it is the last thing missing. A form nobody has filled in yet shows no warning,
    /// and neither does one that keeps the stored password: its empty field says "saved".
    /// </summary>
    private void HighlightPassword()
    {
        if (PasswordBox is null) return;
        PasswordBox.PlaceholderText = RequirePassword ? "" : Helpers.L10n.Get("ImapForm.PasswordSaved");
        if (PasswordBox.Password.Length == 0 && RequirePassword && HostBox.Text.Trim().Length > 0 && UserBox.Text.Trim().Length > 0)
            PasswordBox.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
        else PasswordBox.ClearValue(Control.BorderBrushProperty);
    }

    /// <summary>The password is required (new account, or no stored one): an empty field can be highlighted. false: the stored password stays when the field is empty.</summary>
    public static readonly DependencyProperty RequirePasswordProperty = DependencyProperty.Register(
        nameof(RequirePassword), typeof(bool), typeof(ImapAccountFormView), new PropertyMetadata(true, (d, _) => ((ImapAccountFormView)d).HighlightPassword()));

    public bool RequirePassword
    {
        get => (bool)GetValue(RequirePasswordProperty);
        set => SetValue(RequirePasswordProperty, value);
    }

    private async void Check_Click(object sender, RoutedEventArgs e) =>
        await Form.CheckAsync(App.GetService<IImapConnectionTester>());
}
