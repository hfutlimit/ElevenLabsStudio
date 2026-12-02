using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ElevenLabsStudio.Infrastructure.Testing;

public static class TestRunEvidence
{
	public static async Task<(JsonObject Snapshot, List<JsonObject> Events, bool Active)> ReadAsync(
		string root, string id, CancellationToken ct)
	{
		if (string.IsNullOrEmpty(id) || !Regex.IsMatch(id, @"\Arun_[A-Za-z0-9_-]{1,80}\z", RegexOptions.CultureInvariant))
			throw new ArgumentException("Invalid run ID.");
		var path = Path.Combine(root, id);
		try
		{
			// Probe before reading. A released writer has already closed its event file.
			bool active = false;
			try
			{
				using var probe = new FileStream(Path.Combine(path, "writer.lock"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			}
			catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11) { active = true; }
			var rawCase = await File.ReadAllTextAsync(Path.Combine(path, "case.json"), ct).ConfigureAwait(false);
			var snapshot = JsonNode.Parse(rawCase) as JsonObject ?? throw new IOException("Invalid local case snapshot.");
			using var file = new FileStream(Path.Combine(path, "events.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using var reader = new StreamReader(file, Encoding.UTF8);
			var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
			var committed = text[..(text.LastIndexOf('\n') + 1)];
			var events = new List<JsonObject>();
			using var lines = new StringReader(committed);
			while (lines.ReadLine() is { } line)
				events.Add(JsonNode.Parse(line) as JsonObject ?? throw new IOException("Invalid local event record."));
			return (snapshot, events, active);
		}
		catch (DirectoryNotFoundException) { throw new FileNotFoundException("Run ID does not exist."); }
		catch (FileNotFoundException ex) { throw new IOException("Local run files are incomplete.", ex); }
		catch (JsonException ex) { throw new IOException("Invalid local evidence file.", ex); }
	}

	public static (JsonArray Transcript, JsonArray Corrections) LocalTranscript(List<JsonObject> events)
	{
		var messages = new JsonArray();
		var corrections = new JsonArray();
		var bySequence = new Dictionary<int, JsonObject>();
		foreach (var evt in events)
		{
			if (evt["type"]?.ToString() == "message")
			{
				var message = evt.DeepClone().AsObject();
				message.Remove("type");
				message["source"] = "local";
				messages.Add(message);
				if (message["seq"] is JsonValue seq && seq.TryGetValue<int>(out var id)) bySequence[id] = message;
			}
			else if (evt["type"]?.ToString() == "correction")
			{
				var correction = evt.DeepClone().AsObject();
				corrections.Add(correction);
				if (evt["replaces_seq"] is not JsonValue seq || !seq.TryGetValue<int>(out var id) || !bySequence.TryGetValue(id, out var original))
					continue;
				var previous = original["latest_seq"] ?? original["seq"];
				correction["original_text"] = original["text"]?.DeepClone();
				correction["affected_caller_seqs"] = new JsonArray(messages.OfType<JsonObject>()
					.Where(m => m["speaker"]?.ToString() == "caller" && JsonNode.DeepEquals(m["based_on_seq"], previous))
					.Select(m => m["seq"]?.DeepClone()).ToArray());
				original["latest_seq"] = evt["seq"]?.DeepClone();
				original["text"] = evt["text"]?.DeepClone();
				if (evt["seq"] is JsonValue replacement && replacement.TryGetValue<int>(out var replacementId))
					bySequence[replacementId] = original;
			}
		}
		return (messages, corrections);
	}
}
