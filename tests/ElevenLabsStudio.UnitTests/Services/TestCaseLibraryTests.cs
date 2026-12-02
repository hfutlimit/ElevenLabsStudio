using System.IO;
using System.Text.Json.Nodes;
using ElevenLabsStudio.Infrastructure.Testing;

namespace ElevenLabsStudio.UnitTests.Services;

public sealed class TestCaseLibraryTests : IDisposable
{
	private readonly string _root = Directory.CreateTempSubdirectory("studio-cases-").FullName;
	private static JsonObject Definition() => JsonNode.Parse("""
		{"schema_version":1,"name":"Recognized contact","prompt":"Does the agent recognize me?","target":{"agent_id":"agent_one","branch_id":"branch_one"},"scenario":{"key":"found"},"checks":[{"id":"recognition","expect":"The agent acknowledges the caller."}]}
		""")!.AsObject();

	[Fact]
	public void Saves_without_phone_settings_and_preserves_other_agents_cases()
	{
		var library = new TestCaseLibrary(_root);
		var first = library.Save(Definition());
		var second = Definition();
		second["target"]!["agent_id"] = "agent_two";
		library.Save(second);
		var reopened = new TestCaseLibrary(_root);
		Assert.Matches("^case_[0-9a-f]{32}$", (string)first["case_id"]!);
		Assert.Equal(1, (int)first["revision"]!);
		Assert.True(JsonNode.DeepEquals(first, reopened.Get((string)first["case_id"]!)));
		Assert.True(JsonNode.DeepEquals(first, Assert.Single(reopened.List("agent_one"))));
		Assert.Equal(2, reopened.List().Count);
		Assert.Throws<InvalidOperationException>(() => reopened.Materialize(first));
	}

	[Fact]
	public void Stale_editor_cannot_replace_a_newer_case_revision()
	{
		var library = new TestCaseLibrary(_root);
		var stale = library.Save(Definition());
		var fresh = library.Get((string)stale["case_id"]!);
		fresh["prompt"] = "Revised prompt";
		Assert.Equal(2, (int)library.Save(fresh)["revision"]!);
		Assert.Throws<InvalidOperationException>(() => library.Save(stale));
		Assert.Equal("Revised prompt", (string?)library.Get((string)stale["case_id"]!)["prompt"]);
	}

	[Fact]
	public void Editing_the_source_or_removing_it_keeps_the_original_phones_overrides_and_target()
	{
		var library = new TestCaseLibrary(_root);
		var path = Path.Combine(_root, "dynamic-variables.json");
		File.WriteAllText(path, """
			{"scenarios":{"found":[{"key":"caller_id_norm","value":"first"},{"key":"system__caller_id","value":"lower priority"},{"key":"system__called_number","value":"called"},{"key":"support_status","value":"closed","isOverridden":true},{"key":"lookup_status","value":"preview"}]}}
			""");
		var saved = library.Save(Definition());
		var first = library.Materialize(saved);
		Assert.False(first.ContainsKey("parameter_snapshot"));
		Assert.Equal("first", (string?)first["scenario"]!["caller_number"]);
		Assert.Equal("called", (string?)first["scenario"]!["called_number"]);
		var variable = Assert.Single(first["scenario"]!["overrides"]!.AsObject());
		Assert.Equal("support_status", variable.Key);
		Assert.Equal("closed", (string?)variable.Value);
		File.WriteAllText(path, """{"scenarios":{"found":[{"key":"caller_id","value":"changed"}]}}""");
		saved["prompt"] = "Revised wording";
		saved.Remove("parameter_snapshot");
		saved["target"]!["branch_id"] = "current_ui_branch";
		library.Save(saved);
		File.Delete(path);
		var reopened = library.Get((string)saved["case_id"]!);
		var repeated = library.Materialize(reopened);
		Assert.True(JsonNode.DeepEquals(first["scenario"], repeated["scenario"]));
		Assert.Equal("branch_one", (string?)repeated["target"]!["branch_id"]);
		Assert.Equal("Revised wording", (string?)repeated["prompt"]);
	}

