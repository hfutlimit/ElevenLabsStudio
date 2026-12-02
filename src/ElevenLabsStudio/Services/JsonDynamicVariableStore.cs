using System.IO;
using System.Text.Json;
using ElevenLabsStudio.Infrastructure.Testing;
using ElevenLabsStudio.ViewModels.AgentDetail;

namespace ElevenLabsStudio.Services;

public interface IDynamicVariableStore
{
	bool TryLoad(string scenarioKey, out IReadOnlyList<DynamicVariableEntry> variables);

	/// <returns>The original file's backup path when a damaged file was replaced; otherwise null.</returns>
	string? Save(string scenarioKey, IReadOnlyList<DynamicVariableEntry> variables);
}

/// <summary>
/// Per-user JSON file of edited scenario parameters. Built-in scenario
/// defaults stay in code; this file only appears after a save.
/// </summary>
public sealed class JsonDynamicVariableStore : IDynamicVariableStore
{
	private static readonly Lock SaveLock = new();

	private readonly string _path;

	public JsonDynamicVariableStore(string? path = null)
	{
		_path = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
	}

	public static string DefaultPath { get; } = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
		"ElevenLabsStudio",
		"dynamic-variables.json");

	public bool TryLoad(string scenarioKey, out IReadOnlyList<DynamicVariableEntry> variables)
	{
		variables = [];
		if (!File.Exists(_path)) return false;
		StudioScenarioFile file;
		try
		{
			file = StudioScenarioFile.Read(_path);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			return false;
		}

		variables = file.GetRows(scenarioKey)
			.Select(row => new DynamicVariableEntry(row.Key, row.Value ?? string.Empty, row.IsOverridden))
			.ToArray();
		return variables.Count > 0;
	}

	public string? Save(string scenarioKey, IReadOnlyList<DynamicVariableEntry> variables)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(scenarioKey);
		lock (SaveLock)
		{
			var exists = File.Exists(_path);
			string? backupPath = null;
			StudioScenarioFile file;
			try
			{
				file = exists ? StudioScenarioFile.Read(_path) : new StudioScenarioFile();
			}
			catch (JsonException)
			{
				backupPath = $"{Path.GetFullPath(_path)}.{Guid.NewGuid():N}.bak";
				file = new StudioScenarioFile();
			}
			file.Scenarios ??= new Dictionary<string, List<StudioScenarioRow>>(StringComparer.Ordinal);
			file.Scenarios[scenarioKey] = variables
				.Select(v => new StudioScenarioRow(v.Key, v.Value, v.IsOverridden))
				.ToList();
			var directory = Path.GetDirectoryName(Path.GetFullPath(_path))!;
			Directory.CreateDirectory(directory);
			var tempPath = Path.Combine(directory, Path.GetRandomFileName());
			var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
			try
			{
				using (stream)
					JsonSerializer.Serialize(stream, file, StudioScenarioFile.JsonOptions);
				if (exists)
					File.Replace(tempPath, _path, backupPath);
				else
					File.Move(tempPath, _path);
			}
			finally
			{
				File.Delete(tempPath);
			}
			return backupPath;
		}
	}

}
