using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ElevenLabsStudio.Cli.Evidence;
using ElevenLabsStudio.Core.Exceptions;
using ElevenLabsStudio.Infrastructure.Realtime;

namespace ElevenLabsStudio.Cli;

internal sealed record SessionConnection(
	JsonObject Effective,
	Func<CancellationToken, Task<JsonObject?>> Receive,
	Func<JsonObject, CancellationToken, Task> Send,
	Func<ValueTask> DisposeAsync) : IAsyncDisposable
{
	ValueTask IAsyncDisposable.DisposeAsync() => DisposeAsync();
}

internal static class SessionRunner
{
	public static async Task<int> RunAsync(SessionCase test, string root,
		Func<SessionCase, CancellationToken, Task<SessionConnection>> connect,
		Func<CancellationToken, Task<string?>> readLine, Action<JsonObject> output, CancellationToken ct)
	{
		using var journal = RunJournal.Create(root, test.Snapshot());
		using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
		lifetime.CancelAfter(TimeSpan.FromSeconds(test.MaxDurationSeconds));
		var token = lifetime.Token;
		var protocol = new TextProtocol(test.CallerFirst);
		var usedIds = new HashSet<string>(StringComparer.Ordinal);
		Task<string?> input = readLine(token);
		int turn = 0;
		long? waitStarted = null;
		bool queued = false;
		bool readySeen = false;
		string? reason = null;
		int lastSavedSeq = 0;
		bool storageFailed = false;
		var phase = "initialization_failed";
		bool Persist(JsonObject evt)
		{
			if (storageFailed) return false;
			try
			{
				journal.Append(evt);
				if (evt["seq"] is JsonValue seq && seq.TryGetValue<int>(out var n)) lastSavedSeq = n;
				return true;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				storageFailed = true;
				reason = "storage_failed";
				Console.Error.WriteLine($"Cannot save evidence for {journal.RunId}. Last durable sequence: {lastSavedSeq}.");
				return false;
			}
		}
		void Emit(JsonObject evt)
		{
			if (evt["at"] is null) evt["at"] = DateTimeOffset.UtcNow;
			EvidenceFields.ScrubContent(evt, test.RedactSessionText);
			if (Persist(evt) || StringField(evt, "type") == "started") output(evt);
		}
		void Error(string code, string? id = null) => Emit(new JsonObject
		{
			["type"] = "error", ["code"] = code, ["input_id"] = id, ["recoverable"] = true
		});

		Emit(new JsonObject { ["type"]="started", ["schema_version"]=1, ["run_id"]=journal.RunId });
		Task<SessionConnection>? opening = null;
		SessionConnection? connection = null;
		try
		{
			if (!storageFailed) opening = connect(test, token);
			while (opening is not null && !opening.IsCompleted && reason is null)
			{
				await Task.WhenAny(opening, input).WaitAsync(token);
				if (input.IsCompleted) await HandleInput();
			}
			if (reason is null && opening is not null)
			{
				connection = await opening.WaitAsync(token);
				Persist(new JsonObject { ["type"]="initialization_sent", ["effective"]=connection.Effective.DeepClone() });
				phase = "connection_failed";
				Task<JsonObject?> receive = storageFailed ? Task.FromResult<JsonObject?>(null) : connection.Receive(token);
				while (reason is null)
				{
					var timeout = waitStarted is { } start
						? TimeSpan.FromSeconds(test.TurnTimeoutSeconds) - Stopwatch.GetElapsedTime(start)
						: Timeout.InfiniteTimeSpan;
					if (waitStarted.HasValue && timeout <= TimeSpan.Zero) { reason = "turn_timeout"; break; }
					await Task.WhenAny(receive, input).WaitAsync(timeout, token);
					// Address a final provider reply before an already buffered stop/EOF.
					if (receive.IsCompleted)
					{
						var frame = await receive;
						if (frame is null) { reason = "disconnected_unknown"; break; }
						foreach (var evt in protocol.Accept(frame))
						{
							HandleProviderEvent(evt);
							if (reason is not null) break;
						}
						if (readySeen && !queued && !protocol.CanSay)
							waitStarted ??= Stopwatch.GetTimestamp();
						if (reason is null) receive = connection.Receive(token);
					}
					if (reason is null && input.IsCompleted) await HandleInput();
				}
			}
		}
		catch (TimeoutException) { reason = connection is null ? "initialization_timeout" : "turn_timeout"; }
		catch (OperationCanceledException) when (ct.IsCancellationRequested) { reason = "cancelled"; }
		catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { reason = "duration_limit"; }
		catch (SessionStartException ex) { reason = ex.Code; Console.Error.WriteLine(ex.Message); }
		catch (ElevenLabsAuthException) { reason = "credentials_denied"; }
		catch (System.Net.WebSockets.WebSocketException) { reason = connection is null ? "connection_failed" : "disconnected_unknown"; }
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			reason = phase;
			Console.Error.WriteLine($"Session failed during {phase} ({ex.GetType().Name}). Check credentials, connection and case settings.");
		}
		finally
		{
			if (connection is not null)
			{
				// Send the closing handshake before cancelling the pending socket read.
				await connection.DisposeAsync();
				await lifetime.CancelAsync();
			}
			else if (opening is not null)
			{
				await lifetime.CancelAsync();
				// A stop may arrive between ConnectAsync completing and its result being consumed.
				try { connection = await opening; } catch (Exception) when (reason is not null) { }
				if (connection is not null) await connection.DisposeAsync();
			}
		}
		foreach (var evt in protocol.FlushPending()) Emit(evt);
		Emit(new JsonObject { ["type"]="ended", ["reason"]=reason, ["last_turn"]=turn });
		if (storageFailed)
		{
			output(new JsonObject { ["type"]="ended", ["reason"]="storage_failed", ["run_id"]=journal.RunId,
				["last_turn"]=turn, ["last_saved_seq"]=lastSavedSeq });
			return 1;
		}
		return reason is "remote_end" or "caller_stop" ? 0 : 1;

