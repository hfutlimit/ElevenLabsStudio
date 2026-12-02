using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ElevenLabsStudio.Core.Domain;
using ElevenLabsStudio.Infrastructure.Testing;

namespace ElevenLabsStudio.Cli;

public sealed partial class SessionCase
{
	private readonly ScenarioParameters _parameters;
	private readonly JsonObject _snapshot;
	private Func<string, string> _redact = RedactText;

	private SessionCase(JsonObject input)
	{
		if (input["schema_version"] is not JsonValue version || !version.TryGetValue<int>(out var number) || number != 1)
			throw new ArgumentException("schema_version must be 1.");
		var target = RequiredObject(input, "target");
		AgentId = ReadId(target, "agent_id");
		BranchId = ReadId(target, "branch_id");
		Environment = target["environment"] is null ? null : RequiredText(target, "environment");

		var scenario = RequiredObject(input, "scenario");
		var key = RequiredText(scenario, "key");
		var overrides = OptionalObject(scenario, "overrides");
		var values = new Dictionary<string, object?>(StringComparer.Ordinal);
		foreach (var (name, value) in overrides)
		{
			if (string.IsNullOrWhiteSpace(name) || !values.TryAdd(name.Trim(), ReadVariable(value)))
				throw new ArgumentException("Override names must be nonempty and unique.");
		}
		var phoneInputs = scenario.Where(item => ScenarioParameters.IsPhoneKey(item.Key))
			.Select(item => KeyValuePair.Create(item.Key, OptionalPhone(item.Value)));
		_parameters = new ScenarioParameters(phoneInputs, values);
		if (string.IsNullOrWhiteSpace(_parameters.CallerNumber)) throw new ArgumentException("A caller number is required.");
		_redact = IncludePhones(CreateRedactor(overrides), [CallerNumber, CalledNumber]);

		var opening = input.ContainsKey("opening") ? RequiredText(input, "opening") : "agent_first";
		if (opening is not ("agent_first" or "caller_first")) throw new ArgumentException("Invalid opening mode.");
		CallerFirst = opening == "caller_first";
		var limits = OptionalObject(input, "limits");
		MaxTurns = Limit(limits, "max_turns", 10);
		// Cancellation timers accept at most UInt32.MaxValue - 1 milliseconds.
		TurnTimeoutSeconds = Limit(limits, "turn_timeout_s", 30, 4_294_967);
		MaxDurationSeconds = Limit(limits, "max_duration_s", 180, 4_294_967);

		var scenarioSnapshot = new JsonObject
		{
			["key"] = RedactSessionText(key), ["caller_number"] = MaskPhone(CallerNumber),
			["webhook_environment"] = "development",
			["overrides"] = new JsonArray(_parameters.Overrides.Keys.Where(IsEvidenceVariable)
				.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
			["override_count"] = _parameters.Overrides.Count
		};
		if (CalledNumber is not null) scenarioSnapshot["called_number"] = MaskPhone(CalledNumber);
		_snapshot = new JsonObject
		{
			["schema_version"] = 1,
			["target"] = new JsonObject { ["agent_id"] = AgentId, ["branch_id"] = BranchId },
			["scenario"] = scenarioSnapshot, ["opening"] = opening,
			["limits"] = new JsonObject { ["max_turns"] = MaxTurns, ["turn_timeout_s"] = TurnTimeoutSeconds, ["max_duration_s"] = MaxDurationSeconds }
		};
		if (Environment is not null) _snapshot["target"]!["environment"] = Environment;
		if (input.ContainsKey("case_id"))
		{
			var caseId = ReadId(input, "case_id");
			if (!caseId.StartsWith("case_", StringComparison.Ordinal) || caseId.Length != 37 ||
				!Guid.TryParseExact(caseId[5..], "N", out _))
				throw new ArgumentException("Invalid case_id.");
			_snapshot["case_id"] = caseId;
			_snapshot["revision"] = Limit(input, "revision", 1);
			_snapshot["name"] = RedactSessionText(RequiredText(input, "name"));
			_snapshot["prompt"] = RedactSessionText(RequiredText(input, "prompt"));
		}
		if (input.ContainsKey("caller"))
		{
			var caller = RequiredObject(input, "caller");
			var projected = new JsonObject();
			if (caller.ContainsKey("facts"))
			{
				var facts = RequiredArray(caller, "facts");
				projected["facts"] = new JsonArray(facts.Select(f => (JsonNode?)JsonValue.Create(RedactSessionText(Text(f, "facts")))).ToArray());
			}
			if (caller.ContainsKey("behavior")) projected["behavior"] = RedactSessionText(Text(caller["behavior"], "behavior"));
			_snapshot["caller"] = projected;
		}
		if (input.ContainsKey("checks"))
		{
			var checks = new JsonArray();
			foreach (var item in RequiredArray(input, "checks"))
			{
				var check = item as JsonObject ?? throw new ArgumentException("Each check must be an object.");
				checks.Add(new JsonObject
				{
					["id"] = RedactSessionText(RequiredText(check, "id")),
					["expect"] = RedactSessionText(RequiredText(check, "expect"))
				});
			}
			_snapshot["checks"] = checks;
		}
		if (input.ContainsKey("stop_when")) _snapshot["stop_when"] = RedactSessionText(Text(input["stop_when"], "stop_when"));
	}

	public string AgentId { get; }
	public string BranchId { get; }
	public string? Environment { get; }
	public string CallerNumber => _parameters.CallerNumber!;
	public string? CalledNumber => _parameters.CalledNumber;
	public bool CallerFirst { get; }
	public int MaxTurns { get; }
	public int TurnTimeoutSeconds { get; }
	public int MaxDurationSeconds { get; }

	public static SessionCase Load(string path)
	{
		using var stream = File.OpenRead(path);
		var input = JsonNode.Parse(stream, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
		var definition = input as JsonObject ?? throw new ArgumentException("A case must be a JSON object.");
		return FromJson(definition.ContainsKey("case_id") ? new TestCaseLibrary().Materialize(definition) : definition);
	}

	internal static SessionCase FromJson(JsonObject definition) => new(definition);

	public JsonObject Snapshot() => (JsonObject)_snapshot.DeepClone();

	public IReadOnlyDictionary<string, object?> Merge(IReadOnlyDictionary<string, object?> webhook)
	{
		var merged = _parameters.Merge(webhook);
		var secrets = new HashSet<string>(StringComparer.Ordinal);
		foreach (var (key, value) in webhook.Concat(_parameters.Overrides))
			if (IsSensitiveName(key) || value is JsonElement or JsonNode)
				CollectSecrets(JsonSerializer.SerializeToNode(value), IsSensitiveName(key), secrets);
		var phones = webhook.Where(p => ScenarioParameters.IsPhoneKey(p.Key)).Select(p => p.Value?.ToString());
		_redact = IncludePhones(BuildRedactor(secrets), phones.Append(CallerNumber).Append(CalledNumber));
		return merged;
	}

	public JsonObject EffectiveEvidence(IReadOnlyDictionary<string, object?> merged)
	{
		var result = new JsonObject();
		foreach (var (key, value) in merged)
		{
			if (!IsEvidenceVariable(key)) continue;
			var scalar = JsonSerializer.SerializeToNode(value);
			if (scalar is JsonArray or JsonObject) continue;
			if (scalar is JsonValue v && v.TryGetValue<string>(out var text)) scalar = RedactSessionText(text);
			result[key] = new JsonObject { ["value"] = scalar, ["source"] = _parameters.Overrides.ContainsKey(key) ? "override" : "webhook" };
		}
		return result;
	}

	public static bool IsEvidenceVariable(string key) =>
		key is "lookup_status" or "support_status" or "next_support_open_time" or "next_support_open_time_display";

	public string RedactSessionText(string text) => _redact(text);

	public static Func<string, string> CreateRedactor(JsonObject? variables)
	{
		var secrets = new HashSet<string>(StringComparer.Ordinal);
		CollectSecrets(variables, false, secrets);
		var phones = variables?.Where(p => ScenarioParameters.IsPhoneKey(p.Key)).Select(p => p.Value?.ToString()) ?? [];
		return IncludePhones(BuildRedactor(secrets), phones);
	}

	private static Func<string, string> IncludePhones(Func<string, string> redact, IEnumerable<string?> numbers)
	{
		var digits = numbers.OfType<string>().Select(n => string.Concat(n.Where(char.IsAsciiDigit)))
			.Where(n => n.Length is >= 5 and <= 15).Distinct().OrderByDescending(n => n.Length);
		var patterns = digits.Select(n => string.Join(@"[ ().-]{0,4}", n.ToCharArray())).ToArray();
		if (patterns.Length == 0) return redact;
		var phones = new Regex(@"(?<![A-Za-z0-9_*])\+?\(?(?:" + string.Join("|", patterns) + @")(?![A-Za-z0-9_])",
			RegexOptions.CultureInvariant);
		return text => phones.Replace(redact(text), m => MaskPhone(m.Value));
	}

	private static void CollectSecrets(JsonNode? node, bool sensitive, HashSet<string> secrets)
	{
		switch (node)
		{
			case JsonObject fields:
				foreach (var (key, value) in fields) CollectSecrets(value, sensitive || IsSensitiveName(key), secrets);
				break;
			case JsonArray items:
				foreach (var item in items) CollectSecrets(item, sensitive, secrets);
				break;
			case JsonValue v when sensitive && v.TryGetValue<string>(out var secret) && !string.IsNullOrWhiteSpace(secret):
				secrets.Add(secret);
				break;
			case JsonValue v when sensitive && v.GetValueKind() == JsonValueKind.Number:
				secrets.Add(v.ToJsonString());
				break;
		}
	}

	private static Func<string, string> BuildRedactor(HashSet<string> secrets)
	{
		if (secrets.Count == 0) return RedactText;
		var patterns = secrets.OrderByDescending(s => s.Length).Select(s =>
		{
			var literal = Regex.Escape(s);
			return s.Length <= 4 ? @"(?<![A-Za-z0-9_])" + literal + @"(?![A-Za-z0-9_])" : literal;
		});
		var secretValues = new Regex(@"\[redacted\]|" + string.Join("|", patterns), RegexOptions.CultureInvariant);
		return text => RedactText(secretValues.Replace(text, "[redacted]"));
	}

	public static string RedactText(string text)
	{
		text = SensitiveUrl().Replace(text, "[redacted]");
		text = LabelledCredential().Replace(text, "[redacted]");
		text = CredentialToken().Replace(text, "[redacted]");
		return PhoneInText().Replace(text, match => MaskPhone(match.Value));
	}

	private static string MaskPhone(string value)
	{
		var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
		return digits.Length <= 4 ? "***" : "***" + digits[^4..];
	}

	[GeneratedRegex("""(?:wss?://[^\s"'<>]+|https?://[^\s"'<>]*[?&](?:[^=\s"'<>]*signature|signed_url|token|api[_-]?key)=[^\s"'<>]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex SensitiveUrl();

	[GeneratedRegex("""(?:\b(?:authorization|(?:xi[-_])?api[-_]?key(?:base64)?|access[-_]?token|password|secret__[\w.-]+)["']?\s*[:=]\s*(?:(?:bearer|basic)\s+)?|\bbearer\s+)(?:"[^"]*"|'[^']*'|[^\s,;}]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex LabelledCredential();

	[GeneratedRegex(@"\b(?:sk[-_][A-Za-z0-9_-]{12,}|eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)\b", RegexOptions.CultureInvariant)]
	private static partial Regex CredentialToken();

	[GeneratedRegex(@"(?<![A-Za-z0-9_*])(?:\+[0-9][ ().-]*(?:[0-9][ ().-]*){5,13}[0-9]|(?:1[ .-]?)?\(?[0-9]{3}\)?[ .-]?[0-9]{3}[ .-]?[0-9]{4}|[0-9]{7,15})(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
	private static partial Regex PhoneInText();

	private static bool IsSensitiveName(string key) => SensitiveName().IsMatch(key.Trim());

	[GeneratedRegex(@"secret|token|api[_-]?key|password|credential|authorization|signature|signed[_-]?url", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex SensitiveName();

	private static object? ReadVariable(JsonNode? value)
	{
		if (value is null) return null;
		if (value is JsonValue scalar)
		{
			if (scalar.TryGetValue<string>(out var text)) return text;
			if (scalar.TryGetValue<bool>(out var flag)) return flag;
			if (scalar.TryGetValue<long>(out var integer)) return integer;
		}
		return JsonSerializer.SerializeToElement(value);
	}

	private static string? OptionalPhone(JsonNode? value) => value is null ? null : Text(value, "phone number");

	private static string ReadId(JsonObject source, string key)
	{
		var value = RequiredText(source, key);
		if (value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) || RedactText(value) != value)
			throw new ArgumentException($"Invalid {key}.");
		return value;
	}

	private static int Limit(JsonObject limits, string key, int fallback, int maximum = int.MaxValue)
	{
		if (!limits.ContainsKey(key)) return fallback;
		if (limits[key] is JsonValue v && v.TryGetValue<int>(out var number) && number > 0 && number <= maximum) return number;
		throw new ArgumentException($"{key} must be a positive integer in the supported range.");
	}

	private static JsonArray RequiredArray(JsonObject source, string key) =>
		source[key] as JsonArray ?? throw new ArgumentException($"{key} must be an array.");

	private static JsonObject RequiredObject(JsonObject source, string key) =>
		source[key] as JsonObject ?? throw new ArgumentException($"{key} must be an object.");

	private static JsonObject OptionalObject(JsonObject source, string key) =>
		source.ContainsKey(key) ? RequiredObject(source, key) : new JsonObject();

	private static string RequiredText(JsonObject source, string key)
	{
		var value = Text(source[key], key).Trim();
		if (value.Length == 0) throw new ArgumentException($"{key} must be nonempty.");
		return value;
	}

	private static string Text(JsonNode? value, string key) =>
		value is JsonValue v && v.TryGetValue<string>(out var text) ? text : throw new ArgumentException($"{key} must be a string.");
}
