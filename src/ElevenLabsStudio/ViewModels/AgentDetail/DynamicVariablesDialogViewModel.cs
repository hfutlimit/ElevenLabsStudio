using Caliburn.Micro;
using ElevenLabsStudio.Core.MVVM;

namespace ElevenLabsStudio.ViewModels.AgentDetail;

public sealed class DynamicVariablesDialogViewModel : ScreenBase
{
	private string? _error;
	private string _callerNumber;
	private readonly string? _calledNumber;

	public DynamicVariablesDialogViewModel(string scenarioName, IEnumerable<DynamicVariableEntry> variables)
	{
		DisplayName = $"Dynamic variables — {scenarioName}";
		ScenarioName = scenarioName;
		var rows = variables.ToArray();
		_callerNumber = DynamicVariableEntry.FindCallerNumber(rows) ?? string.Empty;
		_calledNumber = DynamicVariableEntry.FindCalledNumber(rows);
		DynamicVariables.AddRange(rows.Where(v => !DynamicVariableEntry.IsPhoneKey(v.Key)).Select(v => v.Copy()));
	}

	public string ScenarioName { get; }
	public BindableCollection<DynamicVariableEntry> DynamicVariables { get; } = new();
	public IReadOnlyList<DynamicVariableEntry>? Result { get; private set; }
	public string CallerNumber
	{
		get => _callerNumber;
		set => Set(ref _callerNumber, value);
	}

	public string? Error
	{
		get => _error;
		private set => Set(ref _error, value);
	}

	public void AddVariable()
	{
		var index = DynamicVariables.Count + 1;
		while (DynamicVariables.Any(v => string.Equals(v.Key, $"var{index}", StringComparison.Ordinal)))
			index++;
		DynamicVariables.Add(new DynamicVariableEntry($"var{index}", string.Empty));
		Error = null;
	}

	public void RemoveVariable(DynamicVariableEntry? variable)
	{
		if (variable is null) return;
		DynamicVariables.Remove(variable);
		Error = null;
	}

	public async Task SaveAsync()
	{
		Error = null;
		var keys = new HashSet<string>(StringComparer.Ordinal);
		foreach (var variable in DynamicVariables)
		{
			if (string.IsNullOrWhiteSpace(variable.Key))
			{
				Error = "Variable names cannot be empty.";
				return;
			}
			var key = variable.Key.Trim();
			if (DynamicVariableEntry.IsPhoneKey(key))
			{
				Error = $"'{key}' is reserved for webhook phone inputs.";
				return;
			}
			if (!keys.Add(key))
			{
				Error = $"Variable '{key}' is duplicated.";
				return;
			}
		}
		var result = new List<DynamicVariableEntry> { new("caller_id", CallerNumber.Trim()) };
		if (_calledNumber is not null)
			result.Add(new DynamicVariableEntry("called_number", _calledNumber));
		result.AddRange(DynamicVariables.Select(v => new DynamicVariableEntry(v.Key.Trim(), v.Value, v.IsOverridden)));
		Result = result;
		await TryCloseAsync(true);
	}

	public Task CancelAsync() => TryCloseAsync(false);
}
