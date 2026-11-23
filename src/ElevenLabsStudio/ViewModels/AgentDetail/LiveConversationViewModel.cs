using System.Globalization;
using System.IO;
using System.Collections.Specialized;
using System.Windows;
using Caliburn.Micro;
using ElevenLabsStudio.Core.Abstractions;
using ElevenLabsStudio.Core.Domain;
using ElevenLabsStudio.Core.MVVM;
using ElevenLabsStudio.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Wpf;

namespace ElevenLabsStudio.ViewModels.AgentDetail;

public sealed class LiveConversationViewModel : ScreenBase, IDisposable
{
	public const string DefaultBranchId = "agtbrch_7101m2hctwtefwtrt0jc1eaw7m9t";
	private readonly Agent _agent;
	private readonly IRealtimeConversationClient _client;
	private readonly IDialogService _dialog;
	private readonly IClockService _clock;
	private readonly ILogger<LiveConversationViewModel> _logger;
	private readonly IWindowManager? _windows;
	private readonly IDynamicVariableStore? _variableStore;
	private readonly IConversationInitiationClient? _initiation;
	private CancellationTokenSource? _pendingStart;
	private readonly Dictionary<string, DynamicVariableEntry[]> _scenarioValues = new(StringComparer.Ordinal);
	private IRealtimeConversationSession? _session;
	private IDisposable? _elapsedTimer;
	private DateTime? _startedAt;
	private RealtimeConversationStatus _status = RealtimeConversationStatus.Disconnected;
	private RealtimeConversationMode _mode = RealtimeConversationMode.Unknown;
	private string? _conversationId;
	private bool _isMuted;
	private float _inputVolume;
	private float _outputVolume;
	private string _branchId = DefaultBranchId;
	private string _environment = "production";
	private InitialWebhookVariableScenario _selectedVariableScenario;
	private TimeSpan _elapsed;
	private bool _disposed;

	public LiveConversationViewModel(
		Agent agent,
		IRealtimeConversationClient client,
		IDialogService dialog,
		IClockService clock,
		ILogger<LiveConversationViewModel> logger,
		IWindowManager? windows = null,
		IDynamicVariableStore? variableStore = null,
		IConversationInitiationClient? initiation = null)
	{
		_agent = agent;
		_client = client;
		_dialog = dialog;
		_clock = clock;
		_logger = logger;
		_windows = windows;
		_variableStore = variableStore;
		_initiation = initiation;
		Transcript.CollectionChanged += OnTranscriptCollectionChanged;
		_selectedVariableScenario = VariableScenarios[0];
		LoadScenarioVariables(_selectedVariableScenario);
	}

	/// <summary>
	/// Follow the latest line when the transcript grows, but only if the
	/// reader was already there. A thumb dragged up to reread an earlier
	/// turn stays where it was.
	/// </summary>
	internal static bool ShouldFollowTranscript(
		double extentHeight,
		double verticalOffset,
		double viewportHeight,
		double extentHeightChange,
		double slack = 24)
	{
		if (extentHeightChange <= 0) return false;
		var distanceFromBottom = extentHeight - verticalOffset - viewportHeight;
		return distanceFromBottom <= extentHeightChange + slack;
	}

	protected override async void OnViewLoaded(object view)
	{
		base.OnViewLoaded(view);
		if (_disposed || view is not FrameworkElement element) return;
		if (element.FindName("AudioHost") is not WebView2 host) return;
		if (_client is not WebViewRealtimeConversationClient client) return;
		try
		{
			await client.AttachAsync(host);
		}
		catch (Exception ex)
		{
			// Start reports a useful failure if the host never became
			// ready (for example, missing WebView2 runtime).
			_logger.LogWarning(ex, "Realtime audio host did not initialize for {AgentId}", AgentId);
		}
	}

