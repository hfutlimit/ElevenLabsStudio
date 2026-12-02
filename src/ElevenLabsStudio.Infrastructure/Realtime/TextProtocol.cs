using System.Text.Json.Nodes;

namespace ElevenLabsStudio.Infrastructure.Realtime;

/// <summary>Processes ordered server frames and caller submissions on the session's single event loop.</summary>
public sealed class TextProtocol(bool callerFirst)
{
	private sealed class Response(string id, int observedTurn)
	{
		public string Id { get; } = id;
		public int ObservedTurn { get; } = observedTurn;
		public long? EventId;
		public int? Turn;
		public JsonArray? Inputs;
		public string? FullText;
		public string? CorrectedText;
		public readonly System.Text.StringBuilder Parts = new();
		public bool StreamStarted;
		public bool StreamStopped;
		public int? PublishedSeq;
		public bool Flushed;
	}

	private readonly Dictionary<string, Response> _responses = new(StringComparer.Ordinal);
	private readonly Dictionary<string, int> _inputTurns = new(StringComparer.Ordinal);
	private readonly HashSet<long> _completed = [];
	private readonly HashSet<long> _completedDuringTool = [];
	private readonly HashSet<string> _pendingTools = new(StringComparer.Ordinal);
	private readonly HashSet<string> _finishedTools = new(StringComparer.Ordinal);
	private bool _ready;
	private bool _waiting;
	private bool _ended;
	private int _turn;
	private int _seq;
	private int? _latestAgentSeq;
	private int? _latestOriginalSeq;
	private bool _replyFinished = callerFirst;

	public bool CanSay { get; private set; }

	public JsonObject BeginCallerMessage(string inputId, int turn, string text)
	{
		if (!CanSay || turn != _turn + 1 || !_inputTurns.TryAdd(inputId, turn))
			throw new InvalidOperationException("Caller input is not eligible for this turn.");

		_turn = turn;
		CanSay = false;
		_replyFinished = false;
		var message = new JsonObject
		{
			["type"] = "message", ["speaker"] = "caller", ["seq"] = ++_seq,
			["turn"] = turn, ["input_id"] = inputId, ["text"] = text
		};
		if (_latestAgentSeq is int basedOn)
			message["based_on_seq"] = basedOn;
		return message;
	}

	public IEnumerable<JsonObject> Accept(JsonObject frame)
	{
		var output = new List<JsonObject>();
		if (_ended)
			return output;
		var type = StringValue(frame, "type");
		switch (type)
		{
			case "conversation_initiation_metadata":
				if (!_ready && frame["conversation_initiation_metadata_event"] is JsonObject metadata
					&& StringValue(metadata, "conversation_id") is { Length: > 0 } conversationId)
				{
					_ready = true;
					var ready = new JsonObject { ["type"] = "ready", ["conversation_id"] = conversationId };
					var observed = new JsonObject();
					foreach (var key in new[] { "agent_id", "branch_id", "version_id", "environment" })
						if (StringValue(metadata, key) is { Length: > 0 } value)
							observed[key] = value;
					if (observed.Count > 0)
						ready["observed"] = observed;
					output.Add(ready);
				}
				break;
			case "queue_status":
				var status = StringValue(frame["queue_status_event"] as JsonObject, "status");
				if (status is "waiting" or "admitted" or "timed_out")
				{
					_waiting = status == "waiting";
					output.Add(new JsonObject { ["type"] = "queue", ["status"] = status });
					if (status == "timed_out")
						End("queue_timeout", output);
				}
				break;
			case "agent_response":
				if (frame["agent_response_event"] is JsonObject agent && GetResponse(agent) is { } response
					&& StringValue(agent, "agent_response") is string full && Number(agent, "event_id") is long eventId)
				{
					var streamedTextChanged = response.PublishedSeq.HasValue && response.FullText is null
						&& response.CorrectedText is null && !response.Parts.Equals(full.AsSpan());
					response.EventId = eventId;
					response.FullText = full;
					response.Inputs = agent["in_response_to_ids"] as JsonArray;
					response.Turn = ResolveTurn(response);
					if (streamedTextChanged)
						PublishCorrection(response, output);
				}
				break;
			case "agent_chat_response_part":
				if (frame["text_response_part"] is JsonObject part && GetResponse(part) is { } partial)
				{
					partial.EventId ??= Number(part, "event_id");
					if (partial.ObservedTurn == 0 && partial.FullText is null)
						partial.Turn = 0;
					switch (StringValue(part, "type"))
					{
						case "start":
							partial.StreamStarted = true;
							break;
						case "delta":
							partial.Parts.Append(StringValue(part, "text"));
							break;
						case "stop":
							partial.StreamStopped = true;
							break;
					}
				}
				break;
			case "agent_response_complete":
				if (Number(frame["agent_response_complete_event"] as JsonObject, "event_id") is long completeId
					&& _completed.Add(completeId) && _pendingTools.Count > 0)
					_completedDuringTool.Add(completeId);
				break;
			case "agent_response_correction":
				if (frame["agent_response_correction_event"] is JsonObject correction)
					Correct(correction, output);
				break;
			case "agent_tool_request" or "client_tool_call" or "mcp_tool_call" or "agent_tool_response" or "agent_tool_response_full_payload":
				if (frame[type] is JsonObject tool)
					AcceptTool(type, tool, output);
				break;
			case "client_error":
				End("platform_error", output);
				break;
			case "transport_closed":
				var code = Number(frame, "code");
				var detail = StringValue(frame, "detail");
				var closed = new JsonObject
				{
					["type"] = "transport_close", ["code"] = (int?)code, ["detail"] = detail
				};
				if (detail == "staging_environment_not_found")
					closed["recovery"] = "Remove the environment override to use the selected agent and branch, or specify an existing ElevenLabs environment.";
				output.Add(closed);
				End(code == 4300 ? "queue_timeout" : "disconnected_unknown", output);
				break;
		}

		if (_ready && !_ended)
			PublishCompleted(output);
		var eligible = _ready && !_ended && !_waiting && _pendingTools.Count == 0
			&& _replyFinished
			&& !_responses.Values.Any(IsUnfinishedForTurn);
		if (eligible && !CanSay)
			output.Add(new JsonObject { ["type"] = "turn_ready", ["turn"] = _turn });
		CanSay = eligible;
		return output;
	}

