using System;
using System.IO;
using System.Globalization;
using Mailgrove.Localization;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    [Collection(ProcessWideCollection.Name), RestoresLanguage]
    public class AddinLanguageTests
    {
        private static string Settings(string json)
        {
            var path = Path.Combine(Path.GetTempPath(), "mg-lang-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, json);
            return path;
        }

        [Theory]
        [InlineData("{ \"ui\": { \"language\": \"de\" } }", "de")]
        [InlineData("{ \"ui\": { \"language\": \"en\" }, \"other\": 1 }", "en")]
        [InlineData("{ \"ui\": { \"language\": \"system\" } }", "system")]
        [InlineData("{ \"ui\": { \"language\": \"xx\" } }", "system")]
        [InlineData("{ \"accounts\": [] }", "system")]
        [InlineData("not json at all", "system")]
        public void The_setting_is_read_from_settings_json(string json, string expected)
        {
            Assert.Equal(expected, AddinLanguage.ReadSetting(Settings(json)));
        }

        [Fact]
        public void A_missing_settings_file_means_system()
        {
            Assert.Equal("system", AddinLanguage.ReadSetting(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid() + ".json")));
        }

        [Fact]
        public void The_setting_wins_over_the_office_language_and_system_follows_office()
        {
            var office = new FakeOffice(1031);   // German
            try
            {
                AddinLanguage.Apply(office, Settings("{ \"ui\": { \"language\": \"en\" } }"));
                Assert.False(Loc.IsGerman);
                AddinLanguage.Apply(office, Settings("{ \"accounts\": [] }"));
                Assert.True(Loc.IsGerman);
                AddinLanguage.Apply(new FakeOffice(1033), Settings("{ \"accounts\": [] }"));
                Assert.False(Loc.IsGerman);
            }
            finally { Loc.Apply("en", CultureInfo.GetCultureInfo("en-US")); }
        }

        [Fact]
        public void An_application_that_does_not_answer_keeps_the_default_and_never_throws()
        {
            AddinLanguage.Apply(new object(), Settings("{}"));
            Assert.Null(AddinLanguage.OfficeCulture(new object()));
            Assert.Null(AddinLanguage.OfficeCulture(null));
        }

        public sealed class FakeOffice
        {
            public FakeOffice(int lcid) { LanguageSettings = new Settings_(lcid); }
            public Settings_ LanguageSettings { get; }
            public sealed class Settings_
            {
                private readonly int _lcid;
                public Settings_(int lcid) { _lcid = lcid; }
                public int LanguageID(int kind) { return _lcid; }
            }
        }
    }
}
