namespace Mailgrove.Updates;

/// <summary>Creates the update client. A test can set <see cref="Override"/> so no command ever reaches the network.</summary>
public static class UpdateClientFactory
{
    public static Func<IUpdateClient>? Override { get; set; }

    public static IUpdateClient Create() => Override?.Invoke() ?? new VelopackUpdateClient();
}
