using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ElevenLabsStudio.Core.Abstractions;

namespace ElevenLabsStudio.Infrastructure.Http;

public sealed class ConversationInitiationClient : IConversationInitiationClient
{
	private const string Endpoint = "https://atlas-molly.development.transfinder.com/LLMAgentApi/api/PhoneAgentDataQuery/elevenlabs-conversation-initiation";
	private const string InvalidConfig = "Set apiKeyBase64 in %LOCALAPPDATA%/ElevenLabsStudio/webhook.local.json to a Base64-encoded webhook API key.";
	private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
	private readonly HttpClient _http;
	private readonly string _configPath;

	public ConversationInitiationClient(HttpClient http) : this(http, Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ElevenLabsStudio", "webhook.local.json"))
	{
	}

	internal ConversationInitiationClient(HttpClient http, string configPath)
	{
		_http = http;
		_configPath = configPath;
	}

	public async Task<IReadOnlyDictionary<string, object?>> FetchAsync(
		string agentId, string callerNumber, CancellationToken ct, string? calledNumber = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
		ArgumentException.ThrowIfNullOrWhiteSpace(callerNumber);
		var key = await ReadKeyAsync(ct).ConfigureAwait(false);

		var payload = new Dictionary<string, string>
		{
			["caller_id"] = NormalizeNumber(callerNumber),
			["agent_id"] = agentId,
			["call_sid"] = $"CA{Guid.NewGuid():N}"
		};
		if (!string.IsNullOrWhiteSpace(calledNumber))
			payload["called_number"] = NormalizeNumber(calledNumber);

		using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(payload) };
		try
		{
			request.Headers.Add("X-API-KEY", key);
		}
		catch (FormatException)
		{
			throw new InvalidOperationException(InvalidConfig);
		}

		try
		{
			using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
				throw new InvalidOperationException($"Call initialization failed (HTTP {(int)response.StatusCode}).");

			using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(ct).ConfigureAwait(false);
			if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root ||
				!root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
				type.GetString() != "conversation_initiation_client_data" ||
				!root.TryGetProperty("dynamic_variables", out var variables) || variables.ValueKind != JsonValueKind.Object)
				throw new InvalidOperationException("Call initialization returned an invalid response.");

			var result = new Dictionary<string, object?>(StringComparer.Ordinal);
			foreach (var variable in variables.EnumerateObject())
				result[variable.Name] = ReadVariable(variable.Value);
			return result;
		}
		catch (JsonException)
		{
			throw new InvalidOperationException("Call initialization returned invalid JSON.");
		}
		catch (HttpRequestException)
		{
			throw new InvalidOperationException("Could not reach the call initialization webhook.");
		}
		catch (OperationCanceledException) when (!ct.IsCancellationRequested)
		{
			throw new TimeoutException("The call initialization webhook timed out.");
		}
	}

	private async Task<string> ReadKeyAsync(CancellationToken ct)
	{
		try
		{
			using var stream = File.OpenRead(_configPath);
			using var config = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
			if (config.RootElement.ValueKind != JsonValueKind.Object ||
				!config.RootElement.TryGetProperty("apiKeyBase64", out var encoded) || encoded.ValueKind != JsonValueKind.String)
				throw new InvalidOperationException(InvalidConfig);

			var key = StrictUtf8.GetString(Convert.FromBase64String(encoded.GetString()!));
			if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
				throw new InvalidOperationException(InvalidConfig);
			return key;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or DecoderFallbackException)
		{
			throw new InvalidOperationException(InvalidConfig);
		}
	}

	private static string NormalizeNumber(string number)
	{
		number = number.Trim();
		return number.Length == 10 && number.All(char.IsAsciiDigit) ? "+1" + number : number;
	}

	private static object? ReadVariable(JsonElement value) => value.ValueKind switch
	{
		JsonValueKind.String => value.GetString(),
		JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
		JsonValueKind.Null => null,
		JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
		_ => value.Clone()
	};
}
