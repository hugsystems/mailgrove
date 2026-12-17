using Mailgrove.Agent.Cli;

namespace Mailgrove.Cli.Tests;

/// <summary>Structural guarantee behind "never log passwords": no option of any command takes a secret as its value.</summary>
public sealed class NoSecretOptionTests
{
    [Fact]
    public void The_only_password_options_read_standard_input_or_name_an_environment_variable()
    {
        var found = new List<string>();
        foreach (var c in CliRegistry.All)
            foreach (var o in c.Options.Concat(CliArgs.Global))
            {
                var n = o.Name.ToLowerInvariant();
                if (!(n.Contains("pass") || n.Contains("secret") || n.Contains("token"))) continue;
                found.Add(c.Path + " --" + o.Name);
                Assert.True(o.Name is "password-stdin" && !o.Valued || o.Name is "password-env" && o.ValueName == "NAME",
                    $"'{c.Path}' has --{o.Name} (value '{o.ValueName}'): an option that could take a secret as its value");
            }
        Assert.NotEmpty(found);   // the scan found the password options at all
    }
}
