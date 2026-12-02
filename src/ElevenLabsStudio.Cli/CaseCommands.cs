using System.Text.Json.Nodes;
using ElevenLabsStudio.Infrastructure.Testing;

namespace ElevenLabsStudio.Cli;

internal static class CaseCommands
{
	internal static JsonObject Describe(JsonObject definition)
	{
		var view = definition.DeepClone().AsObject();
		var captured = view["parameter_snapshot"] is JsonObject;
		view.Remove("parameter_snapshot");
		view["parameter_snapshot_status"] = captured ? "captured" : "missing";
		return view;
	}

	internal static JsonObject Draft(string[] args, Func<string?> configuredAgent)
	{
		var options = new Dictionary<string, string>(StringComparer.Ordinal);
		var checks = new JsonArray();
		var facts = new JsonArray();
		for (var i = 0; i < args.Length; i += 2)
		{
			var option = args[i];
			if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
				throw new ArgumentException($"Supply a value for {option}.");
			var value = args[i + 1].Trim();
			switch (option)
			{
				case "--expect":
					AddCheck(value);
					break;
				case "--fact":
					facts.Add(value);
					break;
				case "--prompt" or "--name" or "--agent" or "--branch" or "--scenario" or "--behavior" or "--stop-when":
					if (!options.TryAdd(option, value)) throw new ArgumentException($"Specify {option} only once.");
					break;
				default:
					throw new ArgumentException($"Unknown create option {option}. See studio test create --help.");
			}
		}
		if (!options.TryGetValue("--prompt", out var prompt)) throw new ArgumentException("Supply --prompt with the PO's test request.");
		var agent = options.GetValueOrDefault("--agent") ?? configuredAgent();
		if (string.IsNullOrWhiteSpace(agent))
			throw new ArgumentException("Supply --agent and --branch, or set ElevenLabs:TestAgentId in the Studio settings file.");
		if (!options.TryGetValue("--branch", out var branch))
		{
			if (options.ContainsKey("--agent") && agent != configuredAgent())
				throw new ArgumentException("Supply --branch for the selected agent.");
			branch = TestCaseLibrary.DefaultBranchId;
		}
		if (checks.Count == 0) AddCheck(prompt);
		var definition = new JsonObject
		{
			["schema_version"] = 1, ["name"] = options.GetValueOrDefault("--name", prompt), ["prompt"] = prompt,
			["target"] = new JsonObject { ["agent_id"] = agent, ["branch_id"] = branch },
			["scenario"] = new JsonObject { ["key"] = options.GetValueOrDefault("--scenario", "found") },
			["checks"] = checks
		};
		var caller = new JsonObject();
		if (facts.Count > 0) caller["facts"] = facts;
		if (options.TryGetValue("--behavior", out var behavior)) caller["behavior"] = behavior;
		if (caller.Count > 0) definition["caller"] = caller;
		if (options.TryGetValue("--stop-when", out var stopWhen)) definition["stop_when"] = stopWhen;
		return definition;

		void AddCheck(string expectation) =>
			checks.Add(new JsonObject { ["id"] = $"check_{checks.Count + 1}", ["expect"] = expectation });
	}
}
