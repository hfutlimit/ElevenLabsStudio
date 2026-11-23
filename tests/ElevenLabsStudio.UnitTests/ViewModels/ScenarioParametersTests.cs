using System.IO;
using ElevenLabsStudio.Services;
using ElevenLabsStudio.ViewModels.AgentDetail;

namespace ElevenLabsStudio.UnitTests.ViewModels;

public sealed class ScenarioParametersTests
{
	[Fact]
	public async Task Editing_legacy_phone_inputs_preserves_them_separately_from_overrides()
	{
		var editor = new DynamicVariablesDialogViewModel("Found", [
			new DynamicVariableEntry("caller_id_norm", "2025550100"),
			new DynamicVariableEntry("system__called_number", "+12025550199"),
			new DynamicVariableEntry("contact_name", "Sample"),
		]);

		Assert.Equal("contact_name", Assert.Single(editor.DynamicVariables).Key);
		await editor.SaveAsync();
		Assert.Contains(editor.Result!, row => row.Key == "caller_id" && row.Value == "2025550100");
		Assert.Contains(editor.Result!, row => row.Key == "called_number" && row.Value == "+12025550199");
	}

	[Theory]
	[InlineData(" caller_id ")]
	[InlineData("caller_id_norm")]
	[InlineData("SYSTEM__CALLER_ID")]
	[InlineData("called_number")]
	[InlineData("system__called_number")]
	public async Task A_custom_variable_cannot_replace_a_phone_input(string key)
	{
		var editor = new DynamicVariablesDialogViewModel("Found", []);
		editor.AddVariable();
		editor.DynamicVariables[0].Key = key;

		await editor.SaveAsync();
		Assert.NotNull(editor.Error);
		Assert.Null(editor.Result);
	}

	[Fact]
	public void Saving_a_locked_file_preserves_all_scenarios_until_the_file_is_available()
	{
		var directory = Directory.CreateTempSubdirectory("els-locked-");
		var path = Path.Combine(directory.FullName, "dynamic-variables.json");
		try
		{
			var store = new JsonDynamicVariableStore(path);
			store.Save("other", [new DynamicVariableEntry("contact_name", "original")]);
			using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
				Assert.ThrowsAny<IOException>(() => store.Save("found", []));

			Assert.Empty(directory.EnumerateFiles("*.bak"));
			Assert.Null(store.Save("found", [new DynamicVariableEntry("caller_id", "2125550101")]));
			Assert.True(store.TryLoad("other", out var rows));
			Assert.Equal("original", Assert.Single(rows).Value);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	[Fact]
	public void Saving_publishes_a_new_file_while_existing_readers_keep_their_snapshot()
	{
		var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
		try
		{
			var store = new JsonDynamicVariableStore(path);
			store.Save("found", [new DynamicVariableEntry("contact_name", "original")]);
			using var snapshot = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			store.Save("found", [new DynamicVariableEntry("contact_name", "updated")]);

			using var reader = new StreamReader(snapshot);
			Assert.Contains("original", reader.ReadToEnd());
			Assert.True(store.TryLoad("found", out var latest));
			Assert.Equal("updated", Assert.Single(latest).Value);
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Fact]
	public async Task Saving_scenario_keeps_its_override_selection_and_other_scenarios()
	{
		var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
		try
		{
			File.WriteAllText(path, """
				{"scenarios":{"found":[{"key":"contact_name","value":"Sample","isOverridden":true},{"key":"client_id","value":"local-only"}],"other":[{"key":"caller_id_norm","value":"2025550199"}]}}
				""");
			var store = new JsonDynamicVariableStore(path);
			Assert.True(store.TryLoad("found", out var saved));
			var editor = new DynamicVariablesDialogViewModel("Found", saved);
			await editor.SaveAsync();
			store.Save("found", editor.Result!);

			Assert.True(store.TryLoad("found", out var reopened));
			Assert.True(reopened.Single(row => row.Key == "contact_name").IsOverridden);
			var local = reopened.Single(row => row.Key == "client_id");
			Assert.Equal("local-only", local.Value);
			Assert.False(local.IsOverridden);
			Assert.True(store.TryLoad("other", out var other));
			Assert.Equal("2025550199", Assert.Single(other).Value);
		}
		finally
		{
			File.Delete(path);
		}
	}
}
