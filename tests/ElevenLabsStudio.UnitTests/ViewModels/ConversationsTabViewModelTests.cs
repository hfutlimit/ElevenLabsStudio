using System.IO;
using System.Net.Http;
using ElevenLabsStudio.Core.Abstractions;
using ElevenLabsStudio.Core.Domain;
using ElevenLabsStudio.Core.Exceptions;
using ElevenLabsStudio.ViewModels.AgentDetail;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ElevenLabsStudio.UnitTests.ViewModels;

public sealed class ConversationsTabViewModelTests
{
	private static Agent SampleAgent() => new(
		AgentId: "agent_1",
		Name: "Agent",
		Prompt: "prompt",
		FirstMessage: "hello",
		VoiceId: "voice_1",
		Variables: Array.Empty<Variable>(),
		Workflow: WorkflowDefaults.Empty,
		UpdatedAt: DateTimeOffset.UtcNow);

	private static ConversationRecord Conversation(string id, params TranscriptTurn[] turns) => new(
		ConversationId: id,
		AgentId: "agent_1",
		StartedAt: DateTimeOffset.FromUnixTimeSeconds(1_737_000_000),
		EndedAt: DateTimeOffset.FromUnixTimeSeconds(1_737_000_010),
		DurationMs: 10_000,
		Status: "success",
		Turns: turns);

	private static ConversationsTabViewModel Build(
		IElevenLabsClient client,
		IDialogService? dialog = null) => new(
		SampleAgent(),
		client,
		dialog ?? Substitute.For<IDialogService>(),
		NullLogger<ConversationsTabViewModel>.Instance);

	[Fact]
	public void Constructor_does_not_start_network_work()
	{
		var client = Substitute.For<IElevenLabsClient>();

		_ = Build(client);

		client.DidNotReceiveWithAnyArgs().ListConversationsAsync(default!);
	}

	[Fact]
	public async Task ReloadAsync_exposes_only_the_conversation_list_loading_state()
	{
		var pending = new TaskCompletionSource<IReadOnlyList<ConversationRecord>>(
			TaskCreationOptions.RunContinuationsAsynchronously);
		var client = Substitute.For<IElevenLabsClient>();
		client.ListConversationsAsync(
			Arg.Any<string>(),
			Arg.Any<DateTimeOffset?>(),
			Arg.Any<DateTimeOffset?>(),
			Arg.Any<int>(),
			Arg.Any<string?>(),
			Arg.Any<CancellationToken>())
			.Returns(pending.Task);
		var vm = Build(client);

		var reload = vm.ReloadAsync();
		vm.IsConversationListLoading.Should().BeTrue();
		vm.IsTranscriptLoading.Should().BeFalse();

		pending.SetResult(new[] { Conversation("c1") });
		await reload;
		vm.IsConversationListLoading.Should().BeFalse();
	}

	[Fact]
	public async Task SelectConversationAsync_exposes_only_the_transcript_loading_state()
	{
		var pending = new TaskCompletionSource<ConversationRecord>(
			TaskCreationOptions.RunContinuationsAsynchronously);
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>()).Returns(pending.Task);
		var vm = Build(client);

		var selection = vm.SelectConversationAsync(Conversation("c1"));
		vm.IsConversationListLoading.Should().BeFalse();
		vm.IsTranscriptLoading.Should().BeTrue();

