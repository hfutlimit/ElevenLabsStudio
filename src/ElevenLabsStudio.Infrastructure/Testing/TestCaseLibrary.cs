using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using ElevenLabsStudio.Core.Domain;

namespace ElevenLabsStudio.Infrastructure.Testing;

/// <summary>Per-user test definitions shared by Studio and the CLI.</summary>
public sealed class TestCaseLibrary
{
	public const string DefaultBranchId = "agtbrch_7101m2hctwtefwtrt0jc1eaw7m9t";
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		WriteIndented = true,
		Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
	};
	private readonly string _caseDirectory;
	private readonly string _scenarioPath;

	public TestCaseLibrary(string? studioRoot = null)
	{
		studioRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ElevenLabsStudio");
		_caseDirectory = Path.Combine(studioRoot, "test-cases");
		_scenarioPath = Path.Combine(studioRoot, "dynamic-variables.json");
	}

	public JsonObject Save(JsonObject definition, bool refreshParameters = false)
	{
		Validate(definition);
		var creating = !definition.ContainsKey("case_id");
		var id = creating ? $"case_{Guid.NewGuid():N}" : RequiredText(definition, "case_id");
		var path = CasePath(id);
		var output = definition.DeepClone().AsObject();
		Directory.CreateDirectory(_caseDirectory);
		// A desktop editor and a CLI process may both hold the same revision.
		using var writer = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None,
			1, FileOptions.DeleteOnClose);
		var previous = creating ? null : Get(id);
		var revision = previous?["revision"]?.GetValue<int>() ?? 0;
		output.Remove("parameter_snapshot");
		if (previous is not null)
		{
			if (definition["revision"] is not JsonValue value || !value.TryGetValue<int>(out var supplied) || supplied != revision)
				throw new InvalidOperationException("The case has changed. Reload the saved version before editing.");
			output["target"] = previous["target"]!.DeepClone();
		}
		var scenarioKey = RequiredText(output["scenario"]!.AsObject(), "key");
		if (creating || refreshParameters || scenarioKey != (string?)previous?["scenario"]?["key"])
		{
			var snapshot = CaptureParameters(scenarioKey);
			if (snapshot is null && refreshParameters)
				throw new InvalidOperationException($"Save a caller number for '{scenarioKey}' in Studio (New Conversation > Set parameters), then refresh the test parameters.");
			output["parameter_snapshot"] = snapshot;
		}
		else if (previous!.ContainsKey("parameter_snapshot"))
		{
			output["parameter_snapshot"] = previous["parameter_snapshot"]?.DeepClone();
		}
		output["case_id"] = id;
		output["revision"] = checked(revision + 1);
		var temporary = Path.Combine(_caseDirectory, Path.GetRandomFileName());
		try
		{
			using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				JsonSerializer.Serialize(stream, output, JsonOptions);
			File.Move(temporary, path, overwrite: !creating);
		}
		finally
		{
			File.Delete(temporary);
		}
		return output;
	}

	public JsonObject Get(string id)
	{
		var path = CasePath(id);
		if (!File.Exists(path)) throw new FileNotFoundException("The test case could not be found.", path);
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		var definition = JsonNode.Parse(stream, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
			?? throw new JsonException("Expected a test case object.");
		Validate(definition);
		if (RequiredText(definition, "case_id") != id || definition["revision"] is not JsonValue revision ||
			!revision.TryGetValue<int>(out var number) || number < 1)
			throw new InvalidDataException("The saved test case identity or revision is invalid.");
		return definition;
	}

	public IReadOnlyList<JsonObject> List(string? agentId = null)
	{
		if (!Directory.Exists(_caseDirectory)) return [];
		return Directory.EnumerateFiles(_caseDirectory, "case_*.json")
			.Select(path => Get(Path.GetFileNameWithoutExtension(path)))
			.Where(item => agentId is null || (string?)item["target"]!["agent_id"] == agentId)
			.OrderBy(item => (string?)item["name"], StringComparer.OrdinalIgnoreCase)
			.ThenBy(item => (string?)item["case_id"], StringComparer.Ordinal).ToArray();
	}

	public JsonObject Materialize(JsonObject definition)
	{
		Validate(definition);
		var result = definition.DeepClone().AsObject();
		var scenario = result["scenario"]!.AsObject();
		var key = RequiredText(scenario, "key");
		if (result["parameter_snapshot"] is not JsonObject snapshot || !HasText(snapshot["caller_number"]) ||
			snapshot["overrides"] is not JsonObject overrides)
			throw new InvalidOperationException($"This test has no usable saved parameters. Set the caller number for '{key}' in Studio (New Conversation > Set parameters), then capture it in Tests or use 'studio test refresh-parameters <case-id>'.");
		scenario["caller_number"] = snapshot["caller_number"]!.DeepClone();
		if (snapshot["called_number"] is { } called) scenario["called_number"] = called.DeepClone();
		scenario["overrides"] = overrides.DeepClone();
		result.Remove("parameter_snapshot");
		return result;
	}

	private JsonObject? CaptureParameters(string key)
	{
		IReadOnlyList<StudioScenarioRow> rows;
		try { rows = StudioScenarioFile.Read(_scenarioPath).GetRows(key); }
		catch (FileNotFoundException) { return null; }
		catch (DirectoryNotFoundException) { return null; }
		var parameters = new ScenarioParameters(rows.Select(row => KeyValuePair.Create(row.Key, row.Value)),
			rows.GroupBy(row => row.Key, StringComparer.Ordinal).Select(group => group.Last())
				.Where(row => row.IsOverridden).Select(row => KeyValuePair.Create<string, object?>(row.Key, row.Value)));
		if (string.IsNullOrWhiteSpace(parameters.CallerNumber)) return null;
		var snapshot = new JsonObject
		{
			["caller_number"] = parameters.CallerNumber,
			["overrides"] = JsonSerializer.SerializeToNode(parameters.Overrides)
		};
		if (!string.IsNullOrWhiteSpace(parameters.CalledNumber)) snapshot["called_number"] = parameters.CalledNumber;
		return snapshot;
	}

	private string CasePath(string id)
	{
		if (id?.Length != 37 || !id.StartsWith("case_", StringComparison.Ordinal) ||
			!Guid.TryParseExact(id.AsSpan(5), "N", out var guid) || $"case_{guid:N}" != id)
			throw new ArgumentException("Invalid test case ID.");
		return Path.Combine(_caseDirectory, id + ".json");
	}

	private static void Validate(JsonObject definition)
	{
		if (definition["schema_version"] is not JsonValue version || !version.TryGetValue<int>(out var number) || number != 1)
			throw new ArgumentException("schema_version must be 1.");
		RequiredText(definition, "name");
		RequiredText(definition, "prompt");
		var target = definition["target"] as JsonObject ?? throw new ArgumentException("A target is required.");
		foreach (var field in new[] { "agent_id", "branch_id" })
			if (RequiredText(target, field).Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
				throw new ArgumentException($"Invalid {field}.");
		if (target.ContainsKey("environment")) RequiredText(target, "environment");
		var scenario = definition["scenario"] as JsonObject ?? throw new ArgumentException("A scenario is required.");
		if (RequiredText(scenario, "key") is not ("found" or "not_found") || scenario.Count != 1)
			throw new ArgumentException("A library case must reference a saved scenario by key (found or not_found).");
		if (definition["checks"] is not JsonArray { Count: > 0 } checks) throw new ArgumentException("At least one check is required.");
		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (var entry in checks)
		{
			if (entry is not JsonObject check || !ids.Add(RequiredText(check, "id")))
				throw new ArgumentException("Each check needs a unique ID.");
			RequiredText(check, "expect");
		}
		if (definition.ContainsKey("caller"))
		{
			var caller = definition["caller"] as JsonObject ?? throw new ArgumentException("caller must be an object.");
			if (caller.ContainsKey("behavior")) RequiredText(caller, "behavior");
			if (caller.ContainsKey("facts") && (caller["facts"] is not JsonArray facts || facts.Any(f => !HasText(f))))
				throw new ArgumentException("caller.facts must be an array of nonempty strings.");
		}
		if (definition.ContainsKey("stop_when")) RequiredText(definition, "stop_when");
		if (definition.ContainsKey("opening") && RequiredText(definition, "opening") is not ("agent_first" or "caller_first"))
			throw new ArgumentException("Invalid opening mode.");
		if (!definition.ContainsKey("limits")) return;
		var limits = definition["limits"] as JsonObject ?? throw new ArgumentException("limits must be an object.");
		foreach (var key in new[] { "max_turns", "turn_timeout_s", "max_duration_s" })
		{
			if (limits.ContainsKey(key) && (limits[key] is not JsonValue v || !v.TryGetValue<int>(out var limit) ||
				limit < 1 || key != "max_turns" && limit > 4_294_967))
				throw new ArgumentException($"Invalid {key}.");
		}
	}

	private static bool HasText(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text);

	private static string RequiredText(JsonObject obj, string key) =>
		HasText(obj[key]) ? obj[key]!.GetValue<string>() : throw new ArgumentException($"{key} must be a nonempty string.");
}
