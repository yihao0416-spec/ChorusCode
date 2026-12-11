using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

public interface IAgentDriver
{
    AgentDriverType DriverType { get; }
    IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request);
}