	public BindableCollection<RealtimeTranscriptMessage> Transcript { get; } = new();
	public BindableCollection<DynamicVariableEntry> DynamicVariables { get; } = new();
	public bool HasTranscript => Transcript.Count > 0;
	public bool HasNoTranscript => !HasTranscript;
	public IReadOnlyList<InitialWebhookVariableScenario> VariableScenarios { get; } =
		ReferenceTesterInitialWebhookVariables.Scenarios;

	public string AgentName => _agent.Name;
	public string AgentId => _agent.AgentId;

	public string BranchId
	{
		get => _branchId;
		set => Set(ref _branchId, value);
	}

	public string Environment
	{
		get => _environment;
		set => Set(ref _environment, string.IsNullOrWhiteSpace(value) ? "production" : value.Trim());
	}

	public InitialWebhookVariableScenario SelectedVariableScenario
	{
		get => _selectedVariableScenario;
		set
		{
			ArgumentNullException.ThrowIfNull(value);
			if (_selectedVariableScenario == value || !CanStart) return;
			_scenarioValues[_selectedVariableScenario.Key] = DynamicVariables
				.Select(v => v.Copy()).ToArray();
			Set(ref _selectedVariableScenario, value);
			LoadScenarioVariables(value);
		}
	}

	public async Task EditDynamicVariablesAsync()
	{
		if (!CanStart || _windows is null) return;
		var scenario = SelectedVariableScenario;
		var editor = new DynamicVariablesDialogViewModel(scenario.DisplayName, DynamicVariables);
		if (await _windows.ShowDialogAsync(editor) != true || editor.Result is null
			|| _disposed || !CanStart || SelectedVariableScenario != scenario) return;
		DynamicVariables.Clear();
		DynamicVariables.AddRange(editor.Result.Select(v => v.Copy()));
		string? backupPath;
		try
		{
			backupPath = _variableStore?.Save(scenario.Key, editor.Result);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			_logger.LogWarning(ex, "Could not save dynamic variables for scenario {Scenario}", scenario.Key);
			await _dialog.ShowErrorAsync("Could not save parameters",
				"Your changes apply to this session. Studio could not save them for the next launch.");
			return;
		}
		if (backupPath is not null)
			await _dialog.ShowInfoAsync("Scenario parameters recovered",
				$"Your current scenario was saved. Studio kept the damaged settings file at:\n{backupPath}");
	}

	public RealtimeConversationStatus Status
	{
		get => _status;
		private set
		{
			if (!Set(ref _status, value)) return;
			NotifyOfPropertyChange(nameof(StatusText));
			NotifyOfPropertyChange(nameof(IsConnected));
			NotifyOfPropertyChange(nameof(ShowConnectionStatus));
			NotifyOfPropertyChange(nameof(CanStart));
			NotifyOfPropertyChange(nameof(CanStop));
		}
	}

	public string StatusText => Status switch
	{
		RealtimeConversationStatus.Disconnected => "Disconnected",
		RealtimeConversationStatus.Connecting => "Connecting",
		RealtimeConversationStatus.Connected => "In call",
		RealtimeConversationStatus.Disconnecting => "Disconnecting",
		RealtimeConversationStatus.Failed => "Failed",
		_ => "Unknown",
	};

	/// <summary>
	/// Idle is not a connection failure. "Disconnected" after a normal
	/// goodbye reads as a dropped call, so the badge stays hidden until
	/// a session is actually starting, live, ending, or failed.
	/// </summary>
	public bool ShowConnectionStatus => Status != RealtimeConversationStatus.Disconnected;

	public RealtimeConversationMode Mode
	{
		get => _mode;
		private set
		{
			if (!Set(ref _mode, value)) return;
			NotifyOfPropertyChange(nameof(ModeText));
			NotifyOfPropertyChange(nameof(ShowMode));
		}
	}

	public bool ShowMode =>
		Mode is RealtimeConversationMode.Listening or RealtimeConversationMode.Speaking;

	public string ModeText => Mode switch
	{
		RealtimeConversationMode.Listening => "Listening",
		RealtimeConversationMode.Speaking => "Speaking",
		_ => "—",
	};

