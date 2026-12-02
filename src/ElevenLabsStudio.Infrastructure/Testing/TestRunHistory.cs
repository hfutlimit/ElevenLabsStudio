using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElevenLabsStudio.Infrastructure.Testing;

public sealed class TestRunHistory(string? studioRoot = null)
{
	private const string AwaitingReview = "awaiting_review";
	private const string Passed = "passed";
	private const string Failed = "failed";
	private const string Inconclusive = "inconclusive";
	private readonly string _runs = Path.Combine(studioRoot ??
		Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ElevenLabsStudio"), "test-runs");

	public JsonObject? Latest(string caseId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(caseId);
		if (!Directory.Exists(_runs)) return null;
		var snapshots = new DirectoryInfo(_runs).EnumerateDirectories("run_*")
			.Select(dir => new FileInfo(Path.Combine(dir.FullName, "case.json")))
			.Where(file => file.Exists).OrderByDescending(file => file.LastWriteTimeUtc);
		foreach (var file in snapshots)
		{
			var snapshot = ReadOptionalObject(file.FullName);
			if (snapshot?["case_id"]?.ToString() != caseId) continue;
			return ReadAssessment(file.DirectoryName!) ?? Summary(file, snapshot);
		}
		return null;
	}

	public JsonObject Record(string runId, JsonObject assessment)
	{
		var (snapshot, events, active) = TestRunEvidence.ReadAsync(_runs, runId, default).GetAwaiter().GetResult();
		if (active && !events.Any(evt => (string?)evt["type"] == "ended"))
			throw new ArgumentException("Wait for the session to finish before recording its assessment.");
		if (snapshot["checks"] is not JsonArray { Count: > 0 } expected ||
			assessment["checks"] is not JsonArray supplied || expected.Count != supplied.Count)
			throw new ArgumentException("Supply one assessment for every check in the run snapshot.");

		var reviews = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
		foreach (var entry in supplied)
		{
			if (entry is not JsonObject review || !reviews.TryAdd(RequiredText(review["id"], "id"), review))
				throw new ArgumentException("Each check must have a unique ID.");
		}
		var transcript = TestRunEvidence.LocalTranscript(events).Transcript;
		var effective = events.LastOrDefault(evt => evt["effective"] is JsonObject)?["effective"] as JsonObject;
		var file = new FileInfo(Path.Combine(_runs, runId, "case.json"));
		var summary = Summary(file, snapshot);
		var result = summary["checks"]!.AsArray();
		var overall = Passed;
		foreach (var check in result.OfType<JsonObject>())
		{
			if (!reviews.TryGetValue(RequiredText(check["id"], "snapshot check ID"), out var review))
				throw new ArgumentException("Assessment IDs must match the run snapshot.");
			var status = RequiredText(review["status"], "status");
			if (status is not (Passed or Failed or Inconclusive))
				throw new ArgumentException("Use passed, failed or inconclusive for each check.");
			check["reason"] = RequiredText(review["reason"], "reason");
			check["status"] = status;
			var quotes = ResolveReferences(check, review, transcript, effective, events);
			if (status != Inconclusive && quotes.Count == 0)
				throw new ArgumentException("A passed or failed check requires a local evidence reference.");
			check["quotes"] = quotes;
			if (status == Failed || overall == Passed) overall = status;
		}
		summary["status"] = overall;
		var temp = Path.Combine(file.DirectoryName!, $"assessment-{Guid.NewGuid():N}.tmp");
		try
		{
			File.WriteAllText(temp, summary.ToJsonString());
			File.Move(temp, Path.Combine(file.DirectoryName!, "assessment.json"), true);
		}
		finally { File.Delete(temp); }
		return summary;
	}

	public static JsonObject? ReadAssessment(string runDirectory) =>
		ReadOptionalObject(Path.Combine(runDirectory, "assessment.json"));

	private static JsonArray ResolveReferences(JsonObject check, JsonObject review, JsonArray transcript,
		JsonObject? effective, List<JsonObject> events)
	{
		var quotes = new JsonArray();
		foreach (var key in new[] { "seqs", "effective_keys", "tool_call_ids" })
		{
			if (!review.TryGetPropertyValue(key, out var input)) continue;
			if (input is not JsonArray refs) throw new ArgumentException($"{key} must be an array.");
			check[key] = refs.DeepClone();
			foreach (var item in refs)
			{
				if (key == "seqs")
				{
					if (item is not JsonValue seq || !seq.TryGetValue<int>(out int n))
						throw new ArgumentException("seqs must contain integer transcript sequence IDs.");
					var row = transcript.OfType<JsonObject>().FirstOrDefault(message =>
						(int?)message["seq"] == n || (int?)message["latest_seq"] == n);
					if (row is null) throw new ArgumentException("The cited sequence is absent from the corrected local transcript.");
					quotes.Add($"#{n} {row["speaker"]}: {row["text"]}");
				}
				else if (key == "effective_keys")
				{
					var variable = RequiredText(item, key);
					if (effective?[variable] is not JsonObject value)
						throw new ArgumentException("The cited variable is absent from local initialization evidence.");
					quotes.Add($"{value["source"]} · {variable} = {value["value"]?.ToJsonString() ?? "null"}");
				}
				else
				{
					var id = RequiredText(item, key);
					var matches = events.Where(evt => (string?)evt["type"] == "tool_event" && (string?)evt["tool_call_id"] == id).ToArray();
					if (matches.Length == 0) throw new ArgumentException("The cited tool call is absent from local tool evidence.");
					foreach (var evt in matches) quotes.Add(evt.ToJsonString());
				}
			}
		}
		return quotes;
	}

	private static JsonObject Summary(FileInfo file, JsonObject snapshot)
	{
		var checks = new JsonArray();
		if (snapshot["checks"] is JsonArray definitions)
			foreach (var check in definitions.OfType<JsonObject>())
				checks.Add(new JsonObject { ["id"] = check["id"]?.DeepClone(), ["expect"] = check["expect"]?.DeepClone(),
					["status"] = AwaitingReview, ["reason"] = null, ["quotes"] = new JsonArray() });
		return new JsonObject
		{
			["run_id"] = file.Directory!.Name, ["utc"] = file.LastWriteTimeUtc.ToString("O"),
			["case_id"] = snapshot["case_id"]?.DeepClone(), ["revision"] = snapshot["revision"]?.DeepClone(),
			["status"] = AwaitingReview, ["checks"] = checks
		};
	}

	private static string RequiredText(JsonNode? node, string field) =>
		node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
			? text.Trim() : throw new ArgumentException($"Supply a nonempty {field}.");

	private static JsonObject? ReadOptionalObject(string path)
	{
		try
		{
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			return JsonNode.Parse(stream) as JsonObject;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
	}
}
