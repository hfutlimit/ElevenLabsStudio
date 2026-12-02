namespace ElevenLabsStudio.Core.Domain;

public sealed class ScenarioParameters
{
	private static readonly string[] CallerKeys = ["caller_number", "caller_id", "caller_id_norm", "system__caller_id"];
	private static readonly string[] CalledKeys = ["called_number", "system__called_number"];

	public ScenarioParameters(IEnumerable<KeyValuePair<string, string?>> phoneInputs,
		IEnumerable<KeyValuePair<string, object?>> overrides)
	{
		var inputs = phoneInputs.ToArray();
		CallerNumber = FindPhone(inputs, CallerKeys);
		CalledNumber = FindPhone(inputs, CalledKeys);

		var selected = new Dictionary<string, object?>(StringComparer.Ordinal);
		foreach (var (key, value) in overrides)
			if (!IsPhoneKey(key)) selected[key.Trim()] = value;
		Overrides = selected;
	}

	public string? CallerNumber { get; }
	public string? CalledNumber { get; }
	public IReadOnlyDictionary<string, object?> Overrides { get; }

	public static bool IsPhoneKey(string key) =>
		CallerKeys.Contains(key.Trim(), StringComparer.OrdinalIgnoreCase) ||
		CalledKeys.Contains(key.Trim(), StringComparer.OrdinalIgnoreCase);

	public IReadOnlyDictionary<string, object?> Merge(IReadOnlyDictionary<string, object?> webhook)
	{
		var merged = new Dictionary<string, object?>(webhook, StringComparer.Ordinal);
		foreach (var (key, value) in Overrides) merged[key] = value;
		return merged;
	}

	private static string? FindPhone(KeyValuePair<string, string?>[] inputs, string[] aliases)
	{
		foreach (var alias in aliases)
			foreach (var (key, value) in inputs)
				if (string.Equals(key.Trim(), alias, StringComparison.OrdinalIgnoreCase)) return value;
		return null;
	}
}