	public string? ConversationId
	{
		get => _conversationId;
		private set => Set(ref _conversationId, value);
	}

	public bool IsConnected => Status == RealtimeConversationStatus.Connected;
	public bool CanStart => !_disposed && _session is null && !IsBusy;
	public bool CanStop => _session is not null;

	public bool IsMuted
	{
		get => _isMuted;
		private set
		{
			if (!Set(ref _isMuted, value)) return;
			NotifyOfPropertyChange(nameof(MuteButtonText));
		}
	}

	public string MuteButtonText => IsMuted ? "Unmute microphone" : "Mute microphone";

	public float InputVolume
	{
		get => _inputVolume;
		private set => Set(ref _inputVolume, value);
	}

	public float OutputVolume
	{
		get => _outputVolume;
		private set => Set(ref _outputVolume, value);
	}

	public TimeSpan Elapsed
	{
		get => _elapsed;
		private set
		{
			if (!Set(ref _elapsed, value)) return;
			NotifyOfPropertyChange(nameof(ElapsedText));
		}
	}

	public string ElapsedText => string.Format(
		CultureInfo.InvariantCulture,
		"{0:00}:{1:00}",
		(int)Elapsed.TotalMinutes,
		Elapsed.Seconds);

	public async Task StartAsync(CancellationToken ct = default)
	{
		if (!CanStart) return;
		using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
		_pendingStart = pending;

		IsBusy = true;
		BusyMessage = "Loading call parameters…";
		Status = RealtimeConversationStatus.Connecting;
		Transcript.Clear();
		ConversationId = null;
		Mode = RealtimeConversationMode.Unknown;
		try
		{
			pending.Token.ThrowIfCancellationRequested();
			var options = await CreateOptionsAsync(pending.Token);
			pending.Token.ThrowIfCancellationRequested();
			BusyMessage = "Connecting to agent…";
			var session = await _client.StartAsync(options, pending.Token);
			if (pending.IsCancellationRequested)
			{
				// Release a late connection before another agent uses the shared realtime client.
				DisposeDetachedSession(session);
				pending.Token.ThrowIfCancellationRequested();
			}

			_session = session;
			Subscribe(session);
			ConversationId = session.ConversationId;
			Status = session.Status;
			if (Status == RealtimeConversationStatus.Connected)
			{
				BeginElapsed();
			}
		}
		catch (OperationCanceledException) when (pending.IsCancellationRequested)
		{
			Status = RealtimeConversationStatus.Disconnected;
			ct.ThrowIfCancellationRequested();
		}
		catch (Exception ex)
		{
			if (_disposed) return;
			Status = RealtimeConversationStatus.Failed;
			await ShowFailureAsync("Could not start conversation", ex.Message, ex);
		}
		finally
		{
			_pendingStart = null;
			IsBusy = false;
			BusyMessage = null;
			NotifyOfPropertyChange(nameof(CanStart));
			NotifyOfPropertyChange(nameof(CanStop));
		}
	}

	public async Task StopAsync(CancellationToken ct = default)
	{
		var session = _session;
		if (session is null) return;

		Status = RealtimeConversationStatus.Disconnecting;
		try
		{
			await session.StopAsync(ct);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			_logger.LogWarning(ex, "Realtime conversation stop failed for {AgentId}", AgentId);
			await ShowFailureAsync("Could not end conversation", ex.Message, ex);
			HandleDisconnected();
		}
	}

	public async Task ToggleMuteAsync(CancellationToken ct = default)
	{
		if (_session is null) return;
		var muted = !IsMuted;
		try
		{
			await _session.SetMutedAsync(muted, ct);
			IsMuted = muted;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			await ShowFailureAsync("Could not change microphone state", ex.Message, ex);
		}
	}