		async Task HandleInput()
		{
			string? line = await input;
			if (line is null) { reason = "stdin_closed"; return; }
			input = readLine(token);
			JsonObject? command;
			try { command = JsonNode.Parse(line, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject; }
			catch (JsonException) { Error("invalid_json"); return; }
			var id = StringField(command, "id");
			var type = StringField(command, "type");
			if (string.IsNullOrWhiteSpace(id) || id.Length > 128
				|| id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
				|| test.RedactSessionText(id) != id) { Error("invalid_input_id"); return; }
			if (usedIds.Contains(id)) { Error("duplicate_input_id", id); return; }
			if (type == "stop") { reason = "caller_stop"; return; }
			var text = StringField(command, "text");
			if (type != "say" || string.IsNullOrWhiteSpace(text)) { Error("invalid_command", id); return; }
			if (connection is null || queued || !protocol.CanSay) { Error("turn_not_ready", id); return; }
			usedIds.Add(id);
			var wire = new JsonObject { ["type"]="user_message", ["id"]=id, ["text"]=text, ["source_medium"]="text" };
			await connection.Send(wire, token);
			turn++;
			Emit(protocol.BeginCallerMessage(id, turn, text));
			waitStarted = Stopwatch.GetTimestamp();
		}

		void HandleProviderEvent(JsonObject evt)
		{
			switch (StringField(evt, "type"))
			{
				case "ready":
					readySeen = true;
					evt["effective"] = connection!.Effective.DeepClone();
					Emit(evt);
					if (evt["observed"] is JsonObject observed &&
						(Disagrees(observed, "branch_id", test.BranchId) || (test.Environment is { } env && Disagrees(observed, "environment", env))
						 || Disagrees(observed, "agent_id", test.AgentId))) reason = "target_mismatch";
					if (!queued) waitStarted = Stopwatch.GetTimestamp();
					return;
				case "queue":
					queued = StringField(evt, "status") == "waiting";
					waitStarted = queued || !readySeen ? null : Stopwatch.GetTimestamp();
					break;
				case "turn_ready":
					waitStarted = null;
					if (turn >= test.MaxTurns) { reason = "turn_limit"; return; }
					break;
				case "ended":
					reason = StringField(evt, "reason") ?? "disconnected_unknown";
					return;
			}
			Emit(evt);
		}
	}

	private static bool Disagrees(JsonObject observed, string field, string expected) =>
		StringField(observed, field) is { } actual && actual != expected;

	private static string? StringField(JsonObject? obj, string field) =>
		obj?[field] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
