using Mailgrove.Engine;

namespace Mailgrove.AgentTests;

/// <summary>
/// (Part of the CLI tests and of the end-to-end tests.) The run lock of the agent is one for the whole PC, whatever the data folder is. Two test runs that start real agents at the same time therefore get in each other's way ("already in
/// progress"). They take turns: a test run waits here until the other one has ended. An archive run of the user's own Mailgrove is not covered by this.
/// </summary>
public sealed class AgentTestTurn : IDisposable
{
    private readonly SingleInstance _turn;

    public AgentTestTurn()
    {
        SingleInstance? turn;
        while ((turn = SingleInstance.TryAcquire(@"Global\Mailgrove.Tests.Agent")) is null) Thread.Sleep(500);
        _turn = turn;
    }

    public void Dispose() => _turn.Dispose();
}
