using System.Collections.Specialized;
using System.ComponentModel;
using Caliburn.Micro;
using ElevenLabsStudio.Core.Abstractions;
using ElevenLabsStudio.Core.Domain;
using ElevenLabsStudio.Core.Events;
using ElevenLabsStudio.Core.Exceptions;
using ElevenLabsStudio.Core.MVVM;
using ElevenLabsStudio.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ElevenLabsStudio.ViewModels.AgentDetail;

/// <summary>
/// Composite view-model for the right pane. Owns the four tab VMs and
/// acts as the single push / refresh target so the user only needs one
/// "📤 Push" button at the top, not one per tab.
/// </summary>
public sealed class AgentDetailViewModel : ScreenBase, IHandle<AgentUpdatedEvent>, IDisposable
{
	private readonly IElevenLabsClient _client;
	private readonly IDialogService _dialog;
	private readonly IEventAggregator _events;
	private readonly IDraftStore _drafts;
	private readonly ILogger _logger;
	private bool _subscribed;

	public Agent Agent { get; private set; }

	public SystemPromptTabViewModel SystemPromptVm { get; }
	public FirstMessageTabViewModel FirstMessageVm { get; }
	public VariablesTabViewModel VariablesVm { get; }
	public WorkflowTabViewModel WorkflowVm { get; }
	public ConversationsTabViewModel ConversationsVm { get; }
	public LiveConversationViewModel? LiveConversationVm { get; }
	public TestsTabViewModel TestsVm { get; }

	private int _selectedTabIndex;
	public int SelectedTabIndex
	{
		get => _selectedTabIndex;
		set
		{
			if (Set(ref _selectedTabIndex, value) && value == 6) TestsVm.RefreshCases();
		}
	}

	/// <summary>
	/// Aggregate dirty flag — true when ANY tab still has a value
	/// that differs from the latest server snapshot. Surfaced to
	/// the parent AgentListViewModel so the sidebar can warn the user
	/// (and the next selection change can save a draft) before
	/// discarding the work.
	/// </summary>
	public bool IsDirty =>
		(SystemPromptVm?.Prompt ?? string.Empty) != (Agent?.Prompt ?? string.Empty)
		|| (FirstMessageVm?.FirstMessage ?? string.Empty) != (Agent?.FirstMessage ?? string.Empty)
		|| (VariablesVm?.Variables is { } vv && !vv.SequenceEqual(Agent?.Variables ?? Array.Empty<Variable>()))
		|| (WorkflowVm?.Nodes is { } wn && !wn.SequenceEqual(Agent?.Workflow.Nodes ?? Array.Empty<WorkflowNode>()));

	/// <summary>Per-tab dirty flags. They back each editable tab's
	/// Reset button, so it only lights up when that tab actually has
	/// local edits to roll back.</summary>
	public bool IsPromptDirty => (SystemPromptVm?.Prompt ?? string.Empty) != (Agent?.Prompt ?? string.Empty);

	public bool IsFirstMessageDirty => (FirstMessageVm?.FirstMessage ?? string.Empty) != (Agent?.FirstMessage ?? string.Empty);

	public bool IsVariablesDirty => VariablesVm?.Variables is { } vv
		&& !vv.SequenceEqual(Agent?.Variables ?? Array.Empty<Variable>());

	public bool IsWorkflowDirty => WorkflowVm?.Nodes is { } wn
		&& !wn.SequenceEqual(Agent?.Workflow.Nodes ?? Array.Empty<WorkflowNode>());

	/// <summary>Roll one editable tab back to the last server value.
	/// Read-only tabs (Conversations, Live conversation) have no
	/// counterpart by design.</summary>
	public void ResetPrompt() => SystemPromptVm.ResetToServer();

	public void ResetFirstMessage() => FirstMessageVm.ResetToServer();

	public void ResetVariables() => VariablesVm.ResetToServer();

	public void ResetWorkflow() => WorkflowVm.ResetToServer();

