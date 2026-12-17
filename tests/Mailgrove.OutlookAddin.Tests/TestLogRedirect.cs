using System;
using System.IO;

namespace System.Runtime.CompilerServices
{
    // net48 has no ModuleInitializerAttribute; the compiler only needs a type of this name.
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class ModuleInitializerAttribute : Attribute { }
}

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>
    /// Tests that create the real <see cref="Connect"/> (parameterless constructor) must not write into the user's add-in log:
    /// it is what the Outlook restart check reads. The redirect is set before any test runs.
    /// </summary>
    internal static class TestLogRedirect
    {
        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static void Init()
        {
            Environment.SetEnvironmentVariable(FileLog.PathVariable, Path.Combine(Path.GetTempPath(), "mailgrove-addin-tests.log"));
        }
    }

    public class TestLogRedirectTests
    {
        [Xunit.Fact]
        public void The_default_log_of_the_real_connect_goes_to_a_temp_file_during_tests()
        {
            var log = FileLog.CreateDefault();
            log.Info("probe");
            Xunit.Assert.True(File.Exists(Path.Combine(Path.GetTempPath(), "mailgrove-addin-tests.log")));
            Xunit.Assert.DoesNotContain(@"\Mailgrove\logs\", Environment.GetEnvironmentVariable(FileLog.PathVariable));
        }
    }
}
