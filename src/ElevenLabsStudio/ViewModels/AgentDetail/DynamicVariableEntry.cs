using Caliburn.Micro;

namespace ElevenLabsStudio.ViewModels.AgentDetail;

public sealed class DynamicVariableEntry : PropertyChangedBase
{
	private static readonly string[] CallerKeys = ["caller_id", "caller_id_norm", "system__caller_id"];
	private static readonly string[] CalledKeys = ["called_number", "system__called_number"];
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

	public static bool IsPhoneKey(string key)
	{
		var name = key.Trim();
		return CallerKeys.Contains(name, StringComparer.OrdinalIgnoreCase)
			|| CalledKeys.Contains(name, StringComparer.OrdinalIgnoreCase);
	}

	internal static string? FindCallerNumber(IEnumerable<DynamicVariableEntry> rows) =>
		FindPhoneValue(rows, CallerKeys);

	internal static string? FindCalledNumber(IEnumerable<DynamicVariableEntry> rows) =>
		FindPhoneValue(rows, CalledKeys);

	private static string? FindPhoneValue(IEnumerable<DynamicVariableEntry> rows, params string[] aliases)
	{
		foreach (var alias in aliases)
		{
			var row = rows.FirstOrDefault(v => string.Equals(v.Key?.Trim(), alias, StringComparison.OrdinalIgnoreCase));
			if (row is not null) return row.Value;
		}
		return null;
	}
}
