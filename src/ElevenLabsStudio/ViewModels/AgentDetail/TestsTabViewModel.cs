using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using ElevenLabsStudio.Core.MVVM;
using ElevenLabsStudio.Infrastructure.Testing;

namespace ElevenLabsStudio.ViewModels.AgentDetail;

public sealed record TestCaseChoice(string Id, string Name);

public sealed class TestsTabViewModel(string agentId, Func<string> currentBranch, string? studioRoot = null, string? cliDirectory = null) : ScreenBase
{
	private readonly TestCaseLibrary _library = new(studioRoot);
	private readonly TestRunHistory _history = new(studioRoot);
	private JsonObject? _original;
	private IReadOnlyList<TestCaseChoice> _cases = [];
	private TestCaseChoice? _selected;
	private bool _dirty;
	private string _name = "", _prompt = "", _scenario = "found", _behavior = "", _facts = "", _expectations = "", _stopWhen = "";
	private string _notice = "", _runSummary = "No runs yet.", _runEvidence = "";

	public IReadOnlyList<string> Scenarios { get; } = ["found", "not_found"];
	public IReadOnlyList<TestCaseChoice> Cases => _cases;
	public TestCaseChoice? SelectedCase
	{
		get => _selected;
		set
		{
			if (value is null || value == _selected || _dirty) return;
			WithFeedback(() => Load(_library.Get(value.Id)));
		}
	}

	public string Name { get => _name; set => Edit(ref _name, value); }
	public string Prompt { get => _prompt; set => Edit(ref _prompt, value); }
	public string Scenario { get => _scenario; set => Edit(ref _scenario, value); }
	public string Behavior { get => _behavior; set => Edit(ref _behavior, value); }
	public string Facts { get => _facts; set => Edit(ref _facts, value); }
	public string Expectations { get => _expectations; set => Edit(ref _expectations, value); }
	public string StopWhen { get => _stopWhen; set => Edit(ref _stopWhen, value); }
	public string Notice { get => _notice; private set => Set(ref _notice, value); }
	public string RunSummary { get => _runSummary; private set => Set(ref _runSummary, value); }
	public string RunEvidence { get => _runEvidence; private set => Set(ref _runEvidence, value); }
	public bool HasRunEvidence => RunEvidence.Length > 0;
	public bool IsClean => !_dirty;
	public bool CanSaveCase => _dirty && !string.IsNullOrWhiteSpace(Prompt);
	public bool CanDiscardChanges => _dirty;
	public bool CanCaptureParameters => !_dirty && _selected is not null;
	public bool CanCopyForAgent => CanCaptureParameters && _original?["parameter_snapshot"] is JsonObject;
	public string CaptureLabel => _original?["parameter_snapshot"] is JsonObject ? "Recapture parameters" : "Capture parameters";
	public string ParameterSummary
	{
		get
		{
			if (_original is null || _original["scenario"]?["key"]?.ToString() != Scenario)
				return $"Saving captures the current {Scenario} parameters if a caller number is available.";
			if (_original["parameter_snapshot"] is not JsonObject snapshot)
			{
				var status = _original.ContainsKey("parameter_snapshot") ? "No parameters captured." : "Legacy case without captured parameters.";
				return $"{status} Set the caller number in New Conversation, then capture the parameters here to run this case.";
			}
			var caller = MaskedNumber(snapshot["caller_number"]);
			var called = snapshot["called_number"] is { } number ? $" · Called {MaskedNumber(number)}" : "";
			var count = (snapshot["overrides"] as JsonObject)?.Count ?? 0;
			return $"Revision {_original["revision"]} · Caller {caller}{called} · {count} captured override{(count == 1 ? "" : "s")}";
		}
	}

	private static string MaskedNumber(JsonNode? number)
	{
		var digits = string.Concat((number?.ToString() ?? "").Where(char.IsAsciiDigit));
		return digits.Length > 4 ? $"••••{digits[^4..]}" : "••••";
	}

	public void RefreshCases() => WithFeedback(() =>
	{
		var definitions = _library.List(agentId);
		ReplaceChoices(definitions);
		if (!_dirty)
		{
			Load(definitions.FirstOrDefault(d => d["case_id"]?.ToString() == _selected?.Id) ?? definitions.FirstOrDefault());
		}
		else
		{
			ReadHistory();
		}
	});

	public void NewCase()
	{
		if (!_dirty) Load(null);
	}

