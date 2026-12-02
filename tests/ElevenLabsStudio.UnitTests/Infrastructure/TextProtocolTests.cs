using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using ElevenLabsStudio.Infrastructure.Realtime;

namespace ElevenLabsStudio.UnitTests.Infrastructure;

public sealed class TextProtocolTests
{
	private static JsonObject Frame(string data) => JsonNode.Parse(data)!.AsObject();

	private static readonly JsonObject Metadata = Frame("""
		{"type":"conversation_initiation_metadata","conversation_initiation_metadata_event":{"conversation_id":"conv-1","agent_output_audio_format":"pcm_16000","user_input_audio_format":"pcm_16000"}}
		""");

	private static JsonObject Response(int eventId, string id, string text, params string[] inputs) =>
		new()
		{
			["type"] = "agent_response",
			["agent_response_event"] = new JsonObject
			{
				["event_id"] = eventId, ["response_id"] = id, ["agent_response"] = text,
				["in_response_to_ids"] = new JsonArray(inputs.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray())
			}
		};

	private static JsonObject Complete(int id) => new()
	{
		["type"] = "agent_response_complete", ["agent_response_complete_event"] = new JsonObject { ["event_id"] = id }
	};

	private static JsonObject Correct(string text) => new()
	{
		["type"] = "agent_response_correction",
		["agent_response_correction_event"] = new JsonObject
		{
			["response_id"] = "r0", ["event_id"] = 12, ["original_agent_response"] = "One", ["corrected_agent_response"] = text
		}
	};

	private static string[] Types(IEnumerable<JsonObject> events) => events.Select(e => (string)e["type"]!).ToArray();

	[Fact]
	public void Text_stream_stop_and_committed_reply_complete_a_turn_without_a_separate_completion_event()
	{
		var protocol = new TextProtocol(false);
		protocol.Accept(Metadata);
		protocol.Accept(OpeningPart("start", ""));
		protocol.Accept(OpeningPart("delta", "Hello"));
		Assert.Empty(protocol.Accept(OpeningPart("stop", "")));
		Assert.Equal(["message", "turn_ready"], Types(protocol.Accept(Response(7, "greeting", "Hello"))));
		protocol.BeginCallerMessage("c1", 1, "Hi");
		foreach (var id in new[] { "empty", "answer" })
		{
			foreach (var type in new[] { "start", "stop" })
			{
				var part = OpeningPart(type, "");
				part["text_response_part"]!["response_id"] = id;
				Assert.Empty(protocol.Accept(part));
			}
		}
		Assert.Equal(["message", "turn_ready"], Types(protocol.Accept(Response(7, "answer", "How can I help?", "c1"))));
		Assert.Empty(protocol.FlushPending());
	}

	[Fact]
	public void Early_opening_and_its_corrections_keep_auditable_sequences()
	{
		var protocol = new TextProtocol(callerFirst: false);
		Assert.Empty(protocol.Accept(Response(12, "r0", "One")));
		Assert.Empty(protocol.Accept(Correct("Two")));
		Assert.Empty(protocol.Accept(Complete(12)));
		var output = protocol.Accept(Metadata).ToArray();
		Assert.Equal(["ready", "message", "turn_ready"], Types(output));
		Assert.Equal("Two", (string?)output[1]["text"]);
		Assert.Equal(1, (int?)output[1]["seq"]);
		Assert.Empty(protocol.Accept(Complete(12)));
		var caller = protocol.BeginCallerMessage("c1", 1, "Hi");
		Assert.Equal(1, (int?)caller["based_on_seq"]);
		Assert.Equal(2, (int?)caller["seq"]);
		var correction = Assert.Single(protocol.Accept(Correct("Three")));
		Assert.Equal(3, (int?)correction["seq"]);
		Assert.Equal(1, (int?)correction["replaces_seq"]);
		Assert.Equal(0, (int?)correction["turn"]);
		Assert.False(protocol.CanSay);
	}

