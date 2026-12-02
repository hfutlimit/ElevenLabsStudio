using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ElevenLabsStudio.Cli;

namespace ElevenLabsStudio.UnitTests.Cli;

public class SessionRunnerTests
{
	[Fact]
	public async Task OpeningDeadlineBeginsAfterAdmission()
	{
		var directory = Directory.CreateTempSubdirectory();
		try
		{
			var path = Path.Combine(directory.FullName, "case.json");
			File.WriteAllText(path, """
				{"schema_version":1,"target":{"agent_id":"agent_demo","branch_id":"branch_demo"},
				 "scenario":{"key":"not_found","caller_number":"+12025550123"},"opening":"caller_first",
				 "limits":{"turn_timeout_s":1,"max_duration_s":10}}
				""");
			var frames = Channel.CreateUnbounded<JsonObject?>();
			var input = Channel.CreateUnbounded<string?>();
			var published = Channel.CreateUnbounded<JsonObject>();
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
			var socket = new SessionConnection(new JsonObject(), ct => frames.Reader.ReadAsync(ct).AsTask(),
				(_, _) => throw new InvalidOperationException(), () => ValueTask.CompletedTask);
			var run = SessionRunner.RunAsync(SessionCase.Load(path), directory.FullName,
				(_, _) => Task.FromResult(socket), ct => input.Reader.ReadAsync(ct).AsTask(),
				e => published.Writer.TryWrite(e), timeout.Token);
			await Task.Delay(1400, timeout.Token);
			await frames.Writer.WriteAsync(JsonNode.Parse("""
				{"type":"conversation_initiation_metadata","conversation_initiation_metadata_event":{"conversation_id":"conv_test"}}
				""")!.AsObject());
			while ((string?)(await published.Reader.ReadAsync(timeout.Token))["type"] != "turn_ready") { }
			await input.Writer.WriteAsync("""{"type":"stop","id":"end"}""");
			Assert.Equal(0, await run.WaitAsync(timeout.Token));
		}
		finally { directory.Delete(true); }
	}

	[Fact]
	public async Task AgentCanSpeakAfterOpeningAndReadLastReplyAtLimit()
	{
		var frames = Channel.CreateUnbounded<JsonObject?>();
		var input = Channel.CreateUnbounded<string?>();
		var output = Channel.CreateUnbounded<JsonObject>();
		var directory = Directory.CreateTempSubdirectory();
		try
		{
			var path = Path.Combine(directory.FullName, "case.json");
			File.WriteAllText(path, """
				{"schema_version":1,"target":{"agent_id":"agent_demo","branch_id":"branch_demo"},
				 "scenario":{"key":"not_found","caller_number":"+12025550123"},"limits":{"max_turns":1}}
				""");
			var test = SessionCase.Load(path);
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
			string? submitted = null;
			var wire = new SessionConnection(new JsonObject(),
				ct => frames.Reader.ReadAsync(ct).AsTask(),
				(frame, ct) => { submitted = (string?)frame["text"]; return Task.CompletedTask; },
				() => ValueTask.CompletedTask);
			Task<int> run = SessionRunner.RunAsync(test, directory.FullName,
				(_, _) => Task.FromResult(wire), ct => input.Reader.ReadAsync(ct).AsTask(),
				e => output.Writer.TryWrite((JsonObject)e.DeepClone()), timeout.Token);
			await Send("""{"type":"conversation_initiation_metadata","conversation_initiation_metadata_event":{"conversation_id":"conv_test"}}""");
			await Reply(0, "opening", "What is your name?");
			var events = new List<JsonObject>();
			do
			{
				events.Add(await output.Reader.ReadAsync(timeout.Token));
			} while ((string?)events[^1]["type"] != "turn_ready");
			await input.Writer.WriteAsync("""{"type":"say","type":"stop","id":"bad","text":"ignored"}""");
			var rejected = await output.Reader.ReadAsync(timeout.Token);
			Assert.Equal("invalid_json", (string?)rejected["code"]);
			Assert.True((bool?)rejected["recoverable"]);
			await input.Writer.WriteAsync("""{"type":"say","id":"c1","text":"I am Lin."}""");
			do
			{
				events.Add(await output.Reader.ReadAsync(timeout.Token));
			} while ((string?)events[^1]["speaker"] != "caller");
			Assert.Equal("I am Lin.", submitted);
			await Reply(1, "reply", "How can I help?");
			Assert.Equal(1, await run.WaitAsync(timeout.Token));
			while (output.Reader.TryRead(out var item)) events.Add(item);
			Assert.Contains(events, e => (string?)e["text"] == "How can I help?");
			Assert.Single(events, e => (string?)e["type"] == "ended");
			Assert.Equal("turn_limit", (string?)events[^1]["reason"]);
			var result = await EvidenceResult();
			Assert.Equal(3, result["transcript"]!.AsArray().Count);

			async Task<JsonObject> EvidenceResult() => await ElevenLabsStudio.Cli.Evidence.RunResults.ReadAsync(
				directory.FullName, (string)events[0]["run_id"]!,
				(_, _) => throw new HttpRequestException("offline"), timeout.Token);
		}
		finally { directory.Delete(true); }

		ValueTask Send(string json) => frames.Writer.WriteAsync(JsonNode.Parse(json)!.AsObject());
		async Task Reply(int id, string responseId, string text)
		{
			await frames.Writer.WriteAsync(new JsonObject { ["type"]="agent_response", ["agent_response_event"]=new JsonObject
				{ ["event_id"]=id, ["response_id"]=responseId, ["agent_response"]=text,
				  ["in_response_to_ids"]=id == 0 ? new JsonArray() : new JsonArray("c1") } });
			await frames.Writer.WriteAsync(new JsonObject { ["type"]="agent_response_complete",
				["agent_response_complete_event"]=new JsonObject { ["event_id"]=id } });
		}
	}
}
