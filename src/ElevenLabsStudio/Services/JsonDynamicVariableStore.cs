using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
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
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	};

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
		DynamicVariableFile file;
		try
		{
			file = ReadFile();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			return false;
		}

		if (file.Scenarios is null || !file.Scenarios.TryGetValue(scenarioKey, out var rows) || rows is null)
			return false;
		variables = rows
			.Where(row => !string.IsNullOrWhiteSpace(row.Key))
			.Select(row => new DynamicVariableEntry(row.Key.Trim(), row.Value ?? string.Empty, row.IsOverridden))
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
			DynamicVariableFile file;
			try
			{
				file = exists ? ReadFile() : new DynamicVariableFile();
			}
			catch (JsonException)
			{
				backupPath = $"{Path.GetFullPath(_path)}.{Guid.NewGuid():N}.bak";
				file = new DynamicVariableFile();
			}
			file.Scenarios ??= new Dictionary<string, List<DynamicVariableRow>>(StringComparer.Ordinal);
			file.Scenarios[scenarioKey] = variables
				.Select(v => new DynamicVariableRow { Key = v.Key, Value = v.Value, IsOverridden = v.IsOverridden })
				.ToList();
			var directory = Path.GetDirectoryName(Path.GetFullPath(_path))!;
			Directory.CreateDirectory(directory);
			var tempPath = Path.Combine(directory, Path.GetRandomFileName());
			var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
			try
			{
				using (stream)
					JsonSerializer.Serialize(stream, file, JsonOptions);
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

	private DynamicVariableFile ReadFile()
	{
		using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		return JsonSerializer.Deserialize<DynamicVariableFile>(stream, JsonOptions)
			?? throw new JsonException("Expected a scenario parameters object.");
	}

	private sealed class DynamicVariableFile
	{
		public Dictionary<string, List<DynamicVariableRow>> Scenarios { get; set; } =
			new(StringComparer.Ordinal);
	}

	private sealed class DynamicVariableRow
	{
		public string Key { get; set; } = string.Empty;
		public string Value { get; set; } = string.Empty;
		public bool IsOverridden { get; set; }
	}
}
