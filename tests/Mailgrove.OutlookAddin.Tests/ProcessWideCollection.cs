using System.Reflection;
using Xunit;
using Xunit.Sdk;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>
    /// For tests that need something the process or the desktop has only once. They run one after another, after all parallel tests:
    /// <list type="bullet">
    /// <item>the active window: every class that shows a window belongs here. A window that another test activates takes the keyboard focus away in the middle of a test;</item>
    /// <item>the language of the process (<c>Loc.Apply</c>, also through <c>OnConnection</c>): such classes carry <see cref="RestoresLanguageAttribute"/> too;</item>
    /// <item>the GDI, USER and kernel handles of the process, when a test counts them.</item>
    /// </list>
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class ProcessWideCollection
    {
        public const string Name = "Process-wide state";
    }

    /// <summary>Sets the process back to English after each test, whatever language the test or the settings of this PC have applied.</summary>
    public sealed class RestoresLanguageAttribute : BeforeAfterTestAttribute
    {
        public override void After(MethodInfo methodUnderTest) { TestLanguage.Init(); }
    }
}
