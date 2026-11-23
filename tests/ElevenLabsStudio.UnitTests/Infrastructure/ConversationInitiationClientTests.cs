using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ElevenLabsStudio.Infrastructure.Http;

namespace ElevenLabsStudio.UnitTests.Infrastructure;

public sealed class ConversationInitiationClientTests : IDisposable
{
	private readonly string _config = Path.Combine(Path.GetTempPath(), $"webhook-{Guid.NewGuid():N}.json");
	private const string Success = """
		{"type":"conversation_initiation_client_data","dynamic_variables":{"id":"0007","open":false,"count":3,"price":0.25,"optional":null,"nested":[{"enabled":true}]}}
		""";

	public ConversationInitiationClientTests() => WriteKey("first-test-key");

	public void Dispose() => File.Delete(_config);

	private void WriteKey(string value) => File.WriteAllText(_config,
		JsonSerializer.Serialize(new { apiKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) }));

	[Fact]
	public async Task Posts_scoped_authentication_and_new_call_identity_for_each_fetch()
	{
		var calls = new List<(string Key, JsonElement Body)>();
		using var http = new HttpClient(new Handler(async request =>
		{
			Assert.Equal(HttpMethod.Post, request.Method);
			Assert.Equal("https://atlas-molly.development.transfinder.com/LLMAgentApi/api/PhoneAgentDataQuery/elevenlabs-conversation-initiation", request.RequestUri!.AbsoluteUri);
			Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
			var body = JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync());
			calls.Add((request.Headers.GetValues("X-API-KEY").Single(), body));
			return Respond(HttpStatusCode.OK, Success);
		}));
		var client = new ConversationInitiationClient(http, _config);
		var values = await client.FetchAsync("agent-a", "2125550173", default);
		WriteKey("second-test-key");
		await client.FetchAsync("agent-b", "+442079460123", default, "+12025550102");

		Assert.False(http.DefaultRequestHeaders.Contains("X-API-KEY"));
		Assert.Equal("first-test-key", calls[0].Key);
		Assert.Equal("second-test-key", calls[1].Key);
		Assert.Equal("agent-a", calls[0].Body.GetProperty("agent_id").GetString());
		Assert.Equal("agent-b", calls[1].Body.GetProperty("agent_id").GetString());
		Assert.Equal("+12125550173", calls[0].Body.GetProperty("caller_id").GetString());
		Assert.Equal("+442079460123", calls[1].Body.GetProperty("caller_id").GetString());
		Assert.False(calls[0].Body.TryGetProperty("called_number", out _));
		Assert.Equal("+12025550102", calls[1].Body.GetProperty("called_number").GetString());
		var firstSid = calls[0].Body.GetProperty("call_sid").GetString();
		var secondSid = calls[1].Body.GetProperty("call_sid").GetString();
		Assert.Matches("^CA[0-9a-fA-F]{32}$", firstSid);
		Assert.Matches("^CA[0-9a-fA-F]{32}$", secondSid);
		Assert.NotEqual(firstSid, secondSid);

		var variables = JsonSerializer.SerializeToElement(values);
		Assert.Equal("0007", variables.GetProperty("id").GetString());
		Assert.False(variables.GetProperty("open").GetBoolean());
		Assert.Equal(3, variables.GetProperty("count").GetInt32());
		Assert.Equal(0.25m, variables.GetProperty("price").GetDecimal());
		Assert.Equal(JsonValueKind.Null, variables.GetProperty("optional").ValueKind);
		Assert.True(variables.GetProperty("nested")[0].GetProperty("enabled").GetBoolean());
	}

	[Theory]
	[InlineData(403, "private payload")]
	[InlineData(307, "private payload")]
	[InlineData(200, "private payload")]
	[InlineData(200, "[]")]
	[InlineData(200, """{"type":"private payload","dynamic_variables":{}}""")]
	[InlineData(200, """{"type":"conversation_initiation_client_data","dynamic_variables":[]}""")]
	[InlineData(200, """{"type":"conversation_initiation_client_data"}""")]
	public async Task Rejects_unsuccessful_or_invalid_responses_without_disclosing_their_contents(int status, string content)
	{
		using var http = new HttpClient(new Handler(_ => Task.FromResult(Respond((HttpStatusCode)status, content))));
		var client = new ConversationInitiationClient(http, _config);
		var error = await Record.ExceptionAsync(() => client.FetchAsync("agent-a", "2125550173", default));
		Assert.NotNull(error);
		Assert.DoesNotContain("private payload", error.ToString());
		Assert.DoesNotContain("2125550173", error.ToString());
		Assert.DoesNotContain("first-test-key", error.ToString());
	}

	[Theory]
	[InlineData(null)]
	[InlineData("{broken-private-marker")]
	[InlineData("{}")]
	[InlineData("""{"apiKeyBase64":42}""")]
	[InlineData("""{"apiKeyBase64":"private-marker!"}""")]
	[InlineData("""{"apiKeyBase64":"/w=="}""")]
	[InlineData("""{"apiKeyBase64":"ICA="}""")]
	[InlineData("""{"apiKeyBase64":"cHJpdmF0ZS1tYXJrZXINCg=="}""")]
	public async Task Unusable_configuration_blocks_the_request_and_identifies_the_setting(string? config)
	{
		var sent = false;
		using var http = new HttpClient(new Handler(_ =>
		{
			sent = true;
			return Task.FromResult(Respond(HttpStatusCode.OK, Success));
		}));
		var client = new ConversationInitiationClient(http, _config);
		if (config is null)
			File.Delete(_config);
		else
			File.WriteAllText(_config, config);
		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.FetchAsync("agent", "2125550173", default));
		Assert.Contains("apiKeyBase64", error.Message);
		Assert.DoesNotContain("private-marker", error.ToString());
		Assert.DoesNotContain("cHJpdmF0", error.ToString());
		Assert.False(sent);
	}

	private static HttpResponseMessage Respond(HttpStatusCode code, string body) => new(code)
	{
		Content = new StringContent(body, Encoding.UTF8, "application/json")
	};

	private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
	}
}
