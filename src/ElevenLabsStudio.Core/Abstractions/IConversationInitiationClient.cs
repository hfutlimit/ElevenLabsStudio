namespace ElevenLabsStudio.Core.Abstractions;

public interface IConversationInitiationClient
{
	Task<IReadOnlyDictionary<string, object?>> FetchAsync(
		string agentId, string callerNumber, CancellationToken ct, string? calledNumber = null);
}
