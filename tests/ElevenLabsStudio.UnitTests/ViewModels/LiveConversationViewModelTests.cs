using System.IO;
using ElevenLabsStudio.Services;
using IWindowManager = Caliburn.Micro.IWindowManager;
using ElevenLabsStudio.Core.Abstractions;
using ElevenLabsStudio.Core.Domain;
using ElevenLabsStudio.ViewModels.AgentDetail;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ElevenLabsStudio.UnitTests.ViewModels;

public sealed class LiveConversationViewModelTests
{
	[Fact]
	public async Task Missing_initiation_service_blocks_the_realtime_session_and_explains_the_failure()
	{
		var client = Substitute.For<IRealtimeConversationClient>();
		var dialog = Substitute.For<IDialogService>();
		using var vm = new LiveConversationViewModel(SampleAgent(), client, dialog,
			new ManualClockService(), NullLogger<LiveConversationViewModel>.Instance);

		await vm.StartAsync();

		await client.DidNotReceiveWithAnyArgs().StartAsync(default!);
		await dialog.Received(1).ShowErrorAsync(Arg.Any<string>(), Arg.Is<string>(s => s.Contains("webhook")));
		vm.Status.Should().Be(RealtimeConversationStatus.Failed);
		vm.CanStart.Should().BeTrue();
	}

	[Theory]
	[InlineData(true, "updated")]
	[InlineData(false, "2601234567")]
	public async Task Parameter_dialog_applies_only_saved_values_to_the_next_call(bool save, string expected)
	{
		var windows = Substitute.For<IWindowManager>();
		var client = Substitute.For<IRealtimeConversationClient>();
		RealtimeConversationOptions? sent = null;
		client.StartAsync(Arg.Any<RealtimeConversationOptions>(), Arg.Any<CancellationToken>())
			.Returns(call => { sent = call.ArgAt<RealtimeConversationOptions>(0); return new FakeSession(); });
		windows.ShowDialogAsync(Arg.Any<object>()).Returns(async call =>
		{
			var editor = (DynamicVariablesDialogViewModel)call.ArgAt<object>(0);
			editor.CallerNumber = "updated";
			if (save) await editor.SaveAsync();
			return (bool?)save;
		});
		using var vm = NewViewModel(client, windows);
		await vm.EditDynamicVariablesAsync();
		await vm.StartAsync();
		sent!.DynamicVariables["caller_id_norm"].Should().Be(expected);
	}

	[Theory]
	[InlineData("")]
	[InlineData(" name ")]
	public async Task Parameter_dialog_rejects_empty_or_duplicate_names(string secondKey)
	{
		var editor = new DynamicVariablesDialogViewModel("Contact found",
			new[] { new DynamicVariableEntry("caller_id", "123"), new DynamicVariableEntry("name", "one"), new DynamicVariableEntry(secondKey, "two") });
		await editor.SaveAsync();
		editor.Result.Should().BeNull();
		editor.Error.Should().NotBeNullOrEmpty();
	}

	[Fact]
	public async Task Parameter_dialog_accepts_added_variables_and_drops_removed_ones()
	{
		var editor = new DynamicVariablesDialogViewModel("Contact found",
			new[] { new DynamicVariableEntry("caller_id", "2601234567"), new DynamicVariableEntry("old", "remove") });

		editor.AddVariable();
		editor.DynamicVariables.Should().HaveCount(2);
		var added = editor.DynamicVariables[1];
		added.Key.Should().Be("var2");
		added.Value.Should().BeEmpty();

		added.Key = "custom_note";
		added.Value = "hello";
		editor.RemoveVariable(editor.DynamicVariables[0]);
		await editor.SaveAsync();

		editor.Result!.Where(v => v.Key != "caller_id").Should().ContainSingle()
			.Which.Should().BeEquivalentTo(new DynamicVariableEntry("custom_note", "hello"));
	}