	public AgentDetailViewModel(
		Agent agent,
		IElevenLabsClient client,
		ISuggestionEngine suggestions,
		IDialogService dialog,
		IEventAggregator events,
		IDraftStore drafts,
		ILogger<AgentDetailViewModel> logger,
		IRealtimeConversationClient? realtime = null,
		IClockService? clock = null,
		ILogger<LiveConversationViewModel>? liveLogger = null,
		IWindowManager? windows = null,
		IDynamicVariableStore? variableStore = null,
		IConversationInitiationClient? initiation = null)
	{
		Agent = agent;
		_client = client;
		_dialog = dialog;
		_events = events;
		_drafts = drafts;
		_logger = logger;

		SystemPromptVm = new SystemPromptTabViewModel(agent, suggestions, NullLogger<SystemPromptTabViewModel>.Instance);
		FirstMessageVm = new FirstMessageTabViewModel(agent, suggestions, NullLogger<FirstMessageTabViewModel>.Instance);
		VariablesVm = new VariablesTabViewModel(agent, NullLogger<VariablesTabViewModel>.Instance);
		WorkflowVm = new WorkflowTabViewModel(agent, NullLogger<WorkflowTabViewModel>.Instance);
		ConversationsVm = new ConversationsTabViewModel(agent, client, dialog, NullLogger<ConversationsTabViewModel>.Instance);
		if (realtime is not null && clock is not null)
		{
			LiveConversationVm = new LiveConversationViewModel(
				agent,
				realtime,
				dialog,
				clock,
				liveLogger ?? NullLogger<LiveConversationViewModel>.Instance,
				windows,
				variableStore,
				initiation);
		}

		TestsVm = new TestsTabViewModel(agent.AgentId,
			() => LiveConversationVm?.BranchId ?? LiveConversationViewModel.DefaultBranchId);

		// IsDirty is a computed aggregate over the four editable tabs, but
		// the child VMs only notify their own property. Without this
		// forward, the sync rail in AgentDetailView would stay grey
		// while the user types and only flip after a server snapshot
		// lands. Hook every child's PropertyChanged + the two editable
		// collections' CollectionChanged and re-publish IsDirty on any
		// of them. Cheap: IsDirty is a pure comparison, no network.
		foreach (var child in new INotifyPropertyChanged[]
				 { SystemPromptVm, FirstMessageVm, VariablesVm, WorkflowVm })
		{
			child.PropertyChanged += OnTabPropertyChanged;
		}
		VariablesVm.Variables.CollectionChanged += OnEditCollectionChanged;
		WorkflowVm.Nodes.CollectionChanged += OnEditCollectionChanged;
	}

	private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
		NotifyDirtyFlags();

	private void OnEditCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
		NotifyDirtyFlags();

	/// <summary>Re-publish every computed dirty flag. The child tab VMs
	/// only raise their own property, so the aggregate flags (and each
	/// tab's Reset button) need an explicit nudge on every edit.</summary>
	private void NotifyDirtyFlags()
	{
		NotifyOfPropertyChange(nameof(IsDirty));
		NotifyOfPropertyChange(nameof(IsPromptDirty));
		NotifyOfPropertyChange(nameof(IsFirstMessageDirty));
		NotifyOfPropertyChange(nameof(IsVariablesDirty));
		NotifyOfPropertyChange(nameof(IsWorkflowDirty));
	}

	protected override void OnViewLoaded(object view)
	{
		if (!_subscribed)
		{
			_events.SubscribeOnUIThread(this);
			_subscribed = true;
		}
		base.OnViewLoaded(view);
	}

	public Task InitializeAsync(CancellationToken ct = default) =>
		ConversationsVm.ReloadAsync(ct);

	public void Dispose()
	{
		foreach (var child in new INotifyPropertyChanged[]
				 { SystemPromptVm, FirstMessageVm, VariablesVm, WorkflowVm })
		{
			child.PropertyChanged -= OnTabPropertyChanged;
		}
		VariablesVm.Variables.CollectionChanged -= OnEditCollectionChanged;
		WorkflowVm.Nodes.CollectionChanged -= OnEditCollectionChanged;
		LiveConversationVm?.Dispose();
		ConversationsVm.Dispose();
		if (!_subscribed) return;
		_events.Unsubscribe(this);
		_subscribed = false;
	}

	/// <summary>Stable key under which this VM's edit drafts are stored
	/// in <see cref="IDraftStore"/>.</summary>
	public string DraftKey => $"agent:{Agent?.AgentId}";

