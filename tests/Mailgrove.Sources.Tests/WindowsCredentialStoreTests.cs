using Mailgrove.Sources.Credentials;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>Uses the real Windows Credential Manager with unique, throw-away targets that are deleted afterwards.</summary>
public sealed class WindowsCredentialStoreTests : IDisposable
{
    private readonly WindowsCredentialStore _store = new();
    private readonly List<string> _targets = new();

    private string NewTarget()
    {
        var t = "Mailgrove.Test." + Guid.NewGuid().ToString("N");
        _targets.Add(t);
        return t;
    }

    public void Dispose()
    {
        foreach (var t in _targets)
            _store.Delete(t);
    }

    [Fact]
    public void WriteThenRead_ReturnsUserAndSecret()
    {
        var target = NewTarget();
        _store.Write(target, "user@example.test", "pässwörd-Ünïcode-€");

        var read = _store.Read(target);

        Assert.NotNull(read);
        Assert.Equal("user@example.test", read.Value.User);
        Assert.Equal("pässwörd-Ünïcode-€", read.Value.Secret);
    }

    [Fact]
    public void Write_Overwrites()
    {
        var target = NewTarget();
        _store.Write(target, "u1", "s1");
        _store.Write(target, "u2", "s2");
        Assert.Equal(("u2", "s2"), _store.Read(target));
    }

    [Fact]
    public void Read_Unknown_ReturnsNull() =>
        Assert.Null(_store.Read("Mailgrove.Test.DoesNotExist." + Guid.NewGuid().ToString("N")));

    [Fact]
    public void Delete_RemovesEntry_AndIsIdempotent()
    {
        var target = NewTarget();
        _store.Write(target, "u", "s");
        _store.Delete(target);
        Assert.Null(_store.Read(target));
        _store.Delete(target);   // already gone: no exception
    }

    [Fact]
    public void EmptySecret_IsSupported()
    {
        var target = NewTarget();
        _store.Write(target, "u", "");
        Assert.Equal(("u", ""), _store.Read(target));
    }

    [Fact]
    public void TooLongSecret_IsRejectedBeforeAnyWrite()
    {
        var target = NewTarget();
        Assert.Throws<ArgumentException>(() => _store.Write(target, "u", new string('x', 2000)));
        Assert.Null(_store.Read(target));
    }

    [Fact]
    public void EmptyTarget_IsRejected() => Assert.Throws<ArgumentException>(() => _store.Read(" "));
}
