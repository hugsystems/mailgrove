using Mailgrove.App.Helpers;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Services;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

public enum CheckState { None, Checking, Ok, Failed }

/// <summary>
/// All fields of an IMAP server entered by hand: display name, host, port, encryption (SSL/TLS or STARTTLS or none), user, password.
/// One form for "Add IMAP account" in the assistant and in the settings, for accounts taken over from Outlook
/// (prefilled, still editable) and for an IMAP storage target. "Check connection" reports a clear error.
/// </summary>
public sealed partial class ImapAccountForm : ObservableObject
{
    public ImapAccountForm() { }

    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private string _host = "";
    [ObservableProperty] private double _port = 993;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SecurityIndex), nameof(PlainTextWarning), nameof(HasPlainTextWarning), nameof(PortAdvice))] private ImapSecurity _security = ImapSecurity.SslTls;
    [ObservableProperty] private string _user = "";
    [ObservableProperty] private string _password = "";
    /// <summary>E-Mail address of the account (informational, used to propose merging accounts).</summary>
    [ObservableProperty] private string _emailAddress = "";
    /// <summary>Only for an IMAP storage target: the top-level folder on the server (default "Mailgrove").</summary>
    [ObservableProperty] private string _baseFolder = StorageTarget.DefaultImapBaseFolder;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasCheckText), nameof(IsChecking), nameof(CheckOk), nameof(CheckFailed))] private CheckState _checkState;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasCheckText))] private string _checkText = "";
    [ObservableProperty] private string? _checkDetail;

    public bool IsChecking => CheckState == CheckState.Checking;
    public bool CheckOk => CheckState == CheckState.Ok;
    public bool CheckFailed => CheckState == CheckState.Failed;
    public bool HasPlainTextWarning => Security == ImapSecurity.None;
    public bool HasCheckText => CheckText.Length > 0;

    /// <summary>Index for the encryption ComboBox (0 SSL/TLS, 1 STARTTLS, 2 none).</summary>
    public int SecurityIndex
    {
        get => (int)Security;
        set { if (value is >= 0 and <= 2) Security = (ImapSecurity)value; }
    }

    public string? PlainTextWarning => Security == ImapSecurity.None ? Helpers.AccountTexts.PlainTextWarning : null;

    /// <summary>Hint below the port: which port belongs to the chosen encryption.</summary>
    public string PortAdvice => Security switch
    {
        ImapSecurity.SslTls => "SSL/TLS: Port 993",
        ImapSecurity.StartTls => "STARTTLS: meist Port 143",
        _ => L10n.Get("Imap.HintPlain"),
    };

    partial void OnSecurityChanged(ImapSecurity value)
    {
        // Follow the usual port while it still is a default one.
        if (Port is 993 or 143 or 0 || double.IsNaN(Port)) Port = value == ImapSecurity.SslTls ? 993 : 143;
        ResetCheck();
    }

    partial void OnHostChanged(string value) => ResetCheck();
    partial void OnPortChanged(double value) => ResetCheck();
    partial void OnUserChanged(string value) => ResetCheck();
    partial void OnPasswordChanged(string value) => ResetCheck();

    private void ResetCheck()
    {
        if (CheckState is CheckState.Checking) return;
        CheckState = CheckState.None; CheckText = ""; CheckDetail = null;
    }

    public int PortNumber => double.IsNaN(Port) ? 0 : (int)Port;

    public ImapEndpoint ToEndpoint() => new(Host.Trim(), PortNumber, Security, User.Trim(), Password);

    /// <summary>First problem of the entries, or null. The password may be empty when <paramref name="passwordRequired"/> is false (edit).</summary>
    public string? Validate(bool passwordRequired = true)
    {
        var host = Host.Trim();
        if (host.Length == 0) return L10n.Get("Imap.EnterHost");
        if (host.Contains("://", StringComparison.Ordinal) || host.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@'))
            return L10n.Get("Imap.HostFormat");
        if (host.Contains(':') && !host.StartsWith('[')) return L10n.Get("Imap.PortInHost");
        if (PortNumber is < 1 or > 65535) return L10n.Get("Imap.PortRange");
        if (Security == ImapSecurity.SslTls && PortNumber != 993)
            return L10n.Format("Imap.SslPort", ImapErrorTexts.PortHint);
        if (Security == ImapSecurity.StartTls && PortNumber == 993)
            return L10n.Get("Imap.Port993");
        if (User.Trim().Length == 0) return L10n.Get("Imap.EnterUser");
        if (passwordRequired && Password.Length == 0) return L10n.Get("Imap.EnterPassword");
        return null;
    }

    /// <summary>
    /// First problem when the form describes an IMAP <b>storage target</b>: the entries plus the base folder (rules of <see cref="StorageValidation"/>),
    /// or null.
    /// </summary>
    public string? ValidateAsStorage(bool passwordRequired = true) => Validate(passwordRequired) ?? StorageValidation.BaseFolderProblem(BaseFolder);

    /// <summary>"Check connection": connects and logs in; sets <see cref="CheckState"/> and a clear text.</summary>
    public async Task CheckAsync(IImapConnectionTester tester, CancellationToken ct = default)
    {
        if (Validate() is { } problem)
        {
            CheckState = CheckState.Failed; CheckText = problem; CheckDetail = null;
            return;
        }
        CheckState = CheckState.Checking; CheckText = L10n.Get("Imap.Checking"); CheckDetail = null;
        ImapCheckResult result;
        try { result = await tester.CheckAsync(ToEndpoint(), ct); }
        catch (OperationCanceledException) { CheckState = CheckState.None; CheckText = ""; return; }
        catch (Exception ex) { result = ImapErrorTexts.Describe(ex, ToEndpoint()); }
        CheckState = result.Ok ? CheckState.Ok : CheckState.Failed;
        CheckText = result.Text;
        CheckDetail = result.Detail;
    }

    /// <summary>Takes over server, user and address from the Outlook profile; everything stays editable. Only the password is missing.</summary>
    public static ImapAccountForm FromDiscovered(DiscoveredAccount d)
    {
        var form = new ImapAccountForm
        {
            DisplayName = string.IsNullOrWhiteSpace(d.EmailAddress) ? d.DisplayName : d.EmailAddress,
            EmailAddress = d.EmailAddress,
            User = d.Imap?.User ?? d.EmailAddress,
        };
        if (d.Imap is { } s)
        {
            form.Host = s.Host;
            form.Security = !s.Ssl ? ImapSecurity.None : s.Port == 993 ? ImapSecurity.SslTls : ImapSecurity.StartTls;
            form.Port = s.Port;
        }
        form.ResetCheck();
        return form;
    }

    public static ImapAccountForm FromAccount(AccountSettings a, string? user)
    {
        var form = new ImapAccountForm
        {
            DisplayName = a.DisplayName, EmailAddress = a.EmailAddress ?? "", Host = a.ImapHost ?? "", User = user ?? "",
            Security = !a.ImapSsl ? ImapSecurity.None : a.ImapPort == 993 ? ImapSecurity.SslTls : ImapSecurity.StartTls,
        };
        form.Port = a.ImapPort;
        form.ResetCheck();
        return form;
    }

    /// <summary>The account for settings.json (the password goes to the credential store under <paramref name="credentialTarget"/>, never here).</summary>
    public AccountSettings ToAccount(string id, string credentialTarget) => new()
    {
        Id = id,
        DisplayName = DisplayName.Trim().Length > 0 ? DisplayName.Trim() : (User.Trim().Contains('@') ? User.Trim() : $"{User.Trim()}@{Host.Trim()}"),
        Kind = SourceKind.Imap,
        ImapHost = Host.Trim(),
        ImapPort = PortNumber,
        ImapSsl = Security != ImapSecurity.None,
        CredentialTarget = credentialTarget,
        EmailAddress = EmailAddress.Trim().Length > 0 ? EmailAddress.Trim() : (User.Contains('@') ? User.Trim() : null),
    };
}
