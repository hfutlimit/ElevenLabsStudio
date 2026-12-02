using System.IO;
using System.Text.Json.Nodes;
using ElevenLabsStudio.Cli;
using ElevenLabsStudio.ViewModels.AgentDetail;

namespace ElevenLabsStudio.UnitTests.Cli;

public sealed class SessionCaseTests
{
	private const string Example = """
		{
			"schema_version": 1,
			"target": {"agent_id":"agent_demo","branch_id":"branch_demo"},
			"scenario": {"key":"unknown","caller_number":"+12025550123","called_number":"2025550198"},
			"caller": {"facts":["The contact number is +1 (202) 555-0123."],"behavior":"Give a name if asked."},
			"checks": [{"id":"name","expect":"Only ask once."}],
			"stop_when":"The agent starts helping."
		}
		""";

	private static SessionCase Read(string json)
	{
		var path = Path.GetTempFileName();
		try
		{
			File.WriteAllText(path, json);
			return SessionCase.Load(path);
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Fact]
	public void Legacy_number_aliases_and_selected_edits_produce_the_same_WPF_and_CLI_inputs()
	{
		var ui = DynamicVariableEntry.ToScenarioParameters([
			new("system__caller_id", "older"), new("caller_id_norm", "2025550111", true),
			new("system__called_number", "2025550199"), new("called_number", "2025550100"),
			new("support_status", "", true), new("lookup_status", "local draft")
		]);
		var cli = Read("""
			{"schema_version":1, "target":{"environment":"staging","agent_id":"agent_1","branch_id":"branch_1"},
			 "scenario":{"key":"found","caller_id_norm":"2025550111","system__caller_id":"older",
			  "system__called_number":"2025550199","called_number":"2025550100","overrides":{"support_status":""}}}
			""");
		var webhook = new Dictionary<string, object?> { ["lookup_status"] = "found", ["count"] = 2L, ["caller_id_norm"] = "from webhook" };
		Assert.Equal("2025550111", cli.CallerNumber);
		Assert.Equal(cli.CallerNumber, ui.CallerNumber);
		Assert.Equal("2025550100", cli.CalledNumber);
		Assert.Equal(cli.CalledNumber, ui.CalledNumber);
		Assert.Equal(ui.Merge(webhook), cli.Merge(webhook));
	}

	[Fact]
	public void Scrubbing_free_text_preserves_ordinary_words_and_display_times()
	{
		const string text = "I need basic information. Support opens 2026-11-23T12:00:00-05:00.";
		Assert.Equal(text, SessionCase.RedactText(text));
		foreach (var credential in new[]
		{
			"apiKey=example-value", "Bearer example-value", "wss://test.example/session?token=example-value",
			"https://test.example/session?X-Amz-Signature=example-value"
		})
			Assert.DoesNotContain("example-value", SessionCase.RedactText(credential));
	}

	[Fact]
	public void Echoed_numeric_secret_values_are_hidden_without_corrupting_ordinary_words()
	{
		var scenario = Read(Example);
		scenario.Merge(new Dictionary<string, object?> { ["secret__pin"] = 4567L, ["secret__test_token"] = "a" });
		Assert.Equal("The PIN is [redacted].", scenario.RedactSessionText("The PIN is 4567."));
		Assert.Equal("caller", scenario.RedactSessionText("caller"));
	}

	[Fact]
	public void Known_national_phone_numbers_remain_masked_when_a_speaker_changes_the_spacing()
	{
		var scenario = Read(Example.Replace("2025550198", "020 7946 0958"));
		scenario.Merge(new Dictionary<string, object?>());
		Assert.Equal("Please call ***0958.", scenario.RedactSessionText("Please call (020) 7946-0958."));
		var remote = SessionCase.CreateRedactor(new JsonObject { ["system__called_number"] = "02079460958" });
		Assert.Equal("Please call ***0958.", remote("Please call 020 7946 0958."));
	}

	[Fact]
	public void Explicit_overrides_preserve_null_empty_and_webhook_types_and_exclude_phone_inputs()
	{
		var json = JsonNode.Parse(Example)!;
		json["scenario"]!["overrides"] = JsonNode.Parse("""
			{" lookup_status ":"","support_status":null," SYSTEM__CALLED_NUMBER ":"invalid","caller_id_norm":"invalid","caller_number":"invalid"}
			""");
		var scenario = Read(json.ToJsonString());
		var values = scenario.Merge(new Dictionary<string, object?>
		{
			["lookup_status"] = "found", ["support_status"] = "open", ["count"] = 28L, ["caller_id_norm"] = "normalized"
		});

		Assert.Equal("", values["lookup_status"]);
		Assert.Null(values["support_status"]);
		Assert.Equal(28L, values["count"]);
		Assert.Equal("normalized", values["caller_id_norm"]);
		Assert.False(values.ContainsKey("SYSTEM__CALLED_NUMBER"));
		Assert.False(values.ContainsKey("caller_number"));
		Assert.Equal("+12025550123", scenario.CallerNumber);
		Assert.Equal("2025550198", scenario.CalledNumber);
		var evidence = scenario.EffectiveEvidence(values);
		Assert.Equal("", (string?)evidence["lookup_status"]!["value"]);
		Assert.Equal("override", (string?)evidence["support_status"]!["source"]);
		Assert.True(evidence["support_status"]!.AsObject().ContainsKey("value"));
		Assert.Null(evidence["support_status"]!["value"]);
	}

	[Fact]
	public void Evidence_contains_only_displayable_variables_and_scrubbed_case_context()
	{
		var scenario = Read(Example);
		var merged = scenario.Merge(new Dictionary<string, object?>
		{
			["lookup_status"] = "not_found", ["secret__identity"] = "privileged-example",
			["signed_url"] = "wss://example.com/?token=example", ["contact_name"] = "Private name"
		});
		var effective = scenario.EffectiveEvidence(merged);
		Assert.Equal("lookup_status", Assert.Single(effective).Key);
		Assert.Equal("webhook", (string?)effective["lookup_status"]!["source"]);
		Assert.Equal("not_found", (string?)effective["lookup_status"]!["value"]);
		Assert.DoesNotContain("privileged-example", scenario.RedactSessionText("The value is privileged-example."));
		var snapshot = scenario.Snapshot();
		Assert.DoesNotContain("20255501", snapshot.ToJsonString());
		Assert.DoesNotContain("555-0123", (string?)snapshot["caller"]!["facts"]![0]);
		Assert.False(snapshot["target"]!.AsObject().ContainsKey("environment"));
		Assert.Equal("development", (string?)snapshot["scenario"]!["webhook_environment"]);
		Assert.Equal("Only ask once.", (string?)snapshot["checks"]![0]!["expect"]);
		Assert.Equal("The agent starts helping.", (string?)snapshot["stop_when"]);
		Assert.False(scenario.CallerFirst);
		Assert.Equal(10, scenario.MaxTurns);
		Assert.Equal(30, scenario.TurnTimeoutSeconds);
		Assert.Equal(180, scenario.MaxDurationSeconds);
	}

	[Theory]
	[InlineData("target","environment"," ")]
	[InlineData("target","agent_id"," ")]
	[InlineData("scenario","key","")]
	[InlineData("scenario","caller_number","")]
	public void Invalid_required_fields_fail_before_connecting(string section, string key, string value)
	{
		var json = JsonNode.Parse(Example)!;
		json[section]![key] = value;
		Assert.ThrowsAny<ArgumentException>(() => Read(json.ToJsonString()));
	}

	[Fact]
	public void A_nonpositive_wait_limit_is_rejected()
	{
		var json = JsonNode.Parse(Example)!;
		json["limits"] = new JsonObject { ["turn_timeout_s"] = 0 };
		Assert.ThrowsAny<ArgumentException>(() => Read(json.ToJsonString()));
	}
}
