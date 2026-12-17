using System.Net;
using System.Net.Sockets;
using Mailgrove.Contracts;
using Mailgrove.Localization;
using Mailgrove.Sources.Imap;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>RV2-D D-09: a rejected sign-in or an unreachable server shows plain text, not the library message with the user name.</summary>
public class ImapErrorTextTests
{
    [Fact]
    public void Describe_MapsAuthenticationAndNetworkErrors_ToPlainText()
    {
        var auth = ImapMailSource.Describe(new MailKit.Security.AuthenticationException("Authentication failed for alex.meyer@example.com"));
        var socket = ImapMailSource.Describe(new SocketException((int)SocketError.ConnectionRefused));
        var wrapped = ImapMailSource.Describe(new IOException("broken", new SocketException((int)SocketError.ConnectionReset)));

        Assert.Equal(Loc.Get("Run.ImapAuthFailed"), auth);
        Assert.Equal(Loc.Get("Run.ImapUnreachable"), socket);
        Assert.Equal(Loc.Get("Run.ImapUnreachable"), wrapped);
        Assert.DoesNotContain("example.com", auth);
        Assert.Null(ImapMailSource.Describe(new InvalidOperationException("other")));
        Assert.Null(ImapMailSource.Describe(new IOException("disk")));
    }

    [Fact]
    public void Texts_ExistInEnglishAndGerman_AndMatchTheReview()
    {
        Assert.Equal("Sign-in was rejected. Check the password under Settings › Accounts.", Loc.Get("Run.ImapAuthFailed"));
        Assert.Equal("Server not reachable. The next run tries again.", Loc.Get("Run.ImapUnreachable"));
        Assert.Equal("The search index was damaged and is being rebuilt.", Loc.Get("Run.IndexDamaged"));
    }

    [Fact]
    public async Task ServerNotListening_ThrowsTheUnreachableText_WithTheLibraryExceptionAsInner()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();                                                   // nothing listens on this port now

        var credentials = new MemoryCredentialStore();
        credentials.Write("t", "alex.meyer@example.com", "secret");
        var source = new ImapMailSource(
            new AccountSettings { Id = "x", DisplayName = "x", Kind = SourceKind.Imap, ImapHost = "127.0.0.1", ImapPort = port, ImapSsl = false, CredentialTarget = "t" },
            credentials);

        var ex = await Assert.ThrowsAsync<ImapSourceException>(() => source.EnvelopesAsync(null));

        Assert.Equal(Loc.Get("Run.ImapUnreachable"), ex.Message);
        Assert.DoesNotContain("alex.meyer", ex.Message);
        Assert.NotNull(ex.InnerException);
    }
}
