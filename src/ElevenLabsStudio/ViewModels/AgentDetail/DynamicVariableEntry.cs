using Caliburn.Micro;
using ElevenLabsStudio.Core.Domain;

namespace ElevenLabsStudio.ViewModels.AgentDetail;

public sealed class DynamicVariableEntry : PropertyChangedBase
{
	private string _key;
	private string _value;
	private bool _isOverridden;

	public DynamicVariableEntry(string key, string value, bool isOverridden = false)
	{
		_key = key;
		_value = value;
		_isOverridden = isOverridden;
	}

	public string Key
	{
		get => _key;
		set => Set(ref _key, value);
	}

	public string Value
	{
		get => _value;
		set => Set(ref _value, value);
	}

	public bool IsOverridden
	{
		get => _isOverridden;
		set => Set(ref _isOverridden, value);
	}

	public DynamicVariableEntry Copy() => new(Key, Value, IsOverridden);

	public static bool IsPhoneKey(string key) => ScenarioParameters.IsPhoneKey(key);

	internal static string? FindCallerNumber(IEnumerable<DynamicVariableEntry> rows) =>
		ToScenarioParameters(rows).CallerNumber;

	internal static string? FindCalledNumber(IEnumerable<DynamicVariableEntry> rows) =>
		ToScenarioParameters(rows).CalledNumber;

	internal static ScenarioParameters ToScenarioParameters(IEnumerable<DynamicVariableEntry> rows)
	{
		var entries = rows.ToArray();
		return new ScenarioParameters(entries.Select(v => KeyValuePair.Create<string, string?>(v.Key, v.Value)),
			entries.Where(v => v.IsOverridden).Select(v => KeyValuePair.Create<string, object?>(v.Key, v.Value)));
	}
}
