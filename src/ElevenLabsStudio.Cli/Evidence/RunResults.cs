using ElevenLabsStudio.Infrastructure.Testing;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElevenLabsStudio.Cli.Evidence;

public static class RunResults
{
	public static async Task<JsonObject> ReadAsync(string root, string runId,
		Func<string, CancellationToken, Task<JsonObject>> fetchDetail, CancellationToken ct)
	{
		var (snapshot, events, active) = await TestRunEvidence.ReadAsync(root, runId, ct);
		var ready = events.LastOrDefault(e => e["type"].Text() == "ready");
		var conversationId = ready?["conversation_id"].Text();
		var (remote, detail) = await FetchAsync(conversationId, fetchDetail, ct);
		var initiation = detail?["conversation_initiation_client_data"] as JsonObject;
		var rawVariables = initiation?["dynamic_variables"] as JsonObject;
		var redactRemote = SessionCase.CreateRedactor(rawVariables);
		var terminal = events.LastOrDefault(e => e["type"].Text() == "ended");
		var local = terminal is not null ? "complete" : active ? "running" : "interrupted";
		var end = EvidenceFields.Select(terminal, "reason", "last_turn", "utc", "queue_status", "detail", "source");
		end["source"] ??= "local";
		if (terminal is null) end["reason"] = local;
		var metadata = detail?["metadata"] as JsonObject;
		if (metadata?["termination_reason"].Text() is { } reason && !string.IsNullOrWhiteSpace(reason))
		{
			end["platform_reason"] = redactRemote(reason);
			end["platform_source"] = "conversation_detail.metadata.termination_reason";
		}
		var remoteRows = detail?["transcript"] as JsonArray;
		var toolEvents = ToolEvidence.Collect(events, remoteRows, end);
		EvidenceFields.ScrubContent(toolEvents, redactRemote);
		EvidenceFields.ScrubContent(end["platform_end_tool"], redactRemote);
		var tools = toolEvents.Count > 0 ? "recorded"
			: detail?["status"].Text() == "done" && ToolEvidence.HasCompleteEmptyHistory(remoteRows) ? "none_confirmed" : "unavailable";
		var (transcript, corrections) = TestRunEvidence.LocalTranscript(events);
		var remoteTranscript = RemoteTranscript(remoteRows);
		EvidenceFields.ScrubContent(remoteTranscript, redactRemote);
		var transcriptState = remote == "processing" && (transcript.Count > 0 || remoteTranscript.Count > 0)
			? "pending" : remoteRows is null || transcript.Count == 0 && remoteTranscript.Count == 0
				? "unavailable" : SameWords(transcript, remoteTranscript) ? "consistent" : "disagreement";
		var effective = ready?["effective"] as JsonObject ?? events.LastOrDefault(e => e["effective"] is JsonObject)?["effective"] as JsonObject ?? new();
		var received = EvidenceFields.Variables(rawVariables, false);
		EvidenceFields.ScrubContent(received, redactRemote);
		var relevant = new JsonObject();
		var comparisons = new JsonObject();
		foreach (var (key, value) in effective)
		{
			if (!received.TryGetPropertyValue(key, out var remoteValue))
			{
				comparisons[key] = "missing";
				continue;
			}
			relevant[key] = remoteValue?.DeepClone();
			comparisons[key] = IsRedacted(remoteValue.Text()) || IsRedacted(value?["value"].Text()) ? "redacted" :
				value is JsonObject entry && entry.ContainsKey("value") && JsonNode.DeepEquals(entry["value"], remoteValue)
					? "matched" : "mismatch";
		}
		var channel = new JsonObject();
		if (metadata?["text_only"] is JsonValue mode && mode.TryGetValue<bool>(out var textOnly)) channel["text_only"] = textOnly;
		channel["source_medium"] = new JsonArray((remoteRows?.OfType<JsonObject>() ?? [])
			.Select(row => row["source_medium"].Text()).OfType<string>().Distinct().Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
		EvidenceFields.ScrubContent(channel, redactRemote);
		var result = snapshot.DeepClone().AsObject();
		result["schema_version"] = 1;
		result["run_id"] = runId;
		result["conversation_id"] = conversationId;
		var target = Routing(snapshot["target"] as JsonObject, ready?["observed"] as JsonObject, detail);
		EvidenceFields.ScrubContent(target["detail_observed"], redactRemote);
		EvidenceFields.ScrubContent(target["observed"], redactRemote);
		result["target"] = target;
		result["effective"] = effective.DeepClone();
		result["remote_effective"] = relevant;
		result["effective_comparison"] = comparisons;
		result["channel_evidence"] = channel;
		result["end"] = end;
		result["evidence"] = new JsonObject { ["local"] = local, ["remote"] = remote, ["tools"] = tools, ["transcript"] = transcriptState };
		result["remote_status"] = remote is "available" or "processing" ? detail?["status"].Text() : null;
		result["transcript"] = transcript;
		result["remote_transcript"] = remoteTranscript;
		result["corrections"] = corrections;
		result["response_observations"] = EventsOfType(events, "response_observation");
		result["errors"] = EventsOfType(events, "error");
		var queues = EventsOfType(events, "queue");
		result["queue_events"] = queues;
		if (queues.LastOrDefault() is JsonObject lastQueue) end["queue_status"] = lastQueue["status"]?.DeepClone();
		result["local_queue_wait_secs"] = QueueWaitSeconds(queues, active && terminal is null ? DateTimeOffset.UtcNow :
			DateTimeOffset.TryParse(events.LastOrDefault()?["utc"].Text(), out var lastRecorded) ? lastRecorded : null);
		result["queue_wait_secs"] = metadata?["queue_wait_secs"] is JsonValue wait && wait.TryGetValue<double>(out var seconds) ? seconds : null;
		result["transport_close"] = events.LastOrDefault(e => e["type"].Text() == "transport_close")?.DeepClone();
		result["tool_events"] = toolEvents;
		if (TestRunHistory.ReadAssessment(Path.Combine(root, runId)) is { } assessment) result["assessment"] = assessment;
		EvidenceFields.ScrubContent(result);
		return result;
	}

	private static bool IsRedacted(string? text) => text is not null &&
		(text.Contains("[redacted]", StringComparison.OrdinalIgnoreCase) ||
			text.Trim().ToLowerInvariant() is "<redacted>" or "redacted" or "[hidden]" or "[secret]" ||
			text.Length > 0 && text.All(ch => ch == '*'));

	private static double? QueueWaitSeconds(JsonArray queues, DateTimeOffset? lastSeen)
	{
		if (queues.Count == 0) return null;
		TimeSpan total = TimeSpan.Zero;
		DateTimeOffset? start = null;
		foreach (var row in queues)
		{
			if (!DateTimeOffset.TryParse(row?["utc"].Text(), out var at)) continue;
			if (row?["status"].Text() == "waiting") start ??= at;
			else if (start is { } since && at >= since)
			{
				total += at - since;
				start = null;
			}
		}
		if (start is { } pending && lastSeen is { } end && end >= pending)
			total += end - pending;
		return total.TotalSeconds;
	}

	private static async Task<(string State, JsonObject? Detail)> FetchAsync(string? id,
		Func<string, CancellationToken, Task<JsonObject>> fetch, CancellationToken ct)
	{
		if (string.IsNullOrWhiteSpace(id)) return ("no_id", null);
		try
		{
			var detail = await fetch(id, ct);
			if (detail?["conversation_id"].Text() is not { } observed || observed != id) return ("read_failed", null);
			return detail["status"].Text() switch
			{
				"initiated" or "in-progress" or "processing" => ("processing", detail),
				"done" or "failed" => ("available", detail),
				_ => ("read_failed", detail)
			};
		}
		catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
		{
			return ("denied", null);
		}
		catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ("read_failed", null); }
		catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or
			InvalidDataException or FormatException or ArgumentException or UnauthorizedAccessException or TimeoutException)
		{
			return ("read_failed", null);
		}
	}

	private static JsonObject Routing(JsonObject? request, JsonObject? realtime, JsonObject? detail)
	{
		var requested = EvidenceFields.Target(request);
		var fromDetail = EvidenceFields.Target(detail);
		var fromReady = EvidenceFields.Target(realtime);
		var observed = fromDetail.DeepClone().AsObject();
		var mismatch = false;
		foreach (var (key, value) in fromReady)
		{
			if (string.IsNullOrWhiteSpace(value.Text())) continue;
			if (!string.IsNullOrWhiteSpace(observed[key].Text()) && !JsonNode.DeepEquals(value, observed[key])) mismatch = true;
			observed[key] ??= value!.DeepClone();
		}
		var verified = requested.Count > 0;
		foreach (var (key, expected) in requested)
		{
			if (string.IsNullOrWhiteSpace(observed[key].Text())) verified = false;
			else if (!JsonNode.DeepEquals(expected, observed[key])) mismatch = true;
		}
		observed["source"] = fromDetail.Count > 0 && fromReady.Count > 0 ? "conversation_detail_and_realtime"
			: fromDetail.Count > 0 ? "conversation_detail" : fromReady.Count > 0 ? "realtime" : null;
		return new JsonObject
		{
			["requested"] = requested, ["observed"] = observed, ["realtime_observed"] = fromReady, ["detail_observed"] = fromDetail,
			["verification"] = mismatch ? "mismatch" : verified ? "matched" : "unconfirmed", ["channel"] = "text_ws"
		};
	}

	private static JsonArray RemoteTranscript(JsonArray? rows)
	{
		var result = new JsonArray();
		if (rows is null) return result;
		for (var index = 0; index < rows.Count; index++)
		{
			if (rows[index] is not JsonObject row || row["message"].Text() is not { Length: > 0 } text) continue;
			var message = EvidenceFields.Select(row, "time_in_call_secs", "event_id", "response_id", "source_medium");
			message["detail_index"] = index;
			message["speaker"] = row["role"].Text() == "user" ? "caller" : row["role"].Text();
			message["text"] = SessionCase.RedactText(text);
			message["source"] = "conversation_detail";
			result.Add(message);
		}
		return result;
	}

	private static bool SameWords(JsonArray local, JsonArray remote) => local.Count == remote.Count &&
		local.Zip(remote).All(pair => JsonNode.DeepEquals(pair.First?["text"], pair.Second?["text"]) &&
			JsonNode.DeepEquals(pair.First?["speaker"], pair.Second?["speaker"]));

	private static JsonArray EventsOfType(IEnumerable<JsonObject> events, string kind) =>
		new(events.Where(evt => evt["type"].Text() == kind).Select(evt => evt.DeepClone()).ToArray());
}