	[Fact]
	public void Requires_matching_input_and_complete_even_after_stream_stop()
	{
		var protocol = new TextProtocol(true);
		Assert.Equal(["ready", "turn_ready"], Types(protocol.Accept(Metadata)));
		protocol.BeginCallerMessage("c1", 1, "Hello");
		Assert.Empty(protocol.Accept(Frame("""
			{"type":"agent_chat_response_part","text_response_part":{"text":"Part","type":"delta","event_id":13,"response_id":"r1"}}
			""")));
		Assert.Empty(protocol.Accept(Frame("""
			{"type":"agent_chat_response_part","text_response_part":{"text":"","type":"stop","event_id":13,"response_id":"r1"}}
			""")));
		Assert.Empty(protocol.Accept(Response(14, "other", "Unrelated", "somebody")));
		Assert.Empty(protocol.Accept(Complete(14)));
		Assert.Empty(protocol.Accept(Complete(99)));
		Assert.Empty(protocol.Accept(Response(13, "r1", "Full reply", "c1")));
		var output = protocol.Accept(Complete(13)).ToArray();
		Assert.Equal(["message", "turn_ready"], Types(output));
		Assert.Equal("Full reply", (string?)output[0]["text"]);
		Assert.Equal("Unrelated", (string?)Assert.Single(protocol.FlushPending())["text"]);
	}

	[Fact]
	public void Queue_controls_caller_first_admission()
	{
		var protocol = new TextProtocol(true);
		Assert.Equal(["queue"], Types(protocol.Accept(Frame("""{"type":"queue_status","queue_status_event":{"status":"waiting"}}"""))));
		Assert.Equal(["ready"], Types(protocol.Accept(Metadata)));
		Assert.False(protocol.CanSay);
		Assert.Equal(["queue","turn_ready"], Types(protocol.Accept(Frame("""{"type":"queue_status","queue_status_event":{"status":"admitted"}}"""))));
		Assert.True(protocol.CanSay);
		var ended = protocol.Accept(Frame("""{"type":"queue_status","queue_status_event":{"status":"timed_out"}}""")).Last();
		Assert.Equal("queue_timeout", (string?)ended["reason"]);
		Assert.Empty(protocol.Accept(Metadata));
	}

	[Theory]
	[InlineData("""{"type":"client_tool_call","client_tool_call":{"event_id":9,"tool_name":"local","tool_call_id":"tc","expects_response":true,"parameters":{"private":"hidden"}}}""","client_tool_unavailable")]
	[InlineData("""{"type":"mcp_tool_call","mcp_tool_call":{"state":"awaiting_approval","tool_name":"action","tool_call_id":"tc","service_id":"srv","parameters":{"private":"hidden"}}}""","approval_unavailable")]
	public void Unsupported_tools_end_once_with_scoped_evidence(string data, string reason)
	{
		var protocol = new TextProtocol(false);
		var output = protocol.Accept(Frame(data)).ToArray();
		Assert.Equal(["tool_event", "ended"], Types(output));
		Assert.Equal("tc", (string?)output[0]["tool_call_id"]);
		Assert.DoesNotContain("hidden", output[0].ToJsonString());
		Assert.Equal(reason, (string?)output[1]["reason"]);
		Assert.Empty(protocol.Accept(Frame(data)));
	}

	[Fact]
	public void Awaited_tool_holds_turn_until_a_completion_after_the_tool_returns()
	{
		var protocol = new TextProtocol(false);
		protocol.Accept(Metadata).ToArray();
		protocol.Accept(Response(10, "r0", "I will look.")).ToArray();
		Assert.Equal(["tool_event"], Types(protocol.Accept(Frame("""
			{"type":"agent_tool_request","agent_tool_request":{"event_id":10,"tool_name":"ticket","tool_type":"webhook","tool_call_id":"tc","expects_response":true,"disable_interruptions":false,"response_timeout_secs":20,"execution_mode":"immediate"}}
			"""))));
		Assert.Equal(["message"], Types(protocol.Accept(Complete(10))));
		var tool = Assert.Single(protocol.Accept(Frame("""
			{"type":"agent_tool_response_full_payload","agent_tool_response_full_payload":{"event_id":10,"tool_name":"ticket","tool_call_id":"tc","tool_type":"webhook","is_error":false,"status":"success","is_called":true,"full_tool_result":"{\"ticket_id\":\"T-12\",\"apiKey\":\"hidden\"}"}}
			""")));
		Assert.False(protocol.CanSay);
		Assert.DoesNotContain("hidden", tool.ToJsonString());
		Assert.Equal("T-12", (string?)tool["result"]?["ticket_id"]);
		protocol.Accept(Response(11, "r1", "I opened T-12.")).ToArray();
		Assert.Equal(["message","turn_ready"], Types(protocol.Accept(Complete(11))));
	}