	public void Dispose()
	{
		if (_disposed) return;
		_disposed = true;
		_pendingStart?.Cancel();
		Transcript.CollectionChanged -= OnTranscriptCollectionChanged;
		StopElapsed();
		Unsubscribe(_session);
		if (_session is not null)
		{
			DisposeDetachedSession(_session);
			_session = null;
		}
	}

	/// <summary>
	/// Fire-and-forget teardown for a session nobody is holding on to.
	/// WebViewRealtimeConversationSession.DisposeAsync already swallows
	/// the InvalidOperationException that fires when the browser is
	/// detached before stop completes — but anything else thrown would
	/// become an unobserved task exception, so route it to the log.
	/// </summary>
	private void DisposeDetachedSession(IRealtimeConversationSession session) =>
		_ = session.DisposeAsync().AsTask().ContinueWith(
			t => _logger.LogError(t.Exception, "Session.DisposeAsync threw for {AgentId}", AgentId),
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.RunContinuationsAsynchronously,
			TaskScheduler.Default);

	private async Task<RealtimeConversationOptions> CreateOptionsAsync(CancellationToken ct)
	{
		if (_initiation is null)
			throw new InvalidOperationException("The call initialization webhook is unavailable.");
		var caller = DynamicVariableEntry.FindCallerNumber(DynamicVariables);
		if (string.IsNullOrWhiteSpace(caller))
			throw new InvalidOperationException("Enter a caller number in Set parameters before starting a conversation.");

		var calledNumber = DynamicVariableEntry.FindCalledNumber(DynamicVariables);
		var response = await _initiation.FetchAsync(AgentId, caller, ct, calledNumber);
		var variables = new Dictionary<string, object?>(response, StringComparer.Ordinal);
		foreach (var entry in DynamicVariables.Where(v => v.IsOverridden && !DynamicVariableEntry.IsPhoneKey(v.Key)))
			variables[entry.Key.Trim()] = entry.Value;

		return new RealtimeConversationOptions(AgentId,
			string.IsNullOrWhiteSpace(BranchId) ? null : BranchId.Trim(), Environment, variables);
	}

	private void LoadScenarioVariables(InitialWebhookVariableScenario scenario)
	{
		DynamicVariables.Clear();
		if (_scenarioValues.TryGetValue(scenario.Key, out var saved))
		{
			DynamicVariables.AddRange(saved.Select(v => v.Copy()));
			return;
		}

		var defaults = scenario.Variables.Select(pair =>
			new DynamicVariableEntry(pair.Key, pair.Value?.ToString() ?? string.Empty)).ToArray();
		IReadOnlyList<DynamicVariableEntry> rows = defaults;
		if (_variableStore?.TryLoad(scenario.Key, out var loaded) == true) rows = loaded;
		var caller = DynamicVariableEntry.FindCallerNumber(rows) ?? DynamicVariableEntry.FindCallerNumber(defaults);
		DynamicVariables.Add(new DynamicVariableEntry("caller_id", caller ?? string.Empty));
		if (DynamicVariableEntry.FindCalledNumber(rows) is { } calledNumber)
			DynamicVariables.Add(new DynamicVariableEntry("called_number", calledNumber));
		var fields = rows.Where(v => !DynamicVariableEntry.IsPhoneKey(v.Key))
			.GroupBy(v => v.Key, StringComparer.Ordinal)
			.Select(group => group.Last().Copy()).ToList();
		// Older parameter files used caller_id_norm and allowed partial presets.
		// Current saves include caller_id and preserve the user's removed rows.
		if (!rows.Any(v => string.Equals(v.Key, "caller_id", StringComparison.OrdinalIgnoreCase)))
		{
			var savedKeys = fields.Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
			fields.AddRange(defaults.Where(v => !DynamicVariableEntry.IsPhoneKey(v.Key) && !savedKeys.Contains(v.Key)));
		}
		DynamicVariables.AddRange(fields);
	}

	private void Subscribe(IRealtimeConversationSession session)
	{
		session.StatusChanged += OnStatusChanged;
		session.ModeChanged += OnModeChanged;
		session.TranscriptReceived += OnTranscriptReceived;
		session.VolumeChanged += OnVolumeChanged;
		session.Error += OnError;
	}