	[Fact]
	public void Explicit_refresh_replaces_only_a_current_revision_and_preserves_it_if_settings_are_missing()
	{
		var library = new TestCaseLibrary(_root);
		var path = Path.Combine(_root, "dynamic-variables.json");
		File.WriteAllText(path, """{"scenarios":{"found":[{"key":"caller_id","value":"first"},{"key":"support_status","value":"open","isOverridden":true}]}}""");
		var first = library.Save(Definition());
		File.WriteAllText(path, """{"scenarios":{"found":[{"key":"caller_id","value":"second"},{"key":"support_status","value":"closed","isOverridden":true}]}}""");
		var refreshed = library.Save(first, refreshParameters: true);
		Assert.Throws<InvalidOperationException>(() => library.Save(first, refreshParameters: true));
		File.Delete(path);
		Assert.Throws<InvalidOperationException>(() => library.Save(refreshed, refreshParameters: true));
		var reopened = library.Get((string)refreshed["case_id"]!);
		Assert.Equal(2, (int)reopened["revision"]!);
		var scenario = library.Materialize(reopened)["scenario"]!;
		Assert.Equal("second", (string?)scenario["caller_number"]);
		Assert.Equal("closed", (string?)scenario["overrides"]!["support_status"]);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Draft_and_legacy_cases_require_explicit_capture_even_after_settings_become_available(bool legacy)
	{
		var library = new TestCaseLibrary(_root);
		var saved = library.Save(Definition());
		Assert.True(saved.ContainsKey("parameter_snapshot"));
		Assert.Null(saved["parameter_snapshot"]);
		if (legacy)
		{
			saved.Remove("parameter_snapshot");
			File.WriteAllText(Path.Combine(_root, "test-cases", saved["case_id"] + ".json"), saved.ToJsonString());
		}
		File.WriteAllText(Path.Combine(_root, "dynamic-variables.json"), """{"scenarios":{"found":[{"key":"caller_id","value":"current"}]}}""");
		saved["prompt"] = "A normal edit";
		var edited = library.Save(saved);
		Assert.Equal(!legacy, edited.ContainsKey("parameter_snapshot"));
		var error = Assert.Throws<InvalidOperationException>(() => library.Materialize(edited));
		Assert.Contains("refresh", error.Message, StringComparison.OrdinalIgnoreCase);
		Assert.Equal("current", (string?)library.Materialize(library.Save(edited, refreshParameters: true))["scenario"]!["caller_number"]);
	}

	[Fact]
	public async Task Concurrent_edit_and_parameter_refresh_cannot_merge_two_versions()
	{
		var library = new TestCaseLibrary(_root);
		var path = Path.Combine(_root, "dynamic-variables.json");
		File.WriteAllText(path, """{"scenarios":{"found":[{"key":"caller_id","value":"before"}]}}""");
		var saved = library.Save(Definition());
		var id = (string)saved["case_id"]!;
		File.WriteAllText(path, """{"scenarios":{"found":[{"key":"caller_id","value":"after"}]}}""");
		var editor = new TestCaseLibrary(_root);
		var edit = editor.Get(id);
		edit["prompt"] = "Edited in another window";
		var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var writers = new[] { TryWrite(() => editor.Save(edit)), TryWrite(() => library.Save(saved, refreshParameters: true)) };
		start.SetResult();
		var successful = await Task.WhenAll(writers);
		Assert.Single(successful, won => won);
		var reopened = library.Get(id);
		Assert.Equal(2, (int)reopened["revision"]!);
		Assert.Equal(successful[0] ? "before" : "after", (string?)library.Materialize(reopened)["scenario"]!["caller_number"]);
		Assert.Equal(successful[0] ? "Edited in another window" : "Does the agent recognize me?", (string?)reopened["prompt"]);

		async Task<bool> TryWrite(Action write)
		{
			await start.Task.ConfigureAwait(false);
			try { write(); return true; }
			catch (IOException) { return false; }
			catch (InvalidOperationException) { return false; }
		}
	}

	[Fact]
	public void Changing_the_scenario_captures_the_new_scenarios_inputs()
	{
		var library = new TestCaseLibrary(_root);
		var path = Path.Combine(_root, "dynamic-variables.json");
		File.WriteAllText(path, """{"scenarios":{"found":[{"key":"caller_id","value":"recognized"}],"not_found":[{"key":"caller_id","value":"unrecognized"}]}}""");
		var saved = library.Save(Definition());
		saved["scenario"]!["key"] = "not_found";
		var switched = library.Save(saved);
		File.Delete(path);
		Assert.Equal("unrecognized", (string?)library.Materialize(switched)["scenario"]!["caller_number"]);
		switched["scenario"]!["key"] = "found";
		Assert.Null(library.Save(switched)["parameter_snapshot"]);
	}

	[Fact]
	public void Rejects_duplicate_check_ids_and_path_like_ids_before_writing()
	{
		var library = new TestCaseLibrary(_root);
		var definition = Definition();
		definition["checks"]!.AsArray().Add(definition["checks"]![0]!.DeepClone());
		Assert.Throws<ArgumentException>(() => library.Save(definition));
		Assert.Throws<ArgumentException>(() => library.Get("../other"));
		Assert.Empty(library.List());
	}

	public void Dispose() => Directory.Delete(_root, true);
}
