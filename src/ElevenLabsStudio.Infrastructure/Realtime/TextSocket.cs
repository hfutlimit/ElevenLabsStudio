using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElevenLabsStudio.Infrastructure.Realtime;

public sealed class TextSocket : IAsyncDisposable
{
	private readonly ClientWebSocket _socket = new();
	private readonly SemaphoreSlim _writer = new(1);
	private bool _closeReceived;

	private TextSocket() { }

	public static async Task<TextSocket> ConnectAsync(Uri signedUrl, IReadOnlyDictionary<string, object?> variables, CancellationToken ct)
	{
		var connection = new TextSocket();
		try
		{
			connection._socket.Options.AddSubProtocol("convai");
			await connection._socket.ConnectAsync(signedUrl, ct);
			await connection.SendAsync(new JsonObject
			{
				["type"] = "conversation_initiation_client_data",
				["conversation_config_override"] = new JsonObject
				{
					["conversation"] = new JsonObject { ["text_only"] = true }
				},
				["dynamic_variables"] = JsonSerializer.SerializeToNode(variables)
			}, ct);
			return connection;
		}
		catch
		{
			connection._socket.Dispose();
			throw;
		}
	}

	public async Task SendAsync(JsonObject frame, CancellationToken ct)
	{
		var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
		await _writer.WaitAsync(ct);
		try
		{
			await _socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct);
		}
		finally
		{
			_writer.Release();
		}
	}

	public async Task<JsonObject?> ReceiveAsync(CancellationToken ct)
	{
		if (_closeReceived)
			return null;
		var buffer = new byte[8192];
		using var payload = new MemoryStream();
		while (true)
		{
			var fragment = await _socket.ReceiveAsync(buffer.AsMemory(), ct);
			if (fragment.MessageType == WebSocketMessageType.Close)
			{
				_closeReceived = true;
				return new JsonObject
				{
					["type"] = "transport_closed",
					["code"] = (int?)_socket.CloseStatus,
					["detail"] = TextProtocol.CloseDetail((int?)_socket.CloseStatus, _socket.CloseStatusDescription)
				};
			}
			if (fragment.MessageType != WebSocketMessageType.Text)
				throw new InvalidDataException("Expected a text WebSocket message.");
			payload.Write(buffer, 0, fragment.Count);
			if (!fragment.EndOfMessage)
				continue;

			var frame = JsonNode.Parse(payload.GetBuffer().AsSpan(0, checked((int)payload.Length))) as JsonObject
				?? throw new InvalidDataException("Expected an event object.");
			if ((string?)frame["type"] == "transport_closed")
				throw new InvalidDataException("Received a reserved local event type.");
			if ((string?)frame["type"] != "ping")
				return frame;

			if (frame["ping_event"]?["event_id"] is JsonValue id && id.TryGetValue<long>(out var eventId))
				await SendAsync(new JsonObject { ["type"] = "pong", ["event_id"] = eventId }, ct);
			payload.SetLength(0);
		}
	}

	public async ValueTask DisposeAsync()
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
		try
		{
			await _writer.WaitAsync(timeout.Token);
			try
			{
				if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
					await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
			}
			finally
			{
				_writer.Release();
			}
		}
		catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
		finally
		{
			_socket.Dispose();
		}
	}
}