	private static JsonObject OpeningPart(string type, string text) => new()
	{
		["type"] = "agent_chat_response_part", ["text_response_part"] = new JsonObject
		{
			["type"] = type, ["text"] = text, ["event_id"] = 7, ["response_id"] = "greeting"
		}
	};

	[Fact]
	public void A_second_in_progress_response_holds_the_turn_until_both_messages_are_committed()
	{
		var protocol = new TextProtocol(true);
		protocol.Accept(Metadata);
		protocol.BeginCallerMessage("c1", 1, "What happened?");
		protocol.Accept(Response(11, "first", "It was delayed.", "c1"));
		protocol.Accept(OpeningPart("start", ""));
		Assert.Equal(["message"], Types(protocol.Accept(Complete(11))));
		Assert.False(protocol.CanSay);
		protocol.Accept(Response(7, "greeting", "It will arrive shortly.", "c1"));
		Assert.Equal(["message", "turn_ready"], Types(protocol.Accept(Complete(7))));
	}

	[Fact]
	public void An_opening_stream_requires_both_the_full_stream_and_matching_completion()
	{
		var protocol = new TextProtocol(true);
		Assert.Empty(protocol.Accept(OpeningPart("start", "")));
		Assert.Equal(["ready"], Types(protocol.Accept(Metadata)));
		Assert.Empty(protocol.Accept(OpeningPart("delta", "What ")));
		Assert.Empty(protocol.Accept(OpeningPart("delta", "happened?")));
		Assert.Empty(protocol.Accept(OpeningPart("stop", "")));
		Assert.False(protocol.CanSay);
		var output = protocol.Accept(Complete(7)).ToArray();
		Assert.Equal(["message", "turn_ready"], Types(output));
		Assert.Equal("What happened?", (string?)output[0]["text"]);
		Assert.Empty(protocol.Accept(Response(7, "greeting", "What happened?")));
	}

	[Fact]
	public void The_committed_text_corrects_an_already_published_stream_if_it_differs()
	{
		var protocol = new TextProtocol(false);
		protocol.Accept(Metadata);
		protocol.Accept(OpeningPart("start", ""));
		protocol.Accept(OpeningPart("delta", "My estimate is three."));
		protocol.Accept(OpeningPart("stop", ""));
		protocol.Accept(Complete(7));
		var correction = Assert.Single(protocol.Accept(Response(7, "greeting", "My estimate is two.")));
		Assert.Equal("correction", (string?)correction["type"]);
		Assert.Equal("My estimate is two.", (string?)correction["text"]);
		Assert.Equal(1, (int?)correction["replaces_seq"]);
		Assert.Equal(2, (int?)protocol.BeginCallerMessage("c1", 1, "OK")["based_on_seq"]);
	}

	[Fact]
	public void Missing_stream_start_or_input_correlation_preserves_a_partial_observation()
	{
		var protocol = new TextProtocol(false);
		protocol.Accept(Metadata);
		protocol.Accept(OpeningPart("delta", "Partial"));
		protocol.Accept(OpeningPart("stop", ""));
		Assert.Empty(protocol.Accept(Complete(7)));
		var observation = Assert.Single(protocol.FlushPending());
		Assert.Equal("response_observation", (string?)observation["type"]);
		Assert.Equal("Partial", (string?)observation["text"]);
		Assert.Equal(0, (int?)observation["turn"]);
	}

