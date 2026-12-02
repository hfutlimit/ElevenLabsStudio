using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ElevenLabsStudio.Cli.Evidence;
using ElevenLabsStudio.Core.Abstractions;
using ElevenLabsStudio.Core.Domain;
using ElevenLabsStudio.Core.Exceptions;
using ElevenLabsStudio.Infrastructure;
using ElevenLabsStudio.Infrastructure.Http;
using ElevenLabsStudio.Infrastructure.Realtime;
using ElevenLabsStudio.Infrastructure.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ElevenLabsStudio.Cli;

internal sealed class SessionStartException(string code, string message) : Exception(message)
{
	public string Code { get; } = code;
}

internal static class Program
{
	private const string Usage = """
		studio test create --prompt "<what to test>" [--name "<title>"] [--scenario found|not_found]
		  [--agent <agent-id> --branch <branch-id>] [--behavior "<caller instructions>"]
		  [--fact "<caller fact>"]... [--expect "<observable expectation>"]... [--stop-when "<condition>"]
		  Save the English case and capture caller parameters. Defaults to the configured agent, default branch and found scenario.
		studio test list [--agent <agent-id>]    List saved cases (JSON).
		studio test show <case-id>               Read caller instructions and expectations (JSON).
		studio test refresh-parameters <case-id> Capture current Studio inputs in a new case revision.
		studio test session --case-id <case-id>  Run using the case's saved parameter snapshot (JSONL).
		studio test session --case <file.json>    Start a Phone Agent text session (UTF-8 JSONL).
		studio test result <run-id>              Read the evidence for one local run (JSON).
		studio test record <run-id> --file <json>  Save the caller agent's per-check verdicts. Use - for stdin.
		Send {"type":"say","id":"c1","text":"..."} after turn_ready, or {"type":"stop","id":"end"}.
		With a run_id, read the result even after exit 1. See the README for setup and verdicts.
		""";