	private static bool EmptyStream(Response response) => response.StreamStarted && response.StreamStopped
		&& response.Parts.Length == 0 && response.FullText is null && response.CorrectedText is null;

	private bool IsUnfinishedForTurn(Response response)
	{
		if (response.PublishedSeq.HasValue || EmptyStream(response))
			return false;
		if (response.Turn.HasValue)
			return response.Turn == _turn;
		// A stream carries no input IDs until the full response commits it.
		return response.ObservedTurn == _turn && response.Inputs is not { Count: > 0 };
	}

	private Response? GetResponse(JsonObject body)
	{
		if (StringValue(body, "response_id") is not { Length: > 0 } id)
			return null;
		if (!_responses.TryGetValue(id, out var response))
			_responses[id] = response = new Response(id, _turn);
		return response;
	}

	private int? ResolveTurn(Response response)
	{
		if (response.Inputs is not { Count: > 0 } inputs)
			return response.ObservedTurn == 0 ? 0 : null;
		int? turn = null;
		foreach (var input in inputs)
		{
			if (input is not JsonValue value || !value.TryGetValue<string>(out var id)
				|| !_inputTurns.TryGetValue(id, out var matched) || (turn.HasValue && matched != turn))
				return null;
			turn = matched;
		}
		return turn;
	}

	private void PublishCompleted(List<JsonObject> output)
	{
		foreach (var response in _responses.Values)
		{
			bool committedStream = response.StreamStarted && response.StreamStopped && !string.IsNullOrEmpty(response.FullText);
			if (response.PublishedSeq.HasValue || response.EventId is not long eventId || (!committedStream && !_completed.Contains(eventId))
				|| response.Turn is not int turn
				|| (response.FullText is null && !(response.StreamStarted && response.StreamStopped && response.Parts.Length > 0)))
				continue;
			var message = ResponseEvidence(response, "message");
			message["speaker"] = "agent";
			message["seq"] = ++_seq;
			response.PublishedSeq = _seq;
			if (turn == _turn)
			{
				_latestAgentSeq = _latestOriginalSeq = _seq;
				_replyFinished = _pendingTools.Count == 0 && !_completedDuringTool.Contains(eventId);
			}
			output.Add(message);
		}
	}

	private void Correct(JsonObject body, List<JsonObject> output)
	{
		if (GetResponse(body) is not { } response || StringValue(body, "corrected_agent_response") is not string text
			|| text == (response.CorrectedText ?? response.FullText))
			return;
		response.EventId ??= Number(body, "event_id");
		response.CorrectedText = text;
		PublishCorrection(response, output);
	}

