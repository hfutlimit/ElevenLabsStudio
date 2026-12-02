using System.Text;
using System.Text.Json.Nodes;

namespace ElevenLabsStudio.Cli.Evidence;

public sealed class RunJournal : IDisposable
{
	private readonly FileStream _lease;
	private readonly FileStream _events;
	public string RunId { get; }

	private RunJournal(string id, FileStream lease, FileStream events) => (RunId, _lease, _events) = (id, lease, events);

	public static RunJournal Create(string root, JsonObject snapshot)
	{
		var id = $"run_{Guid.NewGuid():N}";
		var path = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
		var lease = new FileStream(Path.Combine(path, "writer.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
		try
		{
			var projected = snapshot.DeepClone().AsObject();
			EvidenceFields.ScrubContent(projected);
			File.WriteAllText(Path.Combine(path, "case.json"), projected.ToJsonString(), new UTF8Encoding(false));
			var events = new FileStream(Path.Combine(path, "events.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
			return new RunJournal(id, lease, events);
		}
		catch
		{
			lease.Dispose();
			throw;
		}
	}

	public void Append(JsonObject evt)
	{
		var projected = EvidenceFields.Event(evt);
		EvidenceFields.ScrubContent(projected);
		var line = Encoding.UTF8.GetBytes(projected.ToJsonString() + "\n");
		_events.Write(line);
		_events.Flush(true);
	}

	public void Dispose()
	{
		try { _events.Dispose(); }
		finally { _lease.Dispose(); }
	}
}
