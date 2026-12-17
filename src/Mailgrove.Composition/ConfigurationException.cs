namespace Mailgrove.Composition;

/// <summary>Machine-readable reasons of a refused configuration change (used by the CLI).</summary>
public static class ConfigurationCodes
{
    public const string Invalid = "invalid";
    public const string NotFound = "not-found";
    public const string Exists = "exists";
    public const string Blocked = "blocked";
    public const string ConfirmationRequired = "confirmation-required";
}

/// <summary>A configuration change that is refused. <see cref="Code"/> is one of <see cref="ConfigurationCodes"/>; the message is localized.</summary>
public sealed class ConfigurationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