	[Theory]
	[InlineData("webhook", true, false, "success", false)]
	[InlineData("system", false, false, "skipped", false)]
	[InlineData("system", true, true, "error", false)]
	[InlineData("system", true, false, "success", true)]
	public void Remote_end_requires_platform_evidence(string kind, bool called, bool error, string status, bool ends)
	{
		var protocol = new TextProtocol(false);
		var body = new JsonObject
		{
			["event_id"]=3, ["tool_call_id"]="tc", ["tool_type"]=kind, ["tool_name"]="end_call",
			["is_called"]=called, ["is_error"]=error, ["status"]=status
		};
		var output = protocol.Accept(new JsonObject { ["type"]="agent_tool_response", ["agent_tool_response"]=body }).ToArray();
		Assert.Equal(ends ? new[] { "tool_event", "ended" } : new[] { "tool_event" }, Types(output));
		if (ends)
			Assert.Equal("remote_end", (string?)output[1]["reason"]);
	}

	[Theory]
	[InlineData("Environment 'staging' not found.", "staging_environment_not_found")]
	[InlineData("Override for text_only is not allowed.", "text_only_override_rejected")]
	public async Task Text_socket_negotiates_subprotocol_answers_ping_and_preserves_a_safe_close(string reason, string detail)
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var ct = timeout.Token;
		using var port = new TcpListener(IPAddress.Loopback, 0);
		port.Start();
		var endpoint = (IPEndPoint)port.LocalEndpoint;
		port.Stop();
		using var listener = new HttpListener();
		listener.Prefixes.Add($"http://{endpoint}/");
		listener.Start();
		var connect = TextSocket.ConnectAsync(new Uri($"ws://{endpoint}/"), new Dictionary<string,object?> { ["flag"] = false }, ct);
		var request = await listener.GetContextAsync().WaitAsync(ct);
		Assert.Equal("convai", request.Request.Headers["Sec-WebSocket-Protocol"]);
		using var server = (await request.AcceptWebSocketAsync("convai")).WebSocket;
		await using var client = await connect;
		var bytes = new byte[4096];
		var received = await server.ReceiveAsync(bytes.AsMemory(), ct);
		var init = Frame(Encoding.UTF8.GetString(bytes, 0, received.Count));
		Assert.Equal(true, (bool?)init["conversation_config_override"]?["conversation"]?["text_only"]);
		Assert.Equal(false, (bool?)init["dynamic_variables"]?["flag"]);
		await server.SendAsync("""{"type":"ping","ping_event":{"event_id":8}}"""u8.ToArray(), WebSocketMessageType.Text, true, ct);
		await server.SendAsync("""{"type":"te"""u8.ToArray(), WebSocketMessageType.Text, false, ct);
		await server.SendAsync("""st"}"""u8.ToArray(), WebSocketMessageType.Text, true, ct);
		Assert.Equal("test", (string?)(await client.ReceiveAsync(ct))?["type"]);
		received = await server.ReceiveAsync(bytes.AsMemory(), ct);
		var pong = Frame(Encoding.UTF8.GetString(bytes, 0, received.Count));
		Assert.Equal("pong", (string?)pong["type"]);
		Assert.Equal(8, (int?)pong["event_id"]);
		await server.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason + " wss://example/?token=hidden", ct);
		var close = await client.ReceiveAsync(ct);
		Assert.NotNull(close);
		Assert.DoesNotContain("hidden", close.ToJsonString());
		var events = new TextProtocol(false).Accept(close).ToArray();
		Assert.Equal(["transport_close", "ended"], Types(events));
		Assert.Equal(1008, (int?)events[0]["code"]);
		Assert.Equal(detail, (string?)events[0]["detail"]);
		if (detail == "staging_environment_not_found")
			Assert.Contains("Remove the environment override", (string?)events[0]["recovery"]);
		Assert.Equal("disconnected_unknown", (string?)events[1]["reason"]);
		Assert.Null(await client.ReceiveAsync(ct));
	}
}

