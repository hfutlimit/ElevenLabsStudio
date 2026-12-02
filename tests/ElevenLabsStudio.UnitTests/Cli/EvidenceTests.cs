using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using ElevenLabsStudio.Cli.Evidence;

namespace ElevenLabsStudio.UnitTests.Cli;

public sealed class EvidenceTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), $"studio-evidence-{Guid.NewGuid():N}");
	private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();
	private RunJournal Open() => RunJournal.Create(_root, Obj("""
		{"target":{"agent_id":"a","branch_id":"b","environment":"staging"},"scenario":{"key":"unknown"},"checks":[{"id":"name_once","expect":"Ask once"}]}
		"""));
	private Task<JsonObject> Read(string id, string? detail = null) =>
		RunResults.ReadAsync(_root, id, (_, _) => Task.FromResult(Obj(detail!)), default);
	public void Dispose()
	{
		if (Directory.Exists(_root)) Directory.Delete(_root, true);
	}

	[Fact]
	public async Task Concurrent_reader_sees_flushed_rows_then_recovers_after_writer_exit_with_torn_tail()
	{
		string id;
		using (var run = Open())
		{
			id = run.RunId;
			run.Append(Obj("""{"type":"message","seq":1,"turn":0,"speaker":"agent","text":"Hi!"}"""));
			var live = await Read(id);
			Assert.Equal("running", (string?)live["evidence"]!["local"]);
			Assert.Equal("Hi!", (string?)live["transcript"]![0]!["text"]);
		}
		File.AppendAllText(Path.Combine(_root, id, "events.jsonl"), """{"type":"ended" """);
		var result = await Read(id);
		Assert.Equal("interrupted", (string?)result["evidence"]!["local"]);
		Assert.Equal("no_id", (string?)result["evidence"]!["remote"]);
		Assert.Single(result["transcript"]!.AsArray());
		Assert.Equal("interrupted", (string?)result["end"]!["reason"]);
	}

	[Fact]
	public async Task Corrected_message_counts_once_and_preserves_dependency_and_both_transcripts()
	{
		using var run = Open();
		run.Append(Obj("""{"type":"ready","conversation_id":"conv","observed":{"agent_id":"a"}}"""));
		run.Append(Obj("""{"type":"message","seq":1,"turn":0,"speaker":"agent","text":"Your number?"}"""));
		run.Append(Obj("""{"type":"message","seq":2,"turn":1,"speaker":"caller","text":"Hello","based_on_seq":1}"""));
		run.Append(Obj("""{"type":"correction","seq":3,"replaces_seq":1,"turn":0,"text":"Your name?"}"""));
		run.Append(Obj("""{"type":"queue","status":"admitted"}"""));
		run.Append(Obj("""{"type":"ended","reason":"caller_stop","last_turn":1}"""));
		var result = await Read(run.RunId, """
			{"conversation_id":"conv","status":"done","metadata":{"termination_reason":"user ended","text_only":true},
			"transcript":[{"role":"agent","message":"What is your name?","source_medium":"text","tool_calls":[],"tool_results":[]},
			{"role":"user","message":"Hello","source_medium":"text","tool_calls":[],"tool_results":[]}]}
			""");
		Assert.Equal(2, result["transcript"]!.AsArray().Count);
		Assert.Equal("Your name?", (string?)result["transcript"]![0]!["text"]);
		Assert.Equal("Your number?", (string?)result["corrections"]![0]!["original_text"]);
		Assert.Equal(2, (int?)result["corrections"]![0]!["affected_caller_seqs"]![0]);
		Assert.Equal("What is your name?", (string?)result["remote_transcript"]![0]!["text"]);
		Assert.Equal("disagreement", (string?)result["evidence"]!["transcript"]);
		Assert.Equal("none_confirmed", (string?)result["evidence"]!["tools"]);
		Assert.Equal("caller_stop", (string?)result["end"]!["reason"]);
		Assert.Equal("user ended", (string?)result["end"]!["platform_reason"]);
		Assert.Equal("admitted", (string?)result["queue_events"]![0]!["status"]);
	}

	[Fact]
	public async Task Only_observed_routing_and_displayable_variables_can_support_acceptance()
	{
		using var run = Open();
		run.Append(Obj("""
			{"type":"ready","conversation_id":"conv","observed":{"branch_id":"wrong"},"effective":{
			"lookup_status":{"value":"not_found","source":"webhook"},"support_status":{"value":"","source":"override"},
			"next_support_open_time":{"value":null,"source":"override"},"next_support_open_time_display":{"value":"soon","source":"webhook"}}}
			"""));
		var result = await Read(run.RunId, """
			{"conversation_id":"conv","status":"done","agent_id":"a","branch_id":"b","environment":"staging",
			"conversation_initiation_client_data":{"dynamic_variables":{"lookup_status":"found","support_status":"","next_support_open_time":null,
			"next_support_open_time_display":"[REDACTED]","secret__key":"NEVER-PERSIST"}}}
			""");
		Assert.Equal("mismatch", (string?)result["target"]!["verification"]);
		Assert.Equal("wrong", (string?)result["target"]!["realtime_observed"]!["branch_id"]);
		Assert.Equal("mismatch", (string?)result["effective_comparison"]!["lookup_status"]);
		Assert.Equal("matched", (string?)result["effective_comparison"]!["support_status"]);
		Assert.True(result["remote_effective"]!.AsObject().ContainsKey("next_support_open_time"));
		Assert.Null(result["remote_effective"]!["next_support_open_time"]);
		Assert.Equal("redacted", (string?)result["effective_comparison"]!["next_support_open_time_display"]);
		Assert.DoesNotContain("NEVER-PERSIST", result.ToJsonString());
		Assert.Equal("unavailable", (string?)result["evidence"]!["tools"]);
	}

	[Theory]
	[InlineData("processing", "processing", "unavailable")]
	[InlineData("done", "available", "unavailable")]
	public async Task Partial_transcript_and_client_requested_environment_do_not_confirm_routing_or_no_tools(
		string status, string remote, string tools)
	{
		using var run = Open();
		run.Append(Obj("""{"type":"ready","conversation_id":"conv"}"""));
		var result = await Read(run.RunId, $$"""
			{"conversation_id":"conv","status":"{{status}}","agent_id":"a","branch_id":"b",
			"conversation_initiation_client_data":{"environment":"staging"},
			"transcript":[{"role":"agent","message":"hi","tool_calls":[],"tool_results":[]},{"role":"user","message":"hi"}]}
			""");
		Assert.Equal(remote, (string?)result["evidence"]!["remote"]);
		Assert.Equal(tools, (string?)result["evidence"]!["tools"]);
		Assert.Equal("unconfirmed", (string?)result["target"]!["verification"]);
	}

	[Fact]
	public async Task Tools_join_by_request_id_and_expose_structured_results_without_raw_payloads()
	{
		using var run = Open();
		run.Append(Obj("""{"type":"ready","conversation_id":"conv"}"""));
		run.Append(Obj("""{"type":"tool_event","tool_call_id":"r1","tool_name":"create_ticket","turn":3,"result":{"ticket_id":"TK1","api_key":"NEVER-PERSIST"}}"""));
		var result = await Read(run.RunId, """
			{"conversation_id":"conv","status":"done","transcript":[{"role":"agent","tool_calls":[
			{"request_id":"r1","tool_name":"create_ticket","params_as_json":"NEVER-PERSIST","tool_has_been_called":true}],
			"tool_results":[]},{"role":"agent","tool_results":[{"request_id":"r2","tool_name":"other","is_error":true},
			{"request_id":"r1","tool_name":"create_ticket","is_error":false,"tool_has_been_called":true,
			"result_value":"{\"ticket_id\":\"TK1\",\"token\":\"NEVER-PERSIST\"}"}]}]}
			""");
		Assert.Equal("recorded", (string?)result["evidence"]!["tools"]);
		var all = result["tool_events"]!.AsArray();
		Assert.Equal(2, all.Count);
		var tool = all.Single(t => (string?)t!["request_id"] == "r1")!;
		Assert.Equal("TK1", (string?)tool["results"]![0]!["result"]!["ticket_id"]);
		Assert.Equal(3, (int?)tool["realtime"]![0]!["turn"]);
		Assert.DoesNotContain("NEVER-PERSIST", result.ToJsonString());
		run.Dispose();
		Assert.DoesNotContain("NEVER-PERSIST", File.ReadAllText(Path.Combine(_root, run.RunId, "events.jsonl")));
	}

	[Fact]
	public async Task Remote_echo_of_secret_is_redacted_from_transcript_termination_and_variable_comparison()
	{
		using var run = Open();
		run.Append(Obj("""{"type":"ready","conversation_id":"conv","effective":{"lookup_status":{"value":"found","source":"webhook"}}}"""));
		var result = await Read(run.RunId, """
			{"conversation_id":"conv","status":"done","agent_id":"a","branch_id":"b","environment":"staging",
			"conversation_initiation_client_data":{"dynamic_variables":{"secret__token":"opaque-value","lookup_status":"opaque-value"}},
			"metadata":{"termination_reason":"opaque-value","queue_wait_secs":"opaque-value"},"transcript":[{"role":"agent","source_medium":"opaque-value","message":"reply opaque-value"}]}
			""");
		Assert.Equal("matched", (string?)result["target"]!["verification"]);
		Assert.Equal("redacted", (string?)result["effective_comparison"]!["lookup_status"]);
		Assert.DoesNotContain("opaque-value", result.ToJsonString());
	}

	[Fact]
	public async Task Unfinalized_remote_history_does_not_claim_a_matching_transcript_or_confirm_no_calls()
	{
		using var run = Open();
		run.Append(Obj("""{"type":"ready","conversation_id":"conv"}"""));
		var result = await Read(run.RunId, """{"conversation_id":"conv","status":"processing","transcript":[]}""");
		Assert.Equal("unavailable", (string?)result["evidence"]!["transcript"]);
		Assert.Equal("unavailable", (string?)result["evidence"]!["tools"]);
	}

	[Fact]
	public async Task Remote_transcript_can_catch_up_to_local_completion_on_a_later_result_read()
	{
		using var run = Open();
		run.Append(Obj("""{"type":"ready","conversation_id":"conv"}"""));
		run.Append(Obj("""{"type":"message","seq":1,"speaker":"agent","text":"Hello"}"""));
		run.Append(Obj("""{"type":"ended","reason":"caller_stop","last_turn":0}"""));
		var pending = await Read(run.RunId, """{"conversation_id":"conv","status":"processing","transcript":[]}""");
		Assert.Equal("pending", (string?)pending["evidence"]!["transcript"]);
		var final = await Read(run.RunId, """{"conversation_id":"conv","status":"done","transcript":[{"role":"agent","message":"Hello"}]}""");
		Assert.Equal("consistent", (string?)final["evidence"]!["transcript"]);
		Assert.Single(final["transcript"]!.AsArray());
	}

	[Fact]
	public void Session_secret_redaction_preserves_protocol_labels_and_correlatable_ids()
	{
		var evt = Obj("""
			{"type":"message","speaker":"caller","reason":"missing_completion","input_id":"case-a","in_response_to_ids":["case-a"],
			"status":"waiting","tool_call_id":"wss://signed.example/api?token=hide","text":"The secret is a",
			"observed":{"branch_id":"branch-a","environment":"staging"},"effective":{"lookup_status":{"source":"webhook","value":"a"}}}
			""");
		EvidenceFields.ScrubContent(evt, ElevenLabsStudio.Cli.SessionCase.CreateRedactor(Obj("""{"secret__short":"a","secret__other":"message"}""")));
		Assert.Equal("message", (string?)evt["type"]);
		Assert.Equal("caller", (string?)evt["speaker"]);
		Assert.Equal("waiting", (string?)evt["status"]);
		Assert.Equal("case-a", (string?)evt["input_id"]);
		Assert.Equal("case-a", (string?)evt["in_response_to_ids"]![0]);
		Assert.Equal("[redacted]", (string?)evt["tool_call_id"]);
		Assert.Equal("staging", (string?)evt["observed"]!["environment"]);
		Assert.Equal("[redacted]", (string?)evt["effective"]!["lookup_status"]!["value"]);
		Assert.EndsWith("[redacted]", (string?)evt["text"]);
	}

	[Fact]
	public async Task Queue_wait_and_transport_close_survive_a_session_without_remote_metadata()
	{
		using var run = Open();
		run.Append(Obj("""{"type":"queue","status":"waiting","at":"2026-11-23T02:00:00Z"}"""));
		run.Append(Obj("""{"type":"transport_close","code":1008,"detail":"case unavailable","at":"2026-11-23T02:00:05Z"}"""));
		run.Append(Obj("""{"type":"ended","reason":"disconnected_unknown","last_turn":0,"at":"2026-11-23T02:00:05Z"}"""));
		var result = await Read(run.RunId);
		Assert.Equal(5.0, (double?)result["local_queue_wait_secs"]);
		Assert.Equal("waiting", (string?)result["end"]!["queue_status"]);
		Assert.Equal(1008, (int?)result["transport_close"]!["code"]);
		Assert.Equal("case unavailable", (string?)result["transport_close"]!["detail"]);
	}

	[Fact]
	public async Task End_tool_evidence_requires_structured_success_and_actual_execution()
	{
		using var run = Open();
		run.Append(Obj("""{"type":"ready","conversation_id":"conv"}"""));
		run.Append(Obj("""{"type":"ended","reason":"disconnected_unknown","last_turn":0}"""));
		var result = await Read(run.RunId, """
			{"conversation_id":"conv","status":"done","transcript":[{"role":"agent","tool_results":[
			{"type":"system","request_id":"r1","tool_has_been_called":false,"is_error":false,"result":{"result_type":"end_call_success"}},
			{"type":"system","request_id":"r2","tool_has_been_called":true,"is_error":false,"result":{"result_type":"end_call_success"}},
			{"type":"system","request_id":"r3","tool_has_been_called":true,"is_error":true,"result":{"result_type":"end_call_success"}}]}]}
			""");
		Assert.Equal("disconnected_unknown", (string?)result["end"]!["reason"]);
		Assert.Equal("r2", (string?)result["end"]!["platform_end_tool"]!["request_id"]);
	}

	[Theory]
	[InlineData(403, "denied")]
	[InlineData(401, "denied")]
	[InlineData(503, "read_failed")]
	public async Task Remote_failure_preserves_local_evidence_without_exception_payload(int code, string state)
	{
		using var run = Open();
		run.Append(Obj("""{"type":"ready","conversation_id":"conv"}"""));
		run.Append(Obj("""{"type":"ended","reason":"turn_timeout","last_turn":1}"""));
		var result = await RunResults.ReadAsync(_root, run.RunId,
			(_, _) => throw new HttpRequestException("NEVER-PERSIST", null, (HttpStatusCode)code), default);
		Assert.Equal("complete", (string?)result["evidence"]!["local"]);
		Assert.Equal(state, (string?)result["evidence"]!["remote"]);
		Assert.Equal("turn_timeout", (string?)result["end"]!["reason"]);
		Assert.DoesNotContain("NEVER-PERSIST", result.ToJsonString());
	}

	[Theory]
	[InlineData("invalid_config")]
	[InlineData("invalid_base_uri")]
	[InlineData("configuration_argument")]
	[InlineData("unreadable_settings")]
	public async Task Unusable_remote_configuration_preserves_local_transcript(string kind)
	{
		using var run = Open();
		run.Append(Obj("""{"type":"ready","conversation_id":"conv"}"""));
		run.Append(Obj("""{"type":"message","seq":1,"speaker":"agent","text":"Hello"}"""));
		Exception error = kind switch
		{
			"invalid_config" => new InvalidDataException("private"),
			"invalid_base_uri" => new UriFormatException("private"),
			"configuration_argument" => new ArgumentException("private"),
			_ => new UnauthorizedAccessException("private")
		};
		var result = await RunResults.ReadAsync(_root, run.RunId, (_, _) => throw error, default);
		Assert.Equal("read_failed", (string?)result["evidence"]!["remote"]);
		Assert.Equal("Hello", (string?)result["transcript"]![0]!["text"]);
		Assert.DoesNotContain("private", result.ToJsonString());
	}
}
