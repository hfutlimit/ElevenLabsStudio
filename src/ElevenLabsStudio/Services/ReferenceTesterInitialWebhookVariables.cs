using System.Globalization;

namespace ElevenLabsStudio.Services;

public sealed record InitialWebhookVariableScenario(
	string Key,
	string DisplayName,
	IReadOnlyDictionary<string, object?> Variables);

public static class ReferenceTesterInitialWebhookVariables
{
	public const string OpenSupportStatus = "open";
	public const string NextSupportOpenTimeDisplay = "at 12 PM Eastern Time";

	/// <summary>
	/// Rebuilt on each read so the next support open time always follows
	/// today's Eastern date instead of freezing on the date the app started.
	/// </summary>
	public static IReadOnlyList<InitialWebhookVariableScenario> Scenarios =>
		CreateScenarios(DateTimeOffset.Now);

	internal static IReadOnlyList<InitialWebhookVariableScenario> CreateScenarios(DateTimeOffset now)
	{
		var nextSupportOpenTime = FormatNextSupportOpenTime(now);
		return
		[
			new(
				"found",
				"Contact found",
				new Dictionary<string, object?>
				{
					["lookup_status"] = "found",
					["contact_name"] = "Joe Messia",
					["organization_by_phone"] = "ZYX Sample Client - tuplus01qa",
					["client_id_by_phone"] = "tuplus01qa",
					["fallback_client_id"] = "supportteam",
					["email_by_phone"] = "csmith+5@transfinder.com",
					["account_id_by_phone"] = "56f9282d-a970-f111-842b-0e9e16a6d2ed",
					["contact_id_by_phone"] = "be1f0915-a17b-f111-842b-0e9e16a6d2ed",
					["caller_id_norm"] = "2601234567",
					["support_status"] = OpenSupportStatus,
					["next_support_open_time"] = nextSupportOpenTime,
					["next_support_open_time_display"] = NextSupportOpenTimeDisplay,
				}),
			new(
				"not_found",
				"Contact not found",
				new Dictionary<string, object?>
				{
					["lookup_status"] = "not_found",
					["contact_name"] = string.Empty,
					["organization_by_phone"] = string.Empty,
					["client_id_by_phone"] = "tuplus01qa",
					["fallback_client_id"] = "tuplus01qa",
					["email_by_phone"] = string.Empty,
					["account_id_by_phone"] = string.Empty,
					["contact_id_by_phone"] = string.Empty,
					["caller_id_norm"] = "2601234567",
					["support_status"] = OpenSupportStatus,
					["next_support_open_time"] = nextSupportOpenTime,
					["next_support_open_time_display"] = NextSupportOpenTimeDisplay,
				}),
		];
	}

	private static string FormatNextSupportOpenTime(DateTimeOffset now)
	{
		var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
		var noon = TimeZoneInfo.ConvertTime(now, zone).Date.AddHours(12);
		return new DateTimeOffset(noon, zone.GetUtcOffset(noon))
			.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
	}
}
