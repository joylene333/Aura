using FlowDesk.Contracts;

namespace FlowDesk.Agent;

/// <summary>
/// A way to reach the person who asked for the task, typically the web app's chat. Hosts whose
/// connection can carry questions pass one to <see cref="ComputerUseAgent.RunAsync"/>.
/// </summary>
public interface IUserInteraction
{
    /// <summary>Sends the request and waits for the reply. Cancelled when the task stops.</summary>
    Task<UserInputReply> AskAsync(UserInputRequest request, CancellationToken cancellationToken);
}