	private void PublishCorrection(Response response, List<JsonObject> output)
	{
		if (response.PublishedSeq is not int originalSeq)
			return;
		var correction = ResponseEvidence(response, "correction");
		correction["seq"] = ++_seq;
		correction["replaces_seq"] = originalSeq;
		if (_latestOriginalSeq == originalSeq)
			_latestAgentSeq = _seq;
		output.Add(correction);
	}

	private void AcceptTool(string type, JsonObject tool, List<JsonObject> output)
	{
		var evidence = ToolEvidence.Project(type, tool);
		output.Add(evidence);
		if (StringValue(tool, "tool_call_id") is not string id)
			return;
		var expects = Boolean(tool, "expects_response");
		var status = StringValue(evidence, "status");
		if (type == "client_tool_call" && expects == true)
			End("client_tool_unavailable", output);
		else if (type == "mcp_tool_call" && status == "awaiting_approval")
			End("approval_unavailable", output);
		else if ((type == "agent_tool_request" && expects == true) || (type == "mcp_tool_call" && status == "loading"))
		{
			if (!_finishedTools.Contains(id) && _pendingTools.Add(id))
				_replyFinished = false;
		}
		else if (type is "agent_tool_response" or "agent_tool_response_full_payload" || (type == "mcp_tool_call" && status is "success" or "failure"))
		{
			_pendingTools.Remove(id);
			_finishedTools.Add(id);
			if (StringValue(tool, "tool_type") == "system" && StringValue(tool, "tool_name") == "end_call"
				&& status == "success" && Boolean(tool, "is_called") == true && Boolean(tool, "is_error") == false
				&& Boolean(tool, "is_blocked") != true)
				End("remote_end", output);
		}
	}

	private void End(string reason, List<JsonObject> output)
	{
		_ended = true;
		output.Add(new JsonObject { ["type"] = "ended", ["reason"] = reason, ["last_turn"] = _turn });
	}

	// Close descriptions can echo signed URLs and customer data. Only emit known categories.
	internal static string CloseDetail(long? code, string? description)
	{
		var reason = description?.ToLowerInvariant() ?? "";
		if (reason.Contains("environment 'staging' not found"))
			return "staging_environment_not_found";
		if (reason.Contains("override") && reason.Contains("text_only"))
			return "text_only_override_rejected";
		if (reason.Contains("override"))
			return "configuration_override_error";
		if (reason.Contains("dynamic variable") || reason.Contains("dynamic_variables"))
			return "dynamic_variable_error";
		if (reason.Contains("bad auth token") || reason.Contains("unauthorized") || reason.Contains("authentication"))
			return "authentication_error";
		return code switch
		{
			4300 => "queue_timeout",
			1000 => "normal_close",
			1008 => "policy_violation",
			1011 => "server_error",
			_ => "unspecified_close"
		};
	}

	public IEnumerable<JsonObject> FlushPending()
	{
		var output = new List<JsonObject>();
		foreach (var response in _responses.Values)
		{
			if (response.PublishedSeq.HasValue || response.Flushed || EmptyStream(response))
				continue;
			var evidence = ResponseEvidence(response, "response_observation");
			evidence["reason"] = response.FullText is null ? "missing_full_response"
				: response.Turn is null ? "unconfirmed_input" : "missing_completion";
			response.Flushed = true;
			output.Add(evidence);
		}
		return output;
	}

	private static JsonObject ResponseEvidence(Response response, string type)
	{
		var evidence = new JsonObject
		{
			["type"] = type, ["response_id"] = response.Id,
			["text"] = response.CorrectedText ?? response.FullText ?? response.Parts.ToString()
		};
		if (response.EventId.HasValue)
			evidence["event_id"] = response.EventId;
		if (response.Turn.HasValue)
			evidence["turn"] = response.Turn;
		if (response.Inputs is not null)
			evidence["in_response_to_ids"] = response.Inputs.DeepClone();
		return evidence;
	}

	internal static string? StringValue(JsonObject? obj, string key) =>
		obj?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

	private static bool? Boolean(JsonObject? obj, string key) =>
		obj?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

	private static long? Number(JsonObject? obj, string key)
	{
		if (obj?[key] is not JsonValue number)
			return null;
		if (number.TryGetValue<long>(out var value))
			return value;
		return number.TryGetValue<int>(out var small) ? small : null;
	}
}
