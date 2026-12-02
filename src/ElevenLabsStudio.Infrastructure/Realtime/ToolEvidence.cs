using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElevenLabsStudio.Infrastructure.Realtime;

public static class ToolEvidence
{
	internal static JsonObject Project(string source, JsonObject tool)
	{
		var evidence = new JsonObject { ["type"] = "tool_event", ["source_event"] = source };
		foreach (var key in new[] { "tool_call_id", "tool_name", "tool_type", "event_id", "expects_response", "is_called", "is_error", "is_blocked", "truncated" })
			if (tool[key] is JsonValue value)
				evidence[key] = value.DeepClone();
		if ((TextProtocol.StringValue(tool, "state") ?? TextProtocol.StringValue(tool, "status")) is { } status)
			evidence["status"] = status;
		if (source == "agent_tool_response_full_payload"
			&& TextProtocol.StringValue(tool, "full_tool_result") is string json
			&& ProjectResult(json) is { } result)
			evidence["result"] = result;
		return evidence;
	}

	private static JsonObject? ProjectResult(string json)
	{
		JsonObject? body;
		try
		{
			body = JsonNode.Parse(json) as JsonObject;
		}
		catch (JsonException)
		{
			return null;
		}
		return ProjectResult(body);
	}

	public static JsonObject? ProjectResult(JsonObject? body)
	{
		if (body is null)
			return null;

		var safe = new JsonObject();
		foreach (var key in new[] { "ticket_id", "ticket_number", "result_type", "status" })
		{
			if (body[key] is JsonValue value && value.TryGetValue<long>(out var number))
				safe[key] = number;
			else if (TextProtocol.StringValue(body, key) is { Length: > 0 and <= 64 } token
				&& token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
				safe[key] = token;
		}
		if (body["success"] is JsonValue success && success.TryGetValue<bool>(out var flag))
			safe["success"] = flag;
		if (TextProtocol.StringValue(body, "transfer_number") is string phone)
		{
			var digits = new string(phone.Where(char.IsAsciiDigit).ToArray());
			if (digits.Length >= 7)
				safe["transfer_number"] = "***" + digits[^4..];
			else if (phone == "***" + digits && digits.Length == 4)
				safe["transfer_number"] = phone;
		}
		return safe.Count > 0 ? safe : null;
	}
}

