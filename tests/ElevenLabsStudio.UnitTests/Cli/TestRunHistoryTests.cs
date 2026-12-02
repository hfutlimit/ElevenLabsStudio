using System.IO;
using System.Text.Json.Nodes;
using ElevenLabsStudio.Cli.Evidence;
using ElevenLabsStudio.Infrastructure.Testing;

namespace ElevenLabsStudio.UnitTests.Cli;

public sealed class TestRunHistoryTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), $"studio-history-{Guid.NewGuid():N}");
	private const string CaseId = "case_first";
	private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
	private TestRunHistory History => new(_root);
	private string Runs => Path.Combine(_root, "test-runs");
	private RunJournal Open() => RunJournal.Create(Runs, Parse("""
		{"case_id":"case_first","revision":2,"checks":[{"id":"recognized","expect":"Recognizes the caller."}]}
		"""));
	public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

	[Fact]
	public async Task Recorded_assessment_uses_snapshot_corrected_transcript_and_actual_webhook_and_tool_evidence()
	{
		string id;
		using (var run = Open())
		{
			id = run.RunId;
			run.Append(Parse("""{"type":"message","seq":1,"speaker":"agent","text":"Wrong name"}"""));
			run.Append(Parse("""{"type":"correction","seq":2,"replaces_seq":1,"text":"Welcome back Kim"}"""));
			run.Append(Parse("""{"type":"ready","effective":{"lookup_status":{"value":"found","source":"webhook"}}}"""));
			run.Append(Parse("""{"type":"tool_event","tool_call_id":"t1","tool_name":"case","result":{"ticket_id":"TK1"}}"""));
			run.Append(Parse("""{"type":"ended","reason":"caller_stop"}"""));
		}
		var recorded = History.Record(id, Parse("""
			{"checks":[{"id":"recognized","status":"passed","reason":"Contact matched.","seqs":[1],
			"effective_keys":["lookup_status"],"tool_call_ids":["t1"],"quotes":["invented quotation"]}]}
			"""));
		var latest = History.Latest(CaseId)!;
		Assert.True(JsonNode.DeepEquals(recorded, latest));
		Assert.Equal("passed", (string?)latest["status"]);
		Assert.Equal(2, (int?)latest["revision"]);
		var check = latest["checks"]![0]!;
		Assert.Equal("Recognizes the caller.", (string?)check["expect"]);
		var quotes = check["quotes"]!.ToJsonString();
		Assert.Contains("Welcome back Kim", quotes);
		Assert.Contains("found", quotes);
		Assert.Contains("webhook", quotes);
		Assert.Contains("TK1", quotes);
		Assert.DoesNotContain("Wrong name", quotes);
		Assert.DoesNotContain("invented quotation", quotes);
		var result = await RunResults.ReadAsync(Runs, id, (_, _) => throw new InvalidOperationException(), default);
		Assert.Equal("passed", (string?)result["assessment"]!["status"]);
	}

	[Theory]
	[InlineData("""{"checks":[]}""")]
	[InlineData("""{"checks":[{"id":"recognized","status":"passed","reason":"Guess."}]}""")]
	[InlineData("""{"checks":[{"id":"recognized","status":"passed","reason":"Guess.","seqs":[9]}]}""")]
	[InlineData("""{"checks":[{"id":"new","status":"inconclusive","reason":"Unknown."}]}""")]
	public void Invalid_or_unsubstantiated_verdict_leaves_existing_review_intact(string input)
	{
		string id;
		using (var run = Open()) id = run.RunId;
		var assessment = History.Record(id, Parse("""{"checks":[{"id":"recognized","status":"inconclusive","reason":"Session interrupted."}]}"""));
		Assert.Throws<ArgumentException>(() => History.Record(id, Parse(input)));
		Assert.True(JsonNode.DeepEquals(assessment, History.Latest(CaseId)));
	}

	[Fact]
	public void New_run_without_review_shows_its_own_check_and_time()
	{
		using var legacy = RunJournal.Create(Runs, new JsonObject());
		using var run = Open();
		var latest = History.Latest(CaseId)!;
		Assert.Equal(run.RunId, (string?)latest["run_id"]);
		Assert.Equal("awaiting_review", (string?)latest["status"]);
		Assert.True(DateTimeOffset.TryParse((string?)latest["utc"], out _));
		Assert.Equal("recognized", (string?)latest["checks"]![0]!["id"]);
		Assert.Null(History.Latest("case_other"));
	}
}
