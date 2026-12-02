using System.IO;
using System.Text.Json.Nodes;
using ElevenLabsStudio.Infrastructure.Testing;
using ElevenLabsStudio.ViewModels.AgentDetail;
using FluentAssertions;

namespace ElevenLabsStudio.UnitTests.ViewModels;

public sealed class TestsTabViewModelTests : IDisposable
{
	private readonly string _root = Directory.CreateTempSubdirectory().FullName;
	public void Dispose() => Directory.Delete(_root, true);

	[Fact]
	public void One_sentence_creates_a_shared_test_with_the_current_branch_and_agent_handoff()
	{
		var vm = new TestsTabViewModel("agent_a", () => "branch_a", _root, cliDirectory: _root) { Prompt = "Verify that the caller is recognized." };
		vm.SaveCase();
		var saved = new TestCaseLibrary(_root).List("agent_a").Should().ContainSingle().Which;
		saved["target"]!["branch_id"]!.ToString().Should().Be("branch_a");
		saved["checks"]![0]!["expect"]!.ToString().Should().Be(vm.Prompt);
		vm.AgentInstructions().Should().Contain($"studio test session --case-id {saved["case_id"]}");
		vm.RunSummary.Should().Be("No runs yet.");
	}

	[Fact]
	public void Creation_prompt_targets_current_agent_and_branch_before_any_cases_exist()
	{
		var vm = new TestsTabViewModel("agent_test", () => "branch_test", _root, cliDirectory: _root)
		{
			Prompt = "来电人未被识别，需要帮助。", Scenario = "not_found"
		};
		vm.CreationInstructions().Should().Contain(vm.Prompt).And.Contain("studio test create --prompt")
			.And.Contain("--agent 'agent_test' --branch 'branch_test' --scenario not_found --expect")
			.And.Contain("title, prompt, caller facts, behavior, stop condition and checks in English")
			.And.Contain("translate it faithfully").And.Contain("Only start a session if I ask");
		new TestCaseLibrary(_root).List().Should().BeEmpty();
	}

	[Fact]
	public void Both_prompts_use_the_bundled_cli_when_it_is_installed_beside_Studio()
	{
		var folder = Directory.CreateDirectory(Path.Combine(_root, "PO's installation")).FullName;
		var executable = Path.Combine(folder, "studio.exe");
		File.WriteAllText(executable, "");
		var vm = new TestsTabViewModel("agent_test", () => "branch_test", _root, cliDirectory: folder) { Prompt = "Test caller" };
		var invocation = "& '" + executable.Replace("'", "''") + "' test ";
		vm.CreationInstructions().Should().Contain(invocation + "create");
		vm.SaveCase();
		vm.AgentInstructions().Should().Contain(invocation + "session").And.Contain(invocation + "record")
			.And.Contain("assessment reason in English").And.Contain("evidence in its original language");
	}

	[Theory]
	[InlineData(false, "No parameters captured")]
	[InlineData(true, "Legacy case")]
	public void Missing_and_legacy_parameters_can_be_captured_after_saving_without_losing_draft_edits(bool legacy, string status)
	{
		var vm = new TestsTabViewModel("agent_test", () => "branch_test", _root) { Prompt = "Recognize caller" };
		vm.SaveCase();
		var id = vm.SelectedCase!.Id;
		var library = new TestCaseLibrary(_root);
		if (legacy)
		{
			var definition = library.Get(id);
			definition.Remove("parameter_snapshot");
			File.WriteAllText(Path.Combine(_root, "test-cases", id + ".json"), definition.ToJsonString());
			vm.RefreshCases();
		}
		vm.ParameterSummary.Should().Contain(status);
		vm.CanCopyForAgent.Should().BeFalse();
		File.WriteAllText(Path.Combine(_root, "dynamic-variables.json"), """
			{"scenarios":{"found":[{"key":"caller_id","value":"12125551234"},{"key":"system__called_number","value":"12125555678"},
			{"key":"access_token","value":"do-not-display","isOverridden":true}]}}
			""");
		vm.Name = "Unsaved test name";
		vm.CanCaptureParameters.Should().BeFalse();
		vm.CaptureParameters();
		vm.Name.Should().Be("Unsaved test name");
		library.Get(id)["revision"]!.GetValue<int>().Should().Be(1);
		vm.SaveCase();
		vm.CanCaptureParameters.Should().BeTrue();
		vm.ParameterSummary.Should().Contain(status);
		vm.CaptureParameters();
		vm.CanCopyForAgent.Should().BeTrue();
		vm.ParameterSummary.Should().Contain("Revision 3").And.Contain("1234").And.Contain("5678")
			.And.Contain("1 captured override").And.NotContain("1212555").And.NotContain("access_token").And.NotContain("do-not-display");
	}

	[Fact]
	public void Opening_a_cli_case_and_editing_its_name_preserves_target_and_extended_fields()
	{
		var library = new TestCaseLibrary(_root);
		var definition = JsonNode.Parse("""
			{"schema_version":1,"name":"First","prompt":"Test greeting","target":{"agent_id":"agent_a","branch_id":"branch_from_cli"},
			 "scenario":{"key":"not_found"},"opening":"caller_first","caller":{"behavior":"Ask once","facts":["One fact\nwith a newline"]},
			 "checks":[{"id":"greeting","expect":"Greets caller\nand asks their name."}],"limits":{"max_turns":3}}
			""")!.AsObject();
		var original = library.Save(definition);
		var vm = new TestsTabViewModel("agent_a", () => "other_branch", _root);
		vm.RefreshCases();
		vm.Name = "Updated";
		vm.RefreshCases();
		vm.Name.Should().Be("Updated");
		vm.SaveCase();
		var updated = library.Get(original["case_id"]!.ToString());
		foreach (var field in new[] { "case_id", "target", "scenario", "caller", "opening", "checks", "limits" })
			JsonNode.DeepEquals(original[field], updated[field]).Should().BeTrue(field);
		updated["name"]!.ToString().Should().Be("Updated");
		updated["revision"]!.GetValue<int>().Should().Be(2);
	}

	[Fact]
	public void Edited_case_keeps_the_previous_runs_original_checks_and_evidence()
	{
		var vm = new TestsTabViewModel("agent_a", () => "branch_a", _root) { Prompt = "Recognizes the caller" };
		vm.SaveCase();
		var original = new TestCaseLibrary(_root).Get(vm.SelectedCase!.Id);
		var run = Directory.CreateDirectory(Path.Combine(_root, "test-runs", "run_first"));
		File.WriteAllText(Path.Combine(run.FullName, "case.json"), original.ToJsonString());
		vm.Expectations = "Offers assistance";
		vm.SaveCase();
		vm.RunSummary.Should().Contain("awaiting review").And.Contain("revision 1");
		vm.RunEvidence.Should().Contain("Recognizes the caller").And.NotContain("Offers assistance");
	}
}