		pending.SetResult(Conversation("c1", new TranscriptTurn("agent", "hello", DateTimeOffset.UtcNow)));
		await selection;
		vm.IsTranscriptLoading.Should().BeFalse();
	}

	[Fact]
	public async Task SelectConversationAsync_ignores_a_stale_detail_response()
	{
		var first = new TaskCompletionSource<ConversationRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
		var second = new TaskCompletionSource<ConversationRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>()).Returns(first.Task);
		client.GetConversationAsync("c2", Arg.Any<CancellationToken>()).Returns(second.Task);
		var vm = Build(client);

		var loadFirst = vm.SelectConversationAsync(Conversation("c1"));
		var loadSecond = vm.SelectConversationAsync(Conversation("c2"));
		second.SetResult(Conversation("c2", new TranscriptTurn("agent", "new", DateTimeOffset.UtcNow)));
		await loadSecond;
		first.SetResult(Conversation("c1", new TranscriptTurn("agent", "stale", DateTimeOffset.UtcNow)));
		await loadFirst;

		vm.Turns.Should().ContainSingle(turn => turn.Text == "new");
	}

	[Fact]
	public async Task SelectConversationAsync_preserves_last_transcript_when_detail_fails()
	{
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>())
			.Returns(Conversation("c1", new TranscriptTurn("agent", "kept", DateTimeOffset.UtcNow)));
		client.GetConversationAsync("c2", Arg.Any<CancellationToken>())
			.Returns<Task<ConversationRecord>>(_ => throw new ElevenLabsException("failed", 500));
		var dialog = Substitute.For<IDialogService>();
		var vm = Build(client, dialog);
		await vm.SelectConversationAsync(Conversation("c1"));

		await vm.SelectConversationAsync(Conversation("c2"));

		vm.Turns.Should().ContainSingle(turn => turn.Text == "kept");
		await dialog.Received().ShowErrorAsync("Load failed", Arg.Any<string>(), Arg.Any<CancellationToken>());
	}

	[Fact]
	public async Task A_failed_transcript_says_so_instead_of_looking_empty()
	{
		// The network in front of this box drops TLS often enough that a
		// failed transcript is routine. Previously the right pane went
		// blank with no state at all, which is indistinguishable from
		// "this conversation had no turns".
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>())
			.Returns<Task<ConversationRecord>>(_ => throw new HttpRequestException("SSL boom"));
		var vm = Build(client);

		await vm.SelectConversationAsync(Conversation("c1"));

		vm.HasTranscriptError.Should().BeTrue();
		vm.TranscriptError.Should().Be("SSL boom");
		vm.HasNoTranscript.Should().BeFalse(
			"a failed load must not present itself as an empty conversation");
		vm.IsTranscriptLoading.Should().BeFalse();
	}

	[Fact]
	public async Task A_successful_empty_transcript_reports_the_empty_state()
	{
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>())
			.Returns(Conversation("c1"));
		var vm = Build(client);

		await vm.SelectConversationAsync(Conversation("c1"));

		vm.Turns.Should().BeEmpty();
		vm.HasTranscriptError.Should().BeFalse();
		vm.HasNoTranscript.Should().BeTrue();
	}

	[Fact]
	public async Task Retry_reloads_the_current_conversation_and_clears_the_error()
	{
		var attempt = 0;
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>()).Returns(_ =>
		{
			attempt++;
			return attempt == 1
				? throw new HttpRequestException("SSL boom")
				: Conversation("c1", new TranscriptTurn("agent", "recovered", DateTimeOffset.UtcNow));
		});
		var vm = Build(client);

		await vm.SelectConversationAsync(Conversation("c1"));
		vm.HasTranscriptError.Should().BeTrue();

		await vm.RetryTranscriptAsync();

		vm.HasTranscriptError.Should().BeFalse();
		vm.Turns.Should().ContainSingle(turn => turn.Text == "recovered");
		vm.HasNoTranscript.Should().BeFalse();
	}

	[Fact]
	public void CanDownloadAudio_is_false_without_a_selected_conversation()
	{
		var vm = Build(Substitute.For<IElevenLabsClient>());

		vm.CanDownloadAudio.Should().BeFalse();
	}

	[Fact]
	public async Task DownloadAudioAsync_writes_the_recording_to_the_chosen_path()
	{
		var path = TempWavPath();
		var payload = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x00, 0x01 };
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>())
			.Returns(Conversation("c1"));
		client.DownloadConversationAudioAsync("c1", Arg.Any<Stream>(), Arg.Any<CancellationToken>())
			.Returns(call =>
			{
				call.ArgAt<Stream>(1).Write(payload);
				return Task.CompletedTask;
			});
		var dialog = Substitute.For<IDialogService>();
		dialog.PickSaveFilePath(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
		var vm = Build(client, dialog);
		await vm.SelectConversationAsync(Conversation("c1"));
		vm.CanDownloadAudio.Should().BeTrue("a selected conversation can be downloaded");

		try
		{
			await vm.DownloadAudioAsync();

			File.ReadAllBytes(path).Should().Equal(payload);
			await dialog.Received().ShowInfoAsync(
				"Audio saved", $"Saved to {path}", Arg.Any<CancellationToken>());
			vm.IsAudioDownloading.Should().BeFalse();
			vm.CanDownloadAudio.Should().BeTrue();
		}
		finally
		{
			if (File.Exists(path)) File.Delete(path);
		}
	}

	[Fact]
	public async Task DownloadAudioAsync_suggests_the_conversation_id_as_the_file_name()
	{
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>())
			.Returns(Conversation("c1"));
		var dialog = Substitute.For<IDialogService>();
		dialog.PickSaveFilePath(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
		var vm = Build(client, dialog);
		await vm.SelectConversationAsync(Conversation("c1"));

		await vm.DownloadAudioAsync();

		dialog.Received().PickSaveFilePath("c1.wav", Arg.Any<string>());
		await client.DidNotReceiveWithAnyArgs()
			.DownloadConversationAudioAsync(default!, default!, default);
	}

	[Fact]
	public async Task DownloadAudioAsync_exposes_a_busy_state_until_the_stream_finishes()
	{
		var path = TempWavPath();
		var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>())
			.Returns(Conversation("c1"));
		client.DownloadConversationAudioAsync("c1", Arg.Any<Stream>(), Arg.Any<CancellationToken>())
			.Returns(pending.Task);
		var dialog = Substitute.For<IDialogService>();
		dialog.PickSaveFilePath(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
		var vm = Build(client, dialog);
		await vm.SelectConversationAsync(Conversation("c1"));

		try
		{
			var download = vm.DownloadAudioAsync();

			vm.IsAudioDownloading.Should().BeTrue();
			vm.CanDownloadAudio.Should().BeFalse(
				"a second click while streaming would interleave two files");

			pending.SetResult();
			await download;
			vm.IsAudioDownloading.Should().BeFalse();
			vm.CanDownloadAudio.Should().BeTrue();
		}
		finally
		{
			if (File.Exists(path)) File.Delete(path);
		}
	}

	[Fact]
	public async Task DownloadAudioAsync_removes_the_partial_file_when_the_request_fails()
	{
		var path = TempWavPath();
		var client = Substitute.For<IElevenLabsClient>();
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>())
			.Returns(Conversation("c1"));
		client.DownloadConversationAudioAsync("c1", Arg.Any<Stream>(), Arg.Any<CancellationToken>())
			.Returns<Task>(_ => throw new ElevenLabsException("no audio", 404));
		var dialog = Substitute.For<IDialogService>();
		dialog.PickSaveFilePath(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
		var vm = Build(client, dialog);
		await vm.SelectConversationAsync(Conversation("c1"));

		await vm.DownloadAudioAsync();

		File.Exists(path).Should().BeFalse(
			"a truncated wav left on disk would look like a successful download");
		await dialog.Received().ShowErrorAsync(
			"Download failed", "HTTP 404: no audio", Arg.Any<CancellationToken>());
		vm.IsAudioDownloading.Should().BeFalse();
	}

	private static string TempWavPath() =>
		Path.Combine(Path.GetTempPath(), $"els-audio-{Guid.NewGuid():N}.wav");

	[Fact]
	public async Task Clearing_selection_cancels_the_request_and_clears_turns()
	{
		var pending = new TaskCompletionSource<ConversationRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
		var client = Substitute.For<IElevenLabsClient>();
		CancellationToken captured = default;
		client.GetConversationAsync("c1", Arg.Any<CancellationToken>())
			.Returns(call =>
			{
				captured = call.ArgAt<CancellationToken>(1);
				return pending.Task;
			});
		var vm = Build(client);
		vm.Turns.Add(new TranscriptTurn("agent", "old", DateTimeOffset.UtcNow));
		var load = vm.SelectConversationAsync(Conversation("c1"));

		await vm.SelectConversationAsync(null);

		captured.IsCancellationRequested.Should().BeTrue();
		vm.Turns.Should().BeEmpty();
		pending.SetResult(Conversation("c1", new TranscriptTurn("agent", "stale", DateTimeOffset.UtcNow)));
		await load;
		vm.Turns.Should().BeEmpty();
	}
}