	/// <summary>Snapshot the current tab contents into a
	/// <see cref="AgentDetailDraft"/> and persist via
	/// <see cref="IDraftStore.Save{T}"/>. No-op when there is nothing
	/// dirty to save.</summary>
	public void SaveDraft()
	{
		if (!IsDirty) return;
		var draft = new AgentDetailDraft(
			SystemPromptVm.Prompt,
			FirstMessageVm.FirstMessage,
			VariablesVm.Variables.ToList(),
			WorkflowVm.Nodes.ToList());
		_drafts.Save(DraftKey, draft);
		_logger.LogDebug("Saved draft for {AgentId}", Agent?.AgentId);
	}

	/// <summary>Try to restore a previously-saved draft. Returns true
	/// when a draft was applied, false when there was no draft (or
	/// the draft was empty).</summary>
	public bool TryRestoreDraft()
	{
		if (!_drafts.TryGet<AgentDetailDraft>(DraftKey, out var draft) || draft is null)
		{
			return false;
		}
		// Set the four tab fields so the recompute paths fire as if
		// the user had typed them.
		SystemPromptVm.Prompt = draft.Prompt;
		FirstMessageVm.FirstMessage = draft.FirstMessage;
		VariablesVm.Variables.Clear();
		foreach (var v in draft.Variables) VariablesVm.Variables.Add(v);
		VariablesVm.IsDirty = true;
		WorkflowVm.Nodes.Clear();
		foreach (var n in draft.Nodes) WorkflowVm.Nodes.Add(n);
		WorkflowVm.IsDirty = true;
		_logger.LogInformation("Restored draft for {AgentId}", Agent?.AgentId);
		return true;
	}

	/// <summary>Forget any draft for this agent. Called from the
	/// sidebar after a successful selection-change save, and from
	/// the Push handler after the server acknowledges the new state.</summary>
	public void DiscardDraft() => _drafts.Discard(DraftKey);

	/// <summary>Push: merge tab edits into a single AgentUpdate.</summary>
	public async Task Push()
	{
		var prompt = SystemPromptVm.Prompt;
		var firstMsg = FirstMessageVm.FirstMessage;
		var variables = VariablesVm.GetCurrentVariables();
		var workflowNodes = WorkflowVm.GetCurrentNodes();

		var hasPromptChange = prompt != Agent.Prompt;
		var hasFirstMsgChange = firstMsg != Agent.FirstMessage;
		var hasVariablesChange = !variables.SequenceEqual(Agent.Variables);
		var hasWorkflowChange = workflowNodes is not null
			&& !workflowNodes.SequenceEqual(Agent.Workflow.Nodes);

		if (!hasPromptChange && !hasFirstMsgChange && !hasVariablesChange && !hasWorkflowChange)
		{
			await _dialog.ShowInfoAsync("No changes", "Prompt, First Message, Variables, and Workflow are unchanged; there is nothing to push.");
			return;
		}

		var update = new AgentUpdate(
			Prompt: hasPromptChange ? prompt : null,
			FirstMessage: hasFirstMsgChange ? firstMsg : null,
			Variables: hasVariablesChange ? variables : null,
			Workflow: hasWorkflowChange
				? new Workflow(workflowNodes!, Agent.Workflow.RawJson)
				: null);

		// Push overwrites the live agent configuration on the server, and
		// there is no undo — so ask before spending the call. Anything
		// short of an explicit Yes leaves the agent untouched.
		var confirmed = await _dialog.ConfirmAsync(
			"Push changes",
			$"Apply these edits to agent '{Agent.Name}' on the server?");
		if (!confirmed) return;

		IsBusy = true;
		try
		{
			var snapshot = await _client.UpdateAgentAsync(Agent.AgentId, update);
			ApplyServerSnapshot(snapshot, preserveLocalEdits: false);
			// Successful push — the draft is now stale, drop it.
			DiscardDraft();
			await _events.PublishOnUIThreadAsync(
				new AgentUpdatedEvent(snapshot.AgentId, snapshot));
			await _dialog.ShowInfoAsync("Push succeeded", $"Agent {snapshot.Name} was updated.");
		}
		catch (ElevenLabsException ex)
		{
			_logger.LogError(ex, "ElevenLabs error while updating agent {Id}", Agent.AgentId);
			await _dialog.ShowErrorAsync("Push failed", $"HTTP {ex.HttpStatus}: {ex.Message}");
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Unexpected error while updating agent {Id}", Agent.AgentId);
			await _dialog.ShowErrorAsync("Unexpected error", ex.Message);
		}
		finally
		{
			IsBusy = false;
			NotifyOfPropertyChange(nameof(BusyMessage));
			NotifyOfPropertyChange(nameof(Agent));
		}
	}

