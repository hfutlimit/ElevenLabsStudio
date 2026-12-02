using System.Text.Json;
using System.Text.Json.Serialization;

namespace ElevenLabsStudio.Infrastructure.Testing;

public sealed record StudioScenarioRow(string Key, string? Value, bool IsOverridden = false);

public sealed class StudioScenarioFile
{
	public static JsonSerializerOptions JsonOptions { get; } = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	public Dictionary<string, List<StudioScenarioRow>> Scenarios { get; set; } = new(StringComparer.Ordinal);

	public static StudioScenarioFile Read(string path)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		return JsonSerializer.Deserialize<StudioScenarioFile>(stream, JsonOptions)
			?? throw new JsonException("Expected a scenario parameters object.");
	}

	public IReadOnlyList<StudioScenarioRow> GetRows(string key) =>
		Scenarios?.GetValueOrDefault(key)?.Where(row => !string.IsNullOrWhiteSpace(row?.Key))
			.Select(row => row with { Key = row.Key.Trim(), Value = row.Value ?? string.Empty }).ToArray() ?? [];
}
