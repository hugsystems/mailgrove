using System;
using System.Linq;
using Mailgrove.Links;
using Xunit;

namespace Mailgrove.Links.Tests
{
    public class SearchLinkTests
    {
        [Fact]
        public void Build_uses_scheme_and_known_parameters_only()
        {
            var url = SearchLinks.Build(new SearchLink { Query = "rechnung", From = "a@b.example", Subject = "Hallo", Account = "acc1", MessageId = "<id@x>" });
            Assert.StartsWith(AppIdentity.ProtocolScheme + "://search?", url);
            Assert.Contains("q=rechnung", url);
            Assert.Contains("from=a%40b.example", url);
            Assert.Contains("subject=Hallo", url);
            Assert.Contains("account=acc1", url);
            Assert.Contains("messageId=%3Cid%40x%3E", url);
        }

        [Fact]
        public void Build_skips_empty_values()
        {
            var url = SearchLinks.Build(new SearchLink { Query = "x", From = "  ", Subject = null });
            Assert.Equal(AppIdentity.ProtocolScheme + "://search?q=x", url);
        }

        [Fact]
        public void Build_open_has_no_query()
        {
            Assert.Equal(AppIdentity.ProtocolScheme + "://open", SearchLinks.BuildOpen());
            Assert.True(SearchLinks.TryParse(SearchLinks.BuildOpen(), out var l));
            Assert.True(l!.IsEmpty);
        }

        [Theory]
        [InlineData("Müller & Söhne \"Rechnung\" 100% + mehr")]
        [InlineData("äöüß ÄÖÜ €")]
        [InlineData("a=b&c=d?e#f/g\\h")]
        [InlineData("emoji 😀 test")]
        [InlineData("日本語のメール")]
        public void Roundtrip_preserves_special_characters(string text)
        {
            var url = SearchLinks.Build(new SearchLink { Query = text, Subject = text, From = "x@y.example" });
            Assert.DoesNotContain("\"", url);
            Assert.DoesNotContain(" ", url);
            Assert.Equal(1, url.Count(c => c == '?'));
            Assert.True(SearchLinks.TryParse(url, out var link));
            Assert.Equal(text, link!.Query);
            Assert.Equal(text, link.Subject);
            Assert.Equal("x@y.example", link.From);
        }

        [Fact]
        public void Build_never_exceeds_max_length_and_shortens_sensibly()
        {
            var big = new string('ä', 5000);
            var url = SearchLinks.Build(new SearchLink { Query = big, Subject = big, From = "a@b.example", MessageId = "<m@x>" });
            Assert.True(url.Length <= SearchLinks.MaxLength, "length " + url.Length);
            Assert.True(SearchLinks.TryParse(url, out var link));
            Assert.Equal("a@b.example", link!.From);
            Assert.Equal("<m@x>", link.MessageId);
            Assert.False(string.IsNullOrEmpty(link.Query));
            Assert.All(link.Query!.ToCharArray(), c => Assert.Equal('ä', c));
        }

        [Fact]
        public void Build_does_not_split_surrogate_pairs_when_shortening()
        {
            var big = string.Concat(Enumerable.Repeat("😀", 3000));
            var url = SearchLinks.Build(new SearchLink { Query = big });
            Assert.True(url.Length <= SearchLinks.MaxLength);
            Assert.True(SearchLinks.TryParse(url, out var link));
            Assert.False(string.IsNullOrEmpty(link!.Query));
            Assert.All(link.Query!.Where(char.IsSurrogate).Select((c, i) => (c, i)), t => Assert.Equal(t.i % 2 == 0, char.IsHighSurrogate(t.c)));
            Assert.Equal(0, link.Query!.Length % 2);
        }

        [Fact]
        public void Build_strips_control_characters_and_lone_surrogates()
        {
            var url = SearchLinks.Build(new SearchLink { Query = "a\r\nb\u0000c\ud800d" });
            Assert.True(SearchLinks.TryParse(url, out var link));
            Assert.Equal("a b c d".Replace(" ", ""), link!.Query!.Replace(" ", ""));
            Assert.DoesNotContain("%0D", url);
            Assert.DoesNotContain("%0A", url);
            Assert.DoesNotContain("%00", url);
        }