	public void DiscardChanges() => WithFeedback(() => Load(_selected is null ? null : _library.Get(_selected.Id)));

	public void CaptureParameters() => WithFeedback(() =>
	{
		if (!CanCaptureParameters || _original is null) return;
		var saved = _library.Save(_original, refreshParameters: true);
		Load(saved);
		Notice = $"Captured the current {Scenario} parameters in revision {saved["revision"]}.";
	});

	public void SaveCase() => WithFeedback(() =>
	{
		if (!CanSaveCase) return;
		var definition = _original?.DeepClone().AsObject() ?? new JsonObject
		{
			["schema_version"] = 1,
			["target"] = new JsonObject { ["agent_id"] = agentId, ["branch_id"] = currentBranch() },
			["scenario"] = new JsonObject()
		};
		definition["name"] = string.IsNullOrWhiteSpace(Name) ? Prompt.Trim().Split('\n')[0].Trim() : Name.Trim();
		definition["prompt"] = Prompt.Trim();
		definition["scenario"]!["key"] = Scenario;
		var caller = definition["caller"]?.AsObject() ?? new JsonObject();
		if (caller.Parent is null) definition["caller"] = caller;
		WriteOptional(caller, "behavior", Behavior);
		if (Joined(caller["facts"] as JsonArray) != Facts)
			caller["facts"] = new JsonArray(Lines(Facts).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
		WriteOptional(definition, "stop_when", StopWhen);
		var previous = (definition["checks"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
		if (previous.Count == 0 || string.Join(Environment.NewLine, previous.Select(c => c["expect"])) != Expectations)
		{
			var checks = new JsonArray();
			foreach (var expected in string.IsNullOrWhiteSpace(Expectations) ? [Prompt.Trim()] : Lines(Expectations))
			{
				var match = previous.FirstOrDefault(c => c["expect"]?.ToString() == expected);
				if (match is not null) previous.Remove(match);
				checks.Add(match?.DeepClone() ?? new JsonObject { ["id"] = $"check_{Guid.NewGuid():N}", ["expect"] = expected });
			}
			definition["checks"] = checks;
		}
		var saved = _library.Save(definition);
		Load(saved);
		ReplaceChoices(_library.List(agentId));
		Notice = $"Saved revision {saved["revision"]}.";
	});

	public void CopyForAgent()
	{
		if (!CanCopyForAgent) return;
		CopyInstructions(AgentInstructions(), "Copied. Paste into your agent to run this test.");
	}

	public void CopyCreationPrompt() =>
		CopyInstructions(CreationInstructions(), "Copied. Add what you want to test and send the prompt to your agent.");

	public string CreationInstructions()
	{
		var request = _selected is null && !string.IsNullOrWhiteSpace(Prompt) ? Prompt.Trim() : "[Describe what you want to test]";
		return $"""
			I want to save a Phone Agent test for this request:
			{request}

			Use the Studio CLI to create a local case. Write the title, prompt, caller facts, behavior, stop condition and checks in English. If my request is in Chinese or another language, translate it faithfully and retain names and identifiers.
			Choose the matching saved caller scenario (found or not_found) and add one --expect per observable outcome. The case captures the saved scenario parameters; tell me if I need to capture missing parameters before running.
			PowerShell example: {CliCommand()} test create --prompt '<test request in English>' --name '<English title>' --agent {Quote(agentId)} --branch {Quote(currentBranch())} --scenario {Scenario} --expect '<observable outcome>'
			Return the saved case ID and the checks for review. Only start a session if I ask to run the test.
			""";
	}

	private void CopyInstructions(string instructions, string confirmation)
	{
		try
		{
			Clipboard.SetText(instructions);
			Notice = confirmation;
		}
		catch (System.Runtime.InteropServices.ExternalException)
		{
			Notice = "The clipboard is busy. Try copying the prompt again.";
		}
	}

	public string AgentInstructions()
	{
		if (_selected is null) throw new InvalidOperationException("Save this case first.");
		var cli = CliCommand();
		return $"""
			Read the test with `{cli} test show {_selected.Id}`, then run `{cli} test session --case-id {_selected.Id}` in PowerShell.
			Run with the parameters captured in this case. If the snapshot is missing, ask the PO to capture it in Studio.
			Keep the same process open. Act as the caller, following the saved prompt, caller instructions and stop condition.
			Send one JSONL say command after each turn_ready, then stop when the scenario is complete.
			Read `{cli} test result <run-id>`. Judge each saved check against the evidence, marking missing evidence inconclusive.
			In verdict.json, include a checks array with each original id, status (passed, failed or inconclusive), reason, and supporting seqs, effective_keys or tool_call_ids from the result.
			Write each assessment reason in English. Quote verbatim conversation evidence in its original language.
			Use `{cli} test record <run-id> --file verdict.json` to save the judgments. Report each outcome and cite the relevant evidence to the PO.
			""";
	}

	private string CliCommand()
	{
		var executable = Path.Combine(cliDirectory ?? AppContext.BaseDirectory, "studio.exe");
		return File.Exists(executable) ? $"& {Quote(Path.GetFullPath(executable))}" : "studio";
	}

	private static string Quote(string argument) => "'" + argument.Replace("'", "''") + "'";

	private void ReplaceChoices(IReadOnlyList<JsonObject> definitions)
	{
		_cases = definitions.Select(d => new TestCaseChoice(d["case_id"]!.ToString(), d["name"]!.ToString())).ToList();
		NotifyOfPropertyChange(nameof(Cases));
		NotifyOfPropertyChange(nameof(SelectedCase));
	}

	private void Load(JsonObject? definition)
	{
		_original = definition;
		_selected = definition is null ? null : new(definition["case_id"]!.ToString(), definition["name"]!.ToString());
		_name = definition?["name"]?.ToString() ?? "";
		_prompt = definition?["prompt"]?.ToString() ?? "";
		_scenario = definition?["scenario"]?["key"]?.ToString() ?? "found";
		_behavior = definition?["caller"]?["behavior"]?.ToString() ?? "";
		_facts = Joined(definition?["caller"]?["facts"] as JsonArray);
		_expectations = string.Join(Environment.NewLine, (definition?["checks"] as JsonArray)?.Select(c => c?["expect"]) ?? []);
		_stopWhen = definition?["stop_when"]?.ToString() ?? "";
		_dirty = false;
		Notice = "";
		Refresh();
		ReadHistory();
	}

	private void ReadHistory()
	{
		RunSummary = "No runs yet.";
		RunEvidence = "";
		NotifyOfPropertyChange(nameof(HasRunEvidence));
		if (_selected is null || _history.Latest(_selected.Id) is not { } run) return;
		var when = DateTimeOffset.TryParse(run["utc"]?.ToString(), out var date) ? date.ToLocalTime().ToString("g") : "";
		var status = run["status"]?.ToString()?.Replace('_', ' ');
		RunSummary = $"{status} · {when} · revision {run["revision"]}";
		var details = new List<string> { run["run_id"]!.ToString() };
		foreach (var check in (run["checks"] as JsonArray)?.OfType<JsonObject>() ?? [])
		{
			details.Add($"\n{check["status"] ?? JsonValue.Create("awaiting review")} · {check["expect"]}");
			if (check["reason"]?.ToString() is { Length: > 0 } reason) details.Add(reason);
			foreach (var quote in (check["quotes"] as JsonArray) ?? []) details.Add($"“{quote}”");
		}
		RunEvidence = string.Join(Environment.NewLine, details);
		NotifyOfPropertyChange(nameof(HasRunEvidence));
	}

	private void Edit(ref string field, string value, [CallerMemberName] string property = "")
	{
		if (!Set(ref field, value, property)) return;
		_dirty = true;
		Notice = "Unsaved changes";
		NotifyOfPropertyChange(nameof(IsClean));
		NotifyOfPropertyChange(nameof(CanSaveCase));
		NotifyOfPropertyChange(nameof(CanDiscardChanges));
		NotifyOfPropertyChange(nameof(CanCopyForAgent));
		NotifyOfPropertyChange(nameof(CanCaptureParameters));
		if (property == nameof(Scenario)) NotifyOfPropertyChange(nameof(ParameterSummary));
	}

	private void WithFeedback(Action action)
	{
		try { action(); }
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or InvalidDataException)
		{
			Notice = ex.Message;
		}
	}

	private static void WriteOptional(JsonObject target, string key, string text)
	{
		if (string.IsNullOrWhiteSpace(text)) target.Remove(key);
		else target[key] = text.Trim();
	}

	private static string Joined(JsonArray? values) => string.Join(Environment.NewLine, values?.Select(v => v?.ToString()) ?? []);
	private static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