	[Fact]
	public void Switching_contact_scenarios_retains_each_scenarios_edited_values()
	{
		var vm = NewViewModel(Substitute.For<IRealtimeConversationClient>());
		vm.DynamicVariables.Single(v => v.Key == "caller_id").Value = "111";
		vm.DynamicVariables.Single(v => v.Key == "contact_name").IsOverridden = true;
		vm.SelectedVariableScenario = vm.VariableScenarios[1];
		vm.DynamicVariables.Single(v => v.Key == "caller_id").Value = "222";
		vm.SelectedVariableScenario = vm.VariableScenarios[0];
		vm.DynamicVariables.Single(v => v.Key == "caller_id").Value.Should().Be("111");
		vm.DynamicVariables.Single(v => v.Key == "contact_name").IsOverridden.Should().BeTrue();
		vm.SelectedVariableScenario = vm.VariableScenarios[1];
		vm.DynamicVariables.Single(v => v.Key == "caller_id").Value.Should().Be("222");
		vm.DynamicVariables.Single(v => v.Key == "contact_name").IsOverridden.Should().BeFalse();
	}

	private static Agent SampleAgent() => new(
		AgentId: "agent_live",
		Name: "Live agent",
		Prompt: "prompt",
		FirstMessage: "hello",
		VoiceId: "voice_1",
		Variables: new[]
		{
			new Variable("client_id", "supportteam", "string"),
			new Variable("attempts", "2", "number"),
		},
		Workflow: WorkflowDefaults.Empty,
		UpdatedAt: DateTimeOffset.UtcNow);