	private void Unsubscribe(IRealtimeConversationSession? session)
	{
		if (session is null) return;
		session.StatusChanged -= OnStatusChanged;
		session.ModeChanged -= OnModeChanged;
		session.TranscriptReceived -= OnTranscriptReceived;
		session.VolumeChanged -= OnVolumeChanged;
		session.Error -= OnError;
	}

	private void OnStatusChanged(object? sender, RealtimeConversationStatusChangedEventArgs e)
	{
		Status = e.Status;
		ConversationId = e.ConversationId ?? ConversationId;
		if (e.Status == RealtimeConversationStatus.Connected)
		{
			IsBusy = false;
			BeginElapsed();
		}
		else if (e.Status is RealtimeConversationStatus.Disconnected or RealtimeConversationStatus.Failed)
		{
			HandleDisconnected();
		}
	}

	private void OnModeChanged(object? sender, RealtimeConversationModeChangedEventArgs e)
	{
		if (!IsConnected) return;
		Mode = e.Mode;
	}

	private void OnTranscriptReceived(object? sender, RealtimeTranscriptEventArgs e) => Transcript.Add(e.Message);

	private void OnTranscriptCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
	{
		NotifyOfPropertyChange(nameof(HasTranscript));
		NotifyOfPropertyChange(nameof(HasNoTranscript));
	}

	private void OnVolumeChanged(object? sender, RealtimeConversationVolumeChangedEventArgs e)
	{
		if (!IsConnected) return;
		InputVolume = Math.Clamp(e.Input, 0f, 1f);
		OutputVolume = Math.Clamp(e.Output, 0f, 1f);
	}

	private void OnError(object? sender, RealtimeConversationErrorEventArgs e)
	{
		Status = RealtimeConversationStatus.Failed;
		_logger.LogWarning(e.Exception, "Realtime conversation error for {AgentId}", AgentId);
		// OnError is a synchronous event handler, so we can't await here
		// (async void would surface unobserved exceptions on the finalizer).
		// Attach a fault-only continuation so any throw inside the dialog
		// service still lands in the log instead of disappearing.
		_ = ShowFailureAsync("Realtime conversation error", e.Exception.Message, e.Exception)
			.ContinueWith(
				t => _logger.LogError(t.Exception, "ShowFailureAsync threw for {AgentId}", AgentId),
				CancellationToken.None,
				TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.RunContinuationsAsynchronously,
				TaskScheduler.Default);
	}

	private void HandleDisconnected()
	{
		StopElapsed();
		ClearLiveIndicators();
		IsBusy = false;
		Unsubscribe(_session);
		_session = null;
		IsMuted = false;
		NotifyOfPropertyChange(nameof(CanStart));
		NotifyOfPropertyChange(nameof(CanStop));
	}

	private void ClearLiveIndicators()
	{
		Mode = RealtimeConversationMode.Unknown;
		InputVolume = 0f;
		OutputVolume = 0f;
	}

	private void BeginElapsed()
	{
		if (_elapsedTimer is not null) return;
		_startedAt ??= _clock.Now;
		_elapsedTimer = _clock.Start(TimeSpan.FromMilliseconds(500), UpdateElapsed);
	}

	private void UpdateElapsed()
	{
		if (_elapsedTimer is null || _startedAt is not { } startedAt) return;
		Elapsed = _clock.Now - startedAt;
	}

	private void StopElapsed()
	{
		_elapsedTimer?.Dispose();
		_elapsedTimer = null;
		_startedAt = null;
		Elapsed = TimeSpan.Zero;
	}

	private async Task ShowFailureAsync(string title, string message, Exception exception)
	{
		_logger.LogWarning(exception, "{Title} for realtime conversation {AgentId}", title, AgentId);
		await _dialog.ShowErrorAsync(title, message);
	}

}
