using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

/// <summary>C-01: reading pane without a WebView2 runtime shows the plain text instead of crashing.</summary>
public class ReadingPaneFallbackTests
{
    private static ReadingPaneViewModel NewVm() => new(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());

    [Theory]
    [InlineData("120.0.2210.91", true)]
    [InlineData(" 99.1.2.3 ", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("not-a-version", false)]
    public void Installed_version_strings_are_told_apart(string? pv, bool expected) =>
        Assert.Equal(expected, WebViewRuntimeCheck.IsInstalledVersion(pv));

    [Fact]
    public void Runtime_is_available_when_any_registry_hive_has_a_version()
    {
        var calledApi = false;
        Assert.True(WebViewRuntimeCheck.IsAvailable([null, "0.0.0.0", "130.0.1.1"], () => { calledApi = true; return null; }));
        Assert.False(calledApi);   // the registry answer is enough
    }

    [Fact]
    public void Runtime_falls_back_to_the_api_and_treats_exceptions_as_missing()
    {
        Assert.True(WebViewRuntimeCheck.IsAvailable([null, null, null], () => "131.0.0.0"));
        Assert.False(WebViewRuntimeCheck.IsAvailable([null, null, null], () => null));
        Assert.False(WebViewRuntimeCheck.IsAvailable([null, null, null], () => throw new InvalidOperationException("WebView2 runtime not found")));
    }

    [Fact]
    public void Html_is_converted_to_text_without_markup_scripts_or_styles()
    {
        const string html = "<html><head><title>x</title><style>p{color:red}</style></head><body><p>Hello&nbsp;<b>world</b> &amp; co</p>" +
                            "<script>alert(1)</script><div>Line two<br>Line three</div><ul><li>a</li><li>b</li></ul></body></html>";
        var text = ReadingPaneViewModel.HtmlToText(html);
        Assert.DoesNotContain("<", text);
        Assert.DoesNotContain("alert", text);
        Assert.DoesNotContain("color:red", text);
        Assert.Contains("world & co", text);
        Assert.Contains("Line two\nLine three", text);
        Assert.Contains("a\nb", text);
    }

    [Fact]
    public void Plain_text_prefers_the_text_body_and_is_limited()
    {
        var envelope = FakeData.All[0].Message.Envelope;
        var withText = new ParsedMessage { Envelope = envelope, TextBody = "plain body", HtmlBody = "<p>html body</p>" };
        Assert.Equal("plain body", ReadingPaneViewModel.BuildPlainText(withText, "<p>html body</p>"));

        var htmlOnly = new ParsedMessage { Envelope = envelope, TextBody = "  ", HtmlBody = "<p>html body</p>" };
        Assert.Equal("html body", ReadingPaneViewModel.BuildPlainText(htmlOnly, "<p>html body</p>"));

        var huge = new ParsedMessage { Envelope = envelope, TextBody = new string('x', ReadingPaneViewModel.PlainTextLimit + 5) };
        Assert.Equal(ReadingPaneViewModel.PlainTextLimit, ReadingPaneViewModel.BuildPlainText(huge, "").Length);
    }

    [Fact]
    public async Task Switching_to_text_only_with_a_mail_selected_fills_the_plain_text_and_hides_the_remote_bar()
    {
        var vm = NewVm();
        var mail = FakeData.All[0];
        await vm.LoadAsync(new MessageListItem(new SearchHit(mail.Message, "", 0)));
        Assert.Equal("", vm.PlainText);                       // WebView mode: the HTML view is used

        await vm.EnterTextOnlyAsync("notice");

        Assert.True(vm.TextOnly);
        Assert.Equal("notice", vm.TextOnlyNotice);
        Assert.False(string.IsNullOrWhiteSpace(vm.PlainText));
        Assert.Equal(mail.Body.Trim(), vm.PlainText.Trim());
        Assert.False(vm.ShowRemoteBlockedInfo);
    }

    [Fact]
    public async Task Text_only_without_a_selected_mail_does_not_throw()
    {
        var vm = NewVm();
        await vm.EnterTextOnlyAsync("notice");
        Assert.True(vm.TextOnly);
        Assert.Equal("", vm.PlainText);
    }
}
