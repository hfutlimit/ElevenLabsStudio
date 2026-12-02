using System.Text.Json.Nodes;
using ElevenLabsStudio.Cli;

namespace ElevenLabsStudio.UnitTests.Cli;

public sealed class CaseCommandsTests
{
	[Fact]
	public void One_sentence_becomes_a_reusable_goal_and_default_check()
	{
		var draft = CaseCommands.Draft(["--prompt", "Confirm caller recognition"], () => "agent_demo");
		Assert.Equal("Confirm caller recognition", (string?)draft["prompt"]);
		Assert.Equal("Confirm caller recognition", (string?)draft["checks"]![0]!["expect"]);
		Assert.Equal("found", (string?)draft["scenario"]!["key"]);
		Assert.Equal("agent_demo", (string?)draft["target"]!["agent_id"]);
		Assert.Null(draft["target"]!["environment"]);
	}

	[Fact]
	public void Reading_a_case_from_the_cli_reports_snapshot_availability_without_disclosing_private_inputs()
	{
		var definition = CaseCommands.Draft(["--prompt", "Ask whether the caller is recognized"], () => "agent_demo");
		Assert.Equal("missing", (string?)CaseCommands.Describe(definition)["parameter_snapshot_status"]);
		definition["parameter_snapshot"] = JsonNode.Parse("""
			{"caller_number":"+12025550123","overrides":{"secret__password":"sensitive-test-value"}}
			""");
		var view = CaseCommands.Describe(definition);
		Assert.Equal("captured", (string?)view["parameter_snapshot_status"]);
		Assert.False(view.ContainsKey("parameter_snapshot"));
		Assert.DoesNotContain("5550123", view.ToJsonString());
		Assert.DoesNotContain("sensitive-test-value", view.ToJsonString());
		Assert.True(definition.ContainsKey("parameter_snapshot"));
	}

	[Fact]
	public void Agent_can_supply_distinct_observable_checks_and_caller_context()
	{
		var draft = CaseCommands.Draft(["--agent", "a", "--branch", "b", "--name", "After hours", "--prompt", "Check callback",
			"--scenario", "not_found", "--behavior", "Ask for a callback", "--fact", "I have no case number",
			"--expect", "Asks for contact details", "--expect", "Confirms the callback number", "--stop-when", "Number confirmed"],
			() => throw new Exception("Explicit target should work offline"));
		Assert.Equal(2, draft["checks"]!.AsArray().Count);
		Assert.Equal("check_2", (string?)draft["checks"]![1]!["id"]);
		Assert.Equal("I have no case number", (string?)draft["caller"]!["facts"]![0]);
		Assert.Equal("Number confirmed", (string?)draft["stop_when"]);
	}

	[Fact]
	public void Missing_or_ambiguous_inputs_fail_before_a_case_is_saved()
	{
		Assert.Throws<ArgumentException>(() => CaseCommands.Draft(["--name", "test"], () => "a"));
		Assert.Throws<ArgumentException>(() => CaseCommands.Draft(["--prompt", "test", "--prompt", "typo"], () => "a"));
		Assert.Throws<ArgumentException>(() => CaseCommands.Draft(["--prompt", "test"], () => null));
	}

	[Fact]
	public void Run_snapshot_keeps_case_identity_revision_and_scrubbed_original_goal()
	{
		var definition = CaseCommands.Draft(["--prompt", "Recognize +12025550123"], () => "agent_demo");
		definition["case_id"] = "case_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
		definition["revision"] = 2;
		definition["scenario"]!["caller_number"] = "+12025550123";
		var snapshot = SessionCase.FromJson(definition).Snapshot();
		Assert.Equal(definition["case_id"]!.ToString(), snapshot["case_id"]!.ToString());
		Assert.Equal(2, (int)snapshot["revision"]!);
		Assert.Equal("Recognize ***0123", (string?)snapshot["prompt"]);
	}
}
