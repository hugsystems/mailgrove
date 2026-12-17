using MailKit.Net.Imap;
using MailKit.Security;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Composition;

/// <summary>Names of the Credential Manager entries (the same the app uses). Passwords never live in settings.json.</summary>
public static class CredentialTargets
{
    public static string ForAccount(string accountId) => "Mailgrove/" + accountId;
    public static string ForStorage(string storageId) => "Mailgrove/storage/" + storageId;
    public static string ForImapStorage(string storageId) => "Mailgrove/storage-" + storageId;
}

/// <summary>What is stored under a target. The secret is never part of it.</summary>
public sealed record CredentialStatus(string Target, bool Exists, string? User);

public sealed record CredentialTestResult(bool Ok, string Message);

/// <summary>
/// Credential Manager access for the CLI. Writes only what the caller passes in; reads back user names, never secrets
/// (except for <see cref="TestAsync"/>, which uses the secret once for the login and does not return it).
/// </summary>
public sealed class CredentialService(ICredentialStore store)
{
    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

    public void Set(string target, string user, string secret)
    {
        if (string.IsNullOrWhiteSpace(target)) throw new ConfigurationException(ConfigurationCodes.Invalid, Loc.Get("Cfg.CredentialTargetMissing"));
        if (secret.Length == 0) throw new ConfigurationException(ConfigurationCodes.Invalid, Loc.Get("Cfg.PasswordEmpty"));
        store.Write(target.Trim(), user ?? "", secret);
    }

    public void Remove(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) throw new ConfigurationException(ConfigurationCodes.Invalid, Loc.Get("Cfg.CredentialTargetMissing"));
        store.Delete(target.Trim());
    }

    public CredentialStatus Status(string target)
    {
        var entry = store.Read(target);
        return new CredentialStatus(target, entry is not null, entry?.User);
    }

    /// <summary>Which accounts and storage locations use which target (for "credential test" without a target and for the status).</summary>
    public static IReadOnlyList<(string Kind, string Id, string Target)> UsedTargets(AppSettings s) =>
        s.Accounts.Where(a => a.Kind == SourceKind.Imap && !string.IsNullOrWhiteSpace(a.CredentialTarget)).Select(a => ("account", a.Id, a.CredentialTarget!))
            .Concat(s.Storages.Where(t => !string.IsNullOrWhiteSpace(t.CredentialTarget)).Select(t => ("storage", t.Id, t.CredentialTarget!)))
            .ToList();

    /// <summary>
    /// Logs in with the stored credential at the IMAP server of the account or IMAP storage location that uses <paramref name="target"/>.
    /// For an SMB location it only reports that a credential is stored (the share is checked with "storage test").
    /// </summary>
    public async Task<CredentialTestResult> TestAsync(AppSettings s, string target, CancellationToken ct)
    {
        var entry = store.Read(target);
        if (entry is null) return new CredentialTestResult(false, Loc.Format("Cfg.CredentialMissing", target));
        var (host, port, ssl, user) = ImapEndpointFor(s, target, entry.Value.User);
        if (host is null) return new CredentialTestResult(true, Loc.Format("Cfg.CredentialStored", target));
        if (string.IsNullOrWhiteSpace(user)) return new CredentialTestResult(false, Loc.Format("Cfg.CredentialNoUser", target));
        return await TestImapAsync(host, port, ssl, user, entry.Value.Secret, ct).ConfigureAwait(false);
    }

    private static (string? Host, int Port, bool Ssl, string? User) ImapEndpointFor(AppSettings s, string target, string storedUser)
    {
        var account = s.Accounts.FirstOrDefault(a => a.Kind == SourceKind.Imap && string.Equals(a.CredentialTarget, target, StringComparison.Ordinal));
        if (account is not null) return (account.ImapHost, account.ImapPort, account.ImapSsl, storedUser);
        var storage = s.Storages.FirstOrDefault(t => t.IsImap && string.Equals(t.CredentialTarget, target, StringComparison.Ordinal));
        if (storage is not null) return (storage.ImapHost, storage.ImapPort, storage.ImapSsl, string.IsNullOrWhiteSpace(storage.ImapUser) ? storedUser : storage.ImapUser);
        return (null, 0, false, null);
    }

    /// <summary>Connect with the encryption the sources use (993 = TLS at once, other port = STARTTLS), log in, disconnect. Nothing is read or changed.</summary>
    public static async Task<CredentialTestResult> TestImapAsync(string host, int port, bool ssl, string user, string password, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TestTimeout);
        var options = !ssl ? SecureSocketOptions.None : port == StorageTarget.DefaultImapPort ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        try
        {
            using var client = new ImapClient { Timeout = (int)TestTimeout.TotalMilliseconds };
            await client.ConnectAsync(host, port, options, timeout.Token).ConfigureAwait(false);
            await client.AuthenticateAsync(user, password, timeout.Token).ConfigureAwait(false);
            await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
            return new CredentialTestResult(true, Loc.Format("Cfg.ImapLoginOk", host));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (AuthenticationException) { return new CredentialTestResult(false, Loc.Get("Cfg.ImapLoginRefused")); }
        catch (Exception ex)
        {
            // The exception text of MailKit never contains the password; still only the first line goes out.
            var text = (ex.InnerException ?? ex).Message.Split('\n')[0].Trim();
            return new CredentialTestResult(false, Loc.Format("Cfg.ImapFailed", $"{host}:{port}", text));
        }
    }
}