	[Fact]
	public void Default_dynamic_variables_match_the_reference_tester_found_payload()
	{
		var vm = NewViewModel(Substitute.For<IRealtimeConversationClient>());

		vm.DynamicVariables.Select(variable => variable.Key).Should().BeEquivalentTo(
			[
				"lookup_status",
				"contact_name",
				"organization_by_phone",
				"client_id_by_phone",
				"fallback_client_id",
				"email_by_phone",
				"account_id_by_phone",
				"contact_id_by_phone",
				"caller_id",
				"support_status",
				"next_support_open_time",
				"next_support_open_time_display",
			]);
		vm.DynamicVariables.Single(variable => variable.Key == "lookup_status").Value.Should().Be("found");
		vm.DynamicVariables.Single(variable => variable.Key == "contact_name").Value.Should().Be("Joe Messia");
		vm.DynamicVariables.Single(variable => variable.Key == "organization_by_phone").Value.Should().Be("ZYX Sample Client - tuplus01qa");
		vm.DynamicVariables.Single(variable => variable.Key == "client_id_by_phone").Value.Should().Be("tuplus01qa");
		vm.DynamicVariables.Single(variable => variable.Key == "fallback_client_id").Value.Should().Be("supportteam");
		vm.DynamicVariables.Single(variable => variable.Key == "email_by_phone").Value.Should().Be("csmith+5@transfinder.com");
		vm.DynamicVariables.Single(variable => variable.Key == "account_id_by_phone").Value.Should().Be("56f9282d-a970-f111-842b-0e9e16a6d2ed");
		vm.DynamicVariables.Single(variable => variable.Key == "contact_id_by_phone").Value.Should().Be("be1f0915-a17b-f111-842b-0e9e16a6d2ed");
		vm.DynamicVariables.Single(variable => variable.Key == "caller_id").Value.Should().Be("2601234567");
		vm.DynamicVariables.Single(variable => variable.Key == "support_status").Value.Should().Be("open");
		vm.DynamicVariables.Single(variable => variable.Key == "next_support_open_time").Value
			.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}T12:00:00-0[45]:00$");
		vm.DynamicVariables.Single(variable => variable.Key == "next_support_open_time_display").Value
			.Should().Be("at 12 PM Eastern Time");
	}

	[Theory]
	[InlineData("2026-11-05T01:00:00+08:00", "2026-11-04T12:00:00-05:00")]
	[InlineData("2026-07-15T09:00:00+08:00", "2026-07-14T12:00:00-04:00")]
	[InlineData("2026-03-08T00:30:00-05:00", "2026-03-08T12:00:00-04:00")]
	[InlineData("2026-11-01T00:30:00-04:00", "2026-11-01T12:00:00-05:00")]
	public void Both_scenarios_default_support_fields_to_noon_eastern_today(string instant, string expectedNoon)
	{
		var scenarios = ReferenceTesterInitialWebhookVariables.CreateScenarios(
			DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture));

		scenarios.Should().HaveCount(2);
		foreach (var scenario in scenarios)
		{
			scenario.Variables["support_status"].Should().Be("open");
			scenario.Variables["next_support_open_time"].Should().Be(expectedNoon);
			scenario.Variables["next_support_open_time_display"].Should().Be("at 12 PM Eastern Time");
		}
	}

	[Fact]
	public void Selecting_not_found_scenario_replaces_the_editor_with_the_reference_payload()
	{
		var vm = NewViewModel(Substitute.For<IRealtimeConversationClient>());

		vm.VariableScenarios.Select(scenario => scenario.Key).Should().Equal("found", "not_found");
		vm.SelectedVariableScenario = vm.VariableScenarios.Single(scenario => scenario.Key == "not_found");

		vm.DynamicVariables.Single(variable => variable.Key == "lookup_status").Value.Should().Be("not_found");
		vm.DynamicVariables.Single(variable => variable.Key == "contact_name").Value.Should().BeEmpty();
		vm.DynamicVariables.Single(variable => variable.Key == "organization_by_phone").Value.Should().BeEmpty();
		vm.DynamicVariables.Single(variable => variable.Key == "client_id_by_phone").Value.Should().Be("tuplus01qa");
		vm.DynamicVariables.Single(variable => variable.Key == "fallback_client_id").Value.Should().Be("tuplus01qa");
		vm.DynamicVariables.Single(variable => variable.Key == "email_by_phone").Value.Should().BeEmpty();
		vm.DynamicVariables.Single(variable => variable.Key == "account_id_by_phone").Value.Should().BeEmpty();
		vm.DynamicVariables.Single(variable => variable.Key == "contact_id_by_phone").Value.Should().BeEmpty();
		vm.DynamicVariables.Single(variable => variable.Key == "caller_id").Value.Should().Be("2601234567");
		vm.DynamicVariables.Single(variable => variable.Key == "support_status").Value.Should().Be("open");
		vm.DynamicVariables.Single(variable => variable.Key == "next_support_open_time").Value
			.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}T12:00:00-0[45]:00$");
		vm.DynamicVariables.Single(variable => variable.Key == "next_support_open_time_display").Value
			.Should().Be("at 12 PM Eastern Time");
	}

	[Fact]
	public void Defaults_to_the_reference_tester_main_branch()
	{
		var vm = NewViewModel(Substitute.For<IRealtimeConversationClient>());

		vm.BranchId.Should().Be(LiveConversationViewModel.DefaultBranchId);
		LiveConversationViewModel.DefaultBranchId.Should().Be("agtbrch_7101m2hctwtefwtrt0jc1eaw7m9t");
	}

	[Fact]
	public void Dynamic_variables_are_editable_rows_and_follow_the_selected_scenario()
	{
		var vm = NewViewModel(Substitute.For<IRealtimeConversationClient>());

		vm.DynamicVariables.Should().HaveCount(12);
		vm.DynamicVariables.Should().ContainSingle(variable =>
			variable.Key == "caller_id" && variable.Value == "2601234567");

		vm.SelectedVariableScenario = vm.VariableScenarios.Single(scenario => scenario.Key == "not_found");

		vm.DynamicVariables.Should().HaveCount(12);
		vm.DynamicVariables.Should().ContainSingle(variable =>
			variable.Key == "lookup_status" && variable.Value == "not_found");
		vm.DynamicVariables.Should().ContainSingle(variable =>
			variable.Key == "fallback_client_id" && variable.Value == "tuplus01qa");
	}

	[Fact]
	public async Task A_session_that_lands_after_Dispose_is_released_instead_of_stranding_the_client()
	{
		var session = new FakeSession();
		var client = Substitute.For<IRealtimeConversationClient>();
		var gate = new TaskCompletionSource<IRealtimeConversationSession>();
		client.StartAsync(Arg.Any<RealtimeConversationOptions>(), Arg.Any<CancellationToken>())
			.Returns(_ =>
			{
				// The agent is switched while the connect is still in
				// flight — exactly the race that used to leave the
				// singleton client permanently "already active".
				return gate.Task;
			});
		var vm = NewViewModel(client);

		var start = vm.StartAsync();
		vm.Dispose();
		gate.SetResult(session);
		await start;

		// Give the fire-and-forget DisposeAsync continuation a turn.
		await Task.Yield();

		vm.CanStart.Should().BeFalse();
		session.DisposeCount.Should().Be(1);
		await client.Received(1).StartAsync(
			Arg.Any<RealtimeConversationOptions>(),
			Arg.Any<CancellationToken>());
	}

	[Fact]
	public async Task Transcript_empty_state_tracks_live_messages()
	{
		var session = new FakeSession();
		var client = Substitute.For<IRealtimeConversationClient>();
		client.StartAsync(Arg.Any<RealtimeConversationOptions>(), Arg.Any<CancellationToken>())
			.Returns(session);
		var vm = NewViewModel(client);

		vm.HasTranscript.Should().BeFalse();
		await vm.StartAsync();
		session.RaiseTranscript("agent", "Welcome");

		vm.HasTranscript.Should().BeTrue();
	}

	[Fact]
	public async Task StartAsync_builds_a_session_from_agent_and_editor_inputs()
	{
		var client = Substitute.For<IRealtimeConversationClient>();
		var session = new FakeSession();
		RealtimeConversationOptions? options = null;
		client.StartAsync(Arg.Any<RealtimeConversationOptions>(), Arg.Any<CancellationToken>())
			.Returns(call =>
			{
				options = call.ArgAt<RealtimeConversationOptions>(0);
				return session;
			});
		var vm = NewViewModel(client);
		vm.BranchId = "branch_live";
		vm.Environment = "staging";
		vm.DynamicVariables.Clear();
		vm.DynamicVariables.Add(new DynamicVariableEntry("caller_id", "2601234567"));
		vm.DynamicVariables.Add(new DynamicVariableEntry("attempts", "3", true));

		await vm.StartAsync();

		options.Should().NotBeNull();
		options!.AgentId.Should().Be("agent_live");
		options.BranchId.Should().Be("branch_live");
		options.Environment.Should().Be("staging");
		options.DynamicVariables["caller_id_norm"].Should().Be("2601234567");
		options.DynamicVariables["attempts"].Should().Be("3");
		vm.Status.Should().Be(RealtimeConversationStatus.Connecting);
	}

	[Fact]
	public async Task Session_events_update_status_mode_and_transcript()
	{
		var session = new FakeSession();
		var client = Substitute.For<IRealtimeConversationClient>();
		client.StartAsync(Arg.Any<RealtimeConversationOptions>(), Arg.Any<CancellationToken>())
			.Returns(session);
		var vm = NewViewModel(client);

		await vm.StartAsync();
		session.RaiseStatus(RealtimeConversationStatus.Connected, "conv_123");
		session.RaiseMode(RealtimeConversationMode.Speaking);
		session.RaiseTranscript("agent", "Welcome");

		vm.Status.Should().Be(RealtimeConversationStatus.Connected);
		vm.StatusText.Should().Be("In call");
		vm.ConversationId.Should().Be("conv_123");
		vm.Mode.Should().Be(RealtimeConversationMode.Speaking);
		vm.Transcript.Should().ContainSingle(turn => turn.Text == "Welcome");
		vm.IsConnected.Should().BeTrue();
	}

	[Fact]
	public async Task StopAsync_ends_the_session_and_returns_to_disconnected()
	{
		var session = new FakeSession();
		var client = Substitute.For<IRealtimeConversationClient>();
		client.StartAsync(Arg.Any<RealtimeConversationOptions>(), Arg.Any<CancellationToken>())
			.Returns(session);
		var vm = NewViewModel(client);
		await vm.StartAsync();

		await vm.StopAsync();

		session.StopCount.Should().Be(1);
		vm.Status.Should().Be(RealtimeConversationStatus.Disconnected);
		vm.IsConnected.Should().BeFalse();
	}

	[Fact]
	public async Task Session_end_clears_listening_volume_and_the_idle_status()
	{
		var session = new FakeSession();
		var client = Substitute.For<IRealtimeConversationClient>();
		client.StartAsync(Arg.Any<RealtimeConversationOptions>(), Arg.Any<CancellationToken>())
			.Returns(session);
		var vm = NewViewModel(client);
		await vm.StartAsync();
		session.RaiseStatus(RealtimeConversationStatus.Connected, "conv_123");
		session.RaiseMode(RealtimeConversationMode.Listening);
		session.RaiseVolume(0.42f, 0.87f);
		vm.ShowConnectionStatus.Should().BeTrue();
		vm.ShowMode.Should().BeTrue();
		vm.IsConnected.Should().BeTrue();

		session.RaiseStatus(RealtimeConversationStatus.Disconnected, "conv_123");

		vm.Mode.Should().Be(RealtimeConversationMode.Unknown);
		vm.ShowMode.Should().BeFalse();
		vm.InputVolume.Should().Be(0f);
		vm.OutputVolume.Should().Be(0f);
		vm.ShowConnectionStatus.Should().BeFalse();
		vm.IsConnected.Should().BeFalse();
		vm.Elapsed.Should().Be(TimeSpan.Zero);
	}

	[Fact]
	public async Task Saved_parameters_reload_from_the_json_file_after_restart()
	{
		var path = Path.Combine(Path.GetTempPath(), "els-vars-" + Guid.NewGuid().ToString("n") + ".json");
		var store = new JsonDynamicVariableStore(path);
		var windows = Substitute.For<IWindowManager>();
		windows.ShowDialogAsync(Arg.Any<object>()).Returns(async call =>
		{
			var editor = (DynamicVariablesDialogViewModel)call.ArgAt<object>(0);
			editor.CallerNumber = "+15551112222";
			var name = editor.DynamicVariables.Single(v => v.Key == "contact_name");
			name.Value = "Saved Name";
			name.IsOverridden = true;
			editor.RemoveVariable(editor.DynamicVariables.Single(v => v.Key == "email_by_phone"));
			await editor.SaveAsync();
			return (bool?)true;
		});
		var client = Substitute.For<IRealtimeConversationClient>();
		try
		{
			using (var vm = NewViewModel(client, windows, store))
			{
				await vm.EditDynamicVariablesAsync();
			}

			using var reloaded = NewViewModel(Substitute.For<IRealtimeConversationClient>(), variables: store);
			reloaded.DynamicVariables.Single(v => v.Key == "caller_id").Value.Should().Be("+15551112222");
			reloaded.DynamicVariables.Single(v => v.Key == "contact_name").Value.Should().Be("Saved Name");
			reloaded.DynamicVariables.Single(v => v.Key == "contact_name").IsOverridden.Should().BeTrue();
			reloaded.DynamicVariables.Should().NotContain(v => v.Key == "email_by_phone");
			reloaded.DynamicVariables.Single(v => v.Key == "lookup_status").Value.Should().Be("found");
		}
		finally
		{
			if (File.Exists(path)) File.Delete(path);
		}
	}

	[Fact]
	public async Task Saving_after_corruption_restores_the_scenario_and_reports_the_original_file_backup()
	{
		var directory = Directory.CreateTempSubdirectory("els-recovery-");
		var path = Path.Combine(directory.FullName, "dynamic-variables.json");
		const string damaged = "{ \"scenarios\":";
		try
		{
			File.WriteAllText(path, damaged);
			var windows = Substitute.For<IWindowManager>();
			windows.ShowDialogAsync(Arg.Any<object>()).Returns(async call =>
			{
				var editor = call.ArgAt<DynamicVariablesDialogViewModel>(0);
				editor.CallerNumber = "+12125550101";
				await editor.SaveAsync();
				return (bool?)true;
			});
			var dialogs = Substitute.For<IDialogService>();
			using var vm = new LiveConversationViewModel(SampleAgent(), Substitute.For<IRealtimeConversationClient>(),
				dialogs, new ManualClockService(), NullLogger<LiveConversationViewModel>.Instance, windows,
				new JsonDynamicVariableStore(path));
			await vm.EditDynamicVariablesAsync();
			await vm.EditDynamicVariablesAsync();

			var reopened = new JsonDynamicVariableStore(path);
			Assert.True(reopened.TryLoad("found", out var rows));
			Assert.Contains(rows, row => row.Key == "caller_id" && row.Value == "+12125550101");
			var backup = Assert.Single(directory.EnumerateFiles("*.bak"));
			Assert.Equal(damaged, File.ReadAllText(backup.FullName));
			await dialogs.Received(1).ShowInfoAsync(Arg.Any<string>(),
				Arg.Is<string>(message => message.Contains(backup.FullName)), Arg.Any<CancellationToken>());
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	[Fact]
	public async Task Legacy_parameters_keep_the_caller_and_edited_values_without_enabling_overrides()
	{
		var path = Path.Combine(Path.GetTempPath(), $"els-vars-{Guid.NewGuid():N}.json");
		try
		{
			await File.WriteAllTextAsync(path, """
				{"scenarios":{"found":[{"key":"caller_id_norm","value":"+15551110000"},
					{"key":"contact_name","value":"Old name"},{"key":"contact_name","value":"Last saved name"}]}}
				""");
			using var vm = NewViewModel(Substitute.For<IRealtimeConversationClient>(), variables: new JsonDynamicVariableStore(path));
			vm.DynamicVariables.Single(v => v.Key == "caller_id").Value.Should().Be("+15551110000");
			vm.DynamicVariables.Should().NotContain(v => v.Key == "caller_id_norm");
			vm.DynamicVariables.Single(v => v.Key == "contact_name").Value.Should().Be("Last saved name");
			vm.DynamicVariables.Should().ContainSingle(v => v.Key == "lookup_status");
			vm.DynamicVariables.Should().OnlyContain(v => !v.IsOverridden);
		}
		finally
		{
			File.Delete(path);
		}
	}

	private static LiveConversationViewModel NewViewModel(
		IRealtimeConversationClient client,
		IWindowManager? windows = null,
		IDynamicVariableStore? variables = null,
		IConversationInitiationClient? initiation = null) => new(
		SampleAgent(),
		client,
		Substitute.For<IDialogService>(),
		new ManualClockService(),
		NullLogger<LiveConversationViewModel>.Instance,
		windows,
		variables,
		initiation ?? SuccessfulInitiation());

	private static IConversationInitiationClient SuccessfulInitiation()
	{
		var initiation = Substitute.For<IConversationInitiationClient>();
		initiation.FetchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
			.Returns(call => new Dictionary<string, object?> { ["caller_id_norm"] = call.ArgAt<string>(1) });
		return initiation;
	}

	[Fact]
	public async Task Retry_and_next_conversation_each_fetch_fresh_data_before_starting_audio()
	{
		var initiation = Substitute.For<IConversationInitiationClient>();
		var first = new TaskCompletionSource<IReadOnlyDictionary<string, object?>>();
		initiation.FetchAsync("agent_live", "+15551001", Arg.Any<CancellationToken>(), "+15552002")
			.Returns(first.Task,
				Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>
				{
					["contact_name"] = "First lookup", ["server_only"] = 41, ["caller_id_norm"] = "normalized",
				}),
				Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>
				{
					["contact_name"] = "Second lookup", ["server_only"] = 42, ["caller_id_norm"] = "normalized",
				}));
		var client = Substitute.For<IRealtimeConversationClient>();
		var calls = new List<RealtimeConversationOptions>();
		client.StartAsync(Arg.Any<RealtimeConversationOptions>(), Arg.Any<CancellationToken>())
			.Returns(call => { calls.Add(call.ArgAt<RealtimeConversationOptions>(0)); return new FakeSession(); });
		using var vm = NewViewModel(client, initiation: initiation);
		vm.DynamicVariables.Single(v => v.Key == "caller_id").Value = "+15551001";
		vm.DynamicVariables.Add(new DynamicVariableEntry("called_number", "+15552002", true));
		vm.DynamicVariables.Add(new DynamicVariableEntry("custom", "", true));
		var name = vm.DynamicVariables.Single(v => v.Key == "contact_name");
		name.Value = "Local override";

		var pending = vm.StartAsync();
		vm.CanStart.Should().BeFalse();
		await vm.StartAsync();
		calls.Should().BeEmpty();
		first.SetException(new InvalidOperationException("The webhook returned a failure."));
		await pending;
		vm.Status.Should().Be(RealtimeConversationStatus.Failed);
		vm.CanStart.Should().BeTrue();
		calls.Should().BeEmpty();

		await vm.StartAsync();
		await vm.StopAsync();
		name.IsOverridden = true;
		await vm.StartAsync();

		calls.Should().HaveCount(2);
		calls[0].DynamicVariables.Should().BeEquivalentTo(new Dictionary<string, object?>
		{
			["contact_name"] = "First lookup", ["server_only"] = 41, ["caller_id_norm"] = "normalized", ["custom"] = "",
		});
		calls[1].DynamicVariables.Should().BeEquivalentTo(new Dictionary<string, object?>
		{
			["contact_name"] = "Local override", ["server_only"] = 42, ["caller_id_norm"] = "normalized", ["custom"] = "",
		});
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Disposed_or_cancelled_pending_lookup_never_starts_audio(bool dispose)
	{
		var initiation = Substitute.For<IConversationInitiationClient>();
		var gate = new TaskCompletionSource<IReadOnlyDictionary<string, object?>>();
		CancellationToken received = default;
		initiation.FetchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
			.Returns(call => { received = call.Arg<CancellationToken>(); return gate.Task; });
		var client = Substitute.For<IRealtimeConversationClient>();
		using var vm = NewViewModel(client, initiation: initiation);
		using var cancel = new CancellationTokenSource();
		var start = vm.StartAsync(cancel.Token);
		if (dispose) vm.Dispose();
		else cancel.Cancel();
		received.IsCancellationRequested.Should().BeTrue();
		gate.SetResult(new Dictionary<string, object?>());
		if (dispose) await start;
		else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
		await client.DidNotReceiveWithAnyArgs().StartAsync(default!);
		vm.IsBusy.Should().BeFalse();
	}

	private sealed class FakeSession : IRealtimeConversationSession
	{
		public string? ConversationId { get; private set; }
		public RealtimeConversationStatus Status { get; private set; } = RealtimeConversationStatus.Connecting;
		public int StopCount { get; private set; }
		public int DisposeCount { get; private set; }
		public event EventHandler<RealtimeConversationStatusChangedEventArgs>? StatusChanged;
		public event EventHandler<RealtimeConversationModeChangedEventArgs>? ModeChanged;
		public event EventHandler<RealtimeTranscriptEventArgs>? TranscriptReceived;
		public event EventHandler<RealtimeConversationVolumeChangedEventArgs>? VolumeChanged;
		public event EventHandler<RealtimeConversationErrorEventArgs>? Error;

		// Text is not surfaced anywhere in the app anymore (the live session is
		// voice only), so the test double just satisfies the session contract.
		public Task SendTextAsync(string text, CancellationToken ct = default) => Task.CompletedTask;

		public Task SetMutedAsync(bool muted, CancellationToken ct = default) => Task.CompletedTask;

		public Task StopAsync(CancellationToken ct = default)
		{
			StopCount++;
			RaiseStatus(RealtimeConversationStatus.Disconnected, ConversationId);
			return Task.CompletedTask;
		}

		public ValueTask DisposeAsync()
		{
			DisposeCount++;
			return ValueTask.CompletedTask;
		}

		public void RaiseStatus(RealtimeConversationStatus status, string? conversationId)
		{
			Status = status;
			ConversationId = conversationId;
			StatusChanged?.Invoke(this, new RealtimeConversationStatusChangedEventArgs(status, conversationId));
		}

		public void RaiseMode(RealtimeConversationMode mode) =>
			ModeChanged?.Invoke(this, new RealtimeConversationModeChangedEventArgs(mode));

		public void RaiseVolume(float input, float output) =>
			VolumeChanged?.Invoke(this, new RealtimeConversationVolumeChangedEventArgs(input, output));

		public void RaiseTranscript(string speaker, string text) =>
			TranscriptReceived?.Invoke(this, new RealtimeTranscriptEventArgs(
				new RealtimeTranscriptMessage(speaker, text, DateTimeOffset.UtcNow)));
	}

	private sealed class ManualClockService : IClockService
	{
		public DateTime Now => DateTime.UtcNow;
		public IDisposable Start(TimeSpan interval, Action tick) => new NoopTimer();
		private sealed class NoopTimer : IDisposable
		{
			public void Dispose() { }
		}
	}
}
