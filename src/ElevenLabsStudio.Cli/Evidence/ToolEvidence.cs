using System.Text.Json.Nodes;

namespace ElevenLabsStudio.Cli.Evidence;

internal static class ToolEvidence
{
	internal static bool HasCompleteEmptyHistory(JsonArray? rows) =>
		rows is { Count: > 0 } && rows.All(row => row is JsonObject obj &&
			obj["tool_calls"] is JsonArray { Count: 0 } && obj["tool_results"] is JsonArray { Count: 0 });

	internal static JsonArray Collect(List<JsonObject> events, JsonArray? rows, JsonObject end)
	{
		var groups = new JsonArray();
		var byId = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
		JsonObject Group(string? requestId)
		{
			// An uncorrelated record stays independent, even when the same tool name appears again.
			if (!string.IsNullOrWhiteSpace(requestId) && byId.TryGetValue(requestId, out var existing)) return existing;
			var group = new JsonObject
			{
				["request_id"] = requestId, ["calls"] = new JsonArray(), ["results"] = new JsonArray(), ["realtime"] = new JsonArray()
			};
			groups.Add(group);
			if (!string.IsNullOrWhiteSpace(requestId)) byId.Add(requestId, group);
			return group;
		}
		foreach (var evt in events.Where(evt => evt["type"].Text() == "tool_event"))
			Group(evt["tool_call_id"].Text())["realtime"]!.AsArray().Add(evt.DeepClone());
		if (rows is null) return groups;
		for (var index = 0; index < rows.Count; index++)
		{
			if (rows[index] is not JsonObject row) continue;
			foreach (var field in new[] { "tool_calls", "tool_results" })
			{
				if (row[field] is not JsonArray records) continue;
				foreach (var record in records.OfType<JsonObject>())
				{
					var item = EvidenceFields.Select(record, "tool_name", "type", "tool_id", "tool_has_been_called", "is_error", "is_blocked", "error_type");
					item["detail_index"] = index;
					item["source"] = "conversation_detail";
					var requestId = record["request_id"].Text();
					var group = Group(requestId);
					if (field == "tool_calls")
					{
						group["calls"]!.AsArray().Add(item);
						continue;
					}
					item["result"] = EvidenceFields.BusinessResult(record["result"] ?? record["result_value"]);
					group["results"]!.AsArray().Add(item);
					if (record["type"].Text() == "system" && record["result"] is JsonObject system &&
						system["result_type"].Text() == "end_call_success" && IsFlag(record, "tool_has_been_called", true) &&
						IsFlag(record, "is_error", false) && !IsFlag(record, "is_blocked", true))
					{
						end["platform_end_tool"] = new JsonObject { ["request_id"] = requestId, ["result_type"] = "end_call_success", ["source"] = "conversation_detail" };
					}
				}
			}
		}
		return groups;
	}

	private static bool IsFlag(JsonObject obj, string key, bool expected) =>
		obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag == expected;
}