	public static async Task<int> Main(string[] args)
	{
		Console.InputEncoding = new UTF8Encoding(false);
		Console.OutputEncoding = new UTF8Encoding(false);
		if (args.Length == 0 || args.Contains("--help"))
		{
			Console.WriteLine(Usage);
			return 0;
		}
		if (args.Length < 2 || args[0] != "test")
		{
			Console.Error.WriteLine(Usage);
			return 2;
		}

		using var stop = new CancellationTokenSource();
		Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
		string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"ElevenLabsStudio", "test-runs");
		ServiceProvider? provider = null;
		try
		{
			var library = new TestCaseLibrary();
			switch (args)
			{
				case ["test", "create", .. var options]:
					return Print(CaseCommands.Describe(library.Save(CaseCommands.Draft(options, () => BuildConfiguration()["ElevenLabs:TestAgentId"]))));
				case ["test", "show", var caseId]:
					return Print(CaseCommands.Describe(library.Get(caseId)));
				case ["test", "refresh-parameters", var savedId]:
					try { return Print(CaseCommands.Describe(library.Save(library.Get(savedId), refreshParameters: true))); }
					catch (InvalidOperationException ex)
					{
						Console.Error.WriteLine(SessionCase.RedactText(ex.Message));
						return 2;
					}
				case ["test", "list"] or ["test", "list", "--agent", _]:
					return Print(new JsonArray(library.List(args.Length == 4 ? args[3] : null).Select(CaseCommands.Describe).ToArray<JsonNode?>()));
				case ["test", "record", var runId, "--file", var file]:
					var json = file == "-" ? await Console.In.ReadToEndAsync(stop.Token) : await File.ReadAllTextAsync(file, stop.Token);
					var assessment = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
						?? throw new ArgumentException("Assessment must be a JSON object with checks.");
					EvidenceFields.ScrubContent(assessment);
					return Print(new TestRunHistory().Record(runId, assessment));
				case ["test", "result", var id]:
					return Print(await RunResults.ReadAsync(root, id, FetchDetails, stop.Token));
				case ["test", "session", "--case" or "--case-id", _]:
					break;
				default:
					Console.Error.WriteLine(Usage);
					return 2;
			}
			SessionCase test;
			try { test = args[2] == "--case" ? SessionCase.Load(args[3]) : SessionCase.FromJson(library.Materialize(library.Get(args[3]))); }
			catch (Exception ex) when (ex is ArgumentException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
			{
				Console.Error.WriteLine(ex is ArgumentException or FileNotFoundException or InvalidOperationException
					? SessionCase.RedactText(ex.Message) : "Cannot read a valid JSON case file.");
				return 2;
			}
			// Console.In is synchronized and may block the event loop before returning a task.
			var input = new StreamReader(Console.OpenStandardInput(), Console.InputEncoding);
			return await SessionRunner.RunAsync(test, root, Open,
				ct => Task.Run(async () => await input.ReadLineAsync(ct), ct),
				e => { Console.WriteLine(e.ToJsonString(OutputJson)); Console.Out.Flush(); }, stop.Token);
			async Task<JsonObject> FetchDetails(string id, CancellationToken ct)
			{
				try
				{
					provider ??= BuildServices();
					return await provider.GetRequiredService<ElevenLabsHttpClient>().GetConversationEvidenceAsync(id, ct);
				}
				catch (ElevenLabsException ex)
				{
					throw new HttpRequestException("Conversation details unavailable.", null,
						ex.HttpStatus is { } status ? (HttpStatusCode)status : null);
				}
			}
			async Task<SessionConnection> Open(SessionCase c, CancellationToken ct)
			{
				provider ??= BuildServices();
				var init = provider.GetRequiredService<IConversationInitiationClient>();
				IReadOnlyDictionary<string, object?> returned;
				try { returned = await init.FetchAsync(c.AgentId, c.CallerNumber, ct, c.CalledNumber); }
				catch (InvalidOperationException ex)
				{
					// The initialization client emits fixed diagnostics with no request or response payload.
					throw new SessionStartException("webhook_failed", ex.Message);
				}
				var merged = c.Merge(returned);
				var options = new RealtimeConversationOptions(c.AgentId, c.BranchId, c.Environment, merged);
				var credentials = provider.GetRequiredService<IRealtimeSessionCredentialProvider>();
				string url;
				try { url = await credentials.GetSignedUrlAsync(options, ct); }
				catch (ElevenLabsException ex)
				{
					throw new SessionStartException("signed_url_failed", $"Cannot obtain a signed URL (HTTP {ex.HttpStatus}). Check the API key and target.");
				}
				var socket = await TextSocket.ConnectAsync(new Uri(url), merged, ct);
				return new SessionConnection(c.EffectiveEvidence(merged), socket.ReceiveAsync, socket.SendAsync, socket.DisposeAsync);
			}
		}
		catch (Exception ex) when (ex is FileNotFoundException or ArgumentException or InvalidDataException or JsonException)
		{
			Console.Error.WriteLine(ex is JsonException ? "Invalid JSON input." : SessionCase.RedactText(ex.Message));
			return 2;
		}
		catch (OperationCanceledException)
		{
			Console.Error.WriteLine("Operation cancelled.");
			return 1;
		}
		catch (Exception ex)
		{
			// Provider messages may contain signed URLs, query parameters and credentials.
			Console.Error.WriteLine($"Cannot complete the command ({ex.GetType().Name}). Check local settings, permissions and connectivity.");
			return 1;
		}
		finally { provider?.Dispose(); }
	}

	internal static readonly JsonSerializerOptions OutputJson = new()
	{
		Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
	};

	private static int Print(JsonNode value)
	{
		Console.WriteLine(value.ToJsonString(OutputJson));
		return 0;
	}

	private static IConfigurationRoot BuildConfiguration()
	{
		var builder = new ConfigurationBuilder()
			.SetBasePath(AppContext.BaseDirectory)
			.AddJsonFile("appsettings.elevenlabs.local.json", optional: true);
		var settings = Environment.GetEnvironmentVariable("STUDIO_SETTINGS_FILE");
		if (!string.IsNullOrWhiteSpace(settings))
			builder.AddJsonFile(Path.GetFullPath(settings), optional: false);
		builder.AddEnvironmentVariables();
		var key = Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
		if (!string.IsNullOrWhiteSpace(key))
			builder.AddInMemoryCollection(new Dictionary<string, string?> { ["ElevenLabs:ApiKey"] = key });
		return builder.Build();
	}

	private static ServiceProvider BuildServices()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddElevenLabsStudioInfrastructure(BuildConfiguration());
		return services.BuildServiceProvider();
	}
}