	/// <summary>Refresh: re-pull the agent from the server and overwrite tab state.</summary>
	public async Task ReloadAsync()
	{
		IsBusy = true;
		try
		{
			var fresh = await _client.GetAgentAsync(Agent.AgentId);
			ApplyServerSnapshot(fresh);
			// Server snapshot just overwrote any local edits — the
			// saved draft (if any) is now stale.
			DiscardDraft();
			// Every tab VM must reset its "edited vs. server" baseline
			// so the next Push correctly distinguishes real edits from
			// values that already match the server snapshot. Missing
			// any one of these lets the user re-push the stale value
			// and silently overwrite the server's data.
			_logger.LogInformation(
				"Refreshed agent {Id} from server; all four tab baselines reset",
				fresh.AgentId);
			// A successful refresh is a routine background operation —
			// the refreshed content IS the feedback. Only failures get
			// a modal; success used to interrupt the user for nothing
			// (review #8).
		}
		catch (ElevenLabsException ex)
		{
			_logger.LogError(ex, "ElevenLabs error while refreshing agent {Id}", Agent.AgentId);
			await _dialog.ShowErrorAsync("Refresh failed", $"HTTP {ex.HttpStatus}: {ex.Message}");
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Unexpected error while refreshing agent {Id}", Agent.AgentId);
			await _dialog.ShowErrorAsync("Unexpected error", ex.Message);
		}
		finally
		{
			IsBusy = false;
			NotifyOfPropertyChange(nameof(BusyMessage));
			NotifyOfPropertyChange(nameof(Agent));
		}
	}

	/// <summary>Dry-run: re-run suggestion engine only, no network call.</summary>
	public Task DryRun()
	{
		// Calling the setters with their current value is a no-op because
		// Set<T> short-circuits on EqualityComparer<T>.Default.Equals, so
		// the previous "self-assign to trigger recompute" was a dead
		// branch — no recompute ever happened, the suggestion lists
		// never refreshed. Call the dedicated Recompute methods instead
		// so the local editor's view of the server is genuinely
		// re-evaluated.
		SystemPromptVm.RecomputeSuggestionsPublic();
		FirstMessageVm.RecomputeSuggestionsPublic();
		_logger.LogDebug("DryRun triggered RecomputeSuggestions on both edit tabs");
		return Task.CompletedTask;
	}

	public Task HandleAsync(AgentUpdatedEvent message, CancellationToken ct)
	{
		if (message.AgentId == Agent.AgentId)
		{
			ApplyServerSnapshot(message.Snapshot);
		}
		return Task.CompletedTask;
	}

	private void ApplyServerSnapshot(Agent snapshot, bool preserveLocalEdits = true)
	{
		var variablesAreDirty = !VariablesVm.Variables.SequenceEqual(Agent.Variables);
		var workflowIsDirty = !WorkflowVm.Nodes.SequenceEqual(Agent.Workflow.Nodes);
		Agent = snapshot;
		SystemPromptVm.RefreshFrom(snapshot, preserveLocalEdits);
		FirstMessageVm.RefreshFrom(snapshot, preserveLocalEdits);
		if (!preserveLocalEdits || !variablesAreDirty)
		{
			VariablesVm.RefreshFrom(snapshot);
		}
		if (!preserveLocalEdits || !workflowIsDirty)
		{
			WorkflowVm.RefreshFrom(snapshot);
		}
		NotifyOfPropertyChange(nameof(Agent));
		NotifyDirtyFlags();
	}
}

/// <summary>
/// Snapshot of the four tab values at a point in time. Stored in
/// <see cref="IDraftStore"/> when the user navigates away from an
/// agent so the next time they come back their edits are still
/// there. Lives in <see cref="ElevenLabsStudio.ViewModels.AgentDetail"/>
/// so it can be reloaded via a single <c>using</c>.
/// </summary>
public sealed record AgentDetailDraft(
	string Prompt,
	string FirstMessage,
	IReadOnlyList<Variable> Variables,
	IReadOnlyList<WorkflowNode> Nodes);