        [Fact]
        public void Parse_accepts_plus_as_space_and_ignores_unknown_parameters()
        {
            Assert.True(SearchLinks.TryParse("mailgrove://search?q=a+b&evil=%3Bdrop&x=1&from=a%40b.example", out var l));
            Assert.Equal("a b", l!.Query);
            Assert.Equal("a@b.example", l.From);
        }

        [Fact]
        public void Parse_is_case_insensitive_for_scheme_and_host_and_takes_first_duplicate()
        {
            Assert.True(SearchLinks.TryParse("Mailgrove://SEARCH/?q=eins&q=zwei", out var l));
            Assert.Equal("eins", l!.Query);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("http://search?q=x")]
        [InlineData("javascript:alert(1)")]
        [InlineData("mailgrove://other?q=x")]
        [InlineData("mailgrove:search?q=x")]
        [InlineData("mailgrove://search?q=%ZZ")]
        [InlineData("mailgrove://search?q=%C3")]
        [InlineData("mailgrove://search?q=%FF%FE")]
        [InlineData("mailgrove://search?q=a%00b")]
        [InlineData("mailgrove://search?q=a\"b")]
        [InlineData("mailgrove://search?q=a b")]
        [InlineData("mailgrove://search?q=a\nb")]
        public void Parse_rejects_invalid_input(string? url)
        {
            Assert.False(SearchLinks.TryParse(url, out var l));
            Assert.Null(l);
        }

        [Fact]
        public void Parse_rejects_links_over_max_length()
        {
            var url = "mailgrove://search?q=" + new string('a', SearchLinks.MaxLength);
            Assert.False(SearchLinks.TryParse(url, out _));
        }

        [Fact]
        public void Parse_trims_whitespace_around_url_and_limits_field_lengths()
        {
            Assert.True(SearchLinks.TryParse("  mailgrove://search?q=" + new string('a', 1500) + "  ", out var l));
            Assert.Equal(SearchLinks.MaxQueryLength, l!.Query!.Length);
        }

        [Fact]
        public void ToSearchText_wraps_values_as_quoted_terms()
        {
            var text = SearchLinks.ToSearchText(new SearchLink { Query = "rechnung", From = "a@b.example", Subject = "Hallo Welt" });
            Assert.Equal("from:\"a@b.example\" subject:\"Hallo Welt\" rechnung", text);
        }

        [Theory]
        [InlineData("x\" OR subject:\"geheim")]
        [InlineData("a\" NEAR(b c) \"")]
        [InlineData("\"; DROP TABLE mails; --")]
        public void ToSearchText_cannot_break_out_of_quoted_value(string hostile)
        {
            var text = SearchLinks.ToSearchText(new SearchLink { From = hostile, Subject = hostile });
            // every quote that remains must be one of the four delimiters we wrote ourselves
            Assert.Equal(4, text.Count(c => c == '"'));
            Assert.StartsWith("from:\"", text);
            Assert.Contains("\" subject:\"", text);
            Assert.EndsWith("\"", text);
        }

        [Fact]
        public void Injection_attempts_survive_roundtrip_as_plain_values()
        {
            var hostile = "';--\"; DROP TABLE x; <script>alert(1)</script> $(calc) %1 %22";
            var url = SearchLinks.Build(new SearchLink { Query = hostile, From = hostile, Account = hostile });
            Assert.DoesNotContain("<", url);
            Assert.DoesNotContain("\"", url);
            Assert.DoesNotContain(" ", url);
            Assert.True(SearchLinks.TryParse(url, out var l));
            Assert.Equal(hostile, l!.Query);
            Assert.Equal(hostile, l.From);
            Assert.Equal(hostile, l.Account);
        }
    }
}
