using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;

using AiNET.Providers;
using HelpNET.Assistants;
using HelpNET.Content;
using HelpNET.Session;
using Microsoft.Extensions.AI;

using TapeWinNET.Help;

namespace TapeWinNET.ViewModels;


// ── Display model for one chat message ───────────────────────────────────────

/// <summary>Whether a chat item is a user query or an assistant answer.</summary>
public enum ConversationItemRole { User, Assistant }

/// <summary>
/// Represents one row in the Chat subpane conversation list.
/// </summary>
public sealed class ConversationItem
{
    /// <summary>Role of the speaker.</summary>
    public ConversationItemRole Role { get; init; }

    /// <summary>
    /// Rendered <see cref="FlowDocument"/> for assistant answers,
    /// or <c>null</c> for user queries (rendered as plain text).
    /// </summary>
    public FlowDocument? Document { get; init; }

    /// <summary>Plain text for user query bubbles.</summary>
    public string? PlainText { get; init; }

    /// <summary>Suggested related-topic chips (assistant answers only).</summary>
    public IReadOnlyList<HelpTopicRef> SuggestedTopics { get; init; } = [];

    /// <summary>Suggested action buttons (assistant answers only).</summary>
    public IReadOnlyList<HelpActionRef> SuggestedActions { get; init; } = [];
}

// ── ViewModel ────────────────────────────────────────────────────────────────

/// <summary>
/// ViewModel for the <see cref="Controls.HelpPane"/> UserControl.
/// </summary>
public sealed class HelpPaneViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly IHelpSession    _session;
    private readonly IHelpPaneHost   _host;
    private readonly IHelpActionRouter _actions;
    private readonly MarkdownRenderer  _renderer;

    /// <summary>Exposes the renderer so the host control can delegate hyperlink clicks.</summary>
    internal MarkdownRenderer Renderer => _renderer;

    /// <summary>Exposes the session so the host control can call glossary and control-help lookups.</summary>
    internal IHelpSession Session => _session;

    /// <summary>Exposes the host so the HelpPane control can call overlay hooks (Reveal, Guide Me).</summary>
    internal IHelpPaneHost Host => _host;

    /// <summary>
    /// Exposes the action router so <see cref="Help.DialogHelpPaneController"/> can check for
    /// a pending walkthrough continuation handoff after the pane is first opened.
    /// </summary>
    internal IHelpActionRouter GetActionRouter() => _actions;

    /// <summary>The currently active walkthrough script; null when no tour is running.</summary>
    internal WalkthroughScript? ActiveTour => _activeTour;

    /// <summary>Zero-based index of the currently shown walkthrough step.</summary>
    internal int StepIndex => _stepIndex;

    private FlowDocument? _currentDocument;
    private string?       _currentTopicTitle;
    private string        _searchText   = string.Empty;
    private string        _pendingQuery = string.Empty;
    private bool          _isBusy;
    private bool          _isPaneOpen;
    private bool          _isAsking;
    private bool          _isRevealActive;
    private bool          _isGuideActive;
    private double        _chatPaneHeight = 200.0;
    private string        _thinkingAnimationText = string.Empty;
    private HelpAssistantMode _assistantMode;

    // Pulsing-star animation shown below the chat input while the AI is thinking
    private readonly DispatcherTimer    _thinkTimer;
    private int                         _thinkFrame;
    private CancellationTokenSource?    _askCts;
    private static readonly string[] ThinkFrames = ["★", "✦", "✧", "✶"];
    // Stop icon (solid square) shown on the Ask button while thinking
    private const string StopLabel  = "\u25A0";
    private const string AskLabel   = "Ask";

    // ── Walkthrough (Guide Me) state ──────────────────────────────────────────

    // The active tour; null when no tour is running.
    private WalkthroughScript? _activeTour;
    private string?            _activeTourTitle;
    private int                _stepIndex;
    private readonly HelpActionRouter? _hardRouter; // cached cast used for walkthrough action invocation

    // ── Construction ─────────────────────────────────────────────────────────

    public HelpPaneViewModel(
        IHelpSession      session,
        IHelpPaneHost     host,
        IHelpActionRouter actions)
    {
        _session  = session;
        _host     = host;
        _actions  = actions;
        _renderer = new MarkdownRenderer(session, actions);

        ConversationItems   = [];
        SearchSuggestions   = [];

        // Pulsing-star timer — ticks only while IsAsking; updates the animation strip below the input
        _thinkTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _thinkTimer.Tick += (_, _) =>
        {
            _thinkFrame = (_thinkFrame + 1) % ThinkFrames.Length;
            ThinkingAnimationText = ThinkFrames[_thinkFrame];
        };

        // Initialise assistant mode badge
        _assistantMode = session.AssistantMode;

        // Wire session events (always marshalled to the UI thread)
        _session.CurrentTopicChanged += OnCurrentTopicChanged;
        _session.AnswerReceived      += OnAnswerReceived;
        _session.AssistantModeChanged += OnAssistantModeChanged;

        // Commands
        BackCommand    = new RelayCommand(async () => await ExecuteBack(),    () => _session.BackHistory.Count > 0);
        ForwardCommand = new RelayCommand(async () => await ExecuteForward(), () => _session.ForwardHistory.Count > 0);
        HomeCommand    = new AsyncRelayCommand(async _ => await ExecuteHome());
        AskCommand     = new AsyncRelayCommand(async _ => await ExecuteAsk(), _ => (!string.IsNullOrWhiteSpace(_pendingQuery) && !_isBusy) || _isAsking);
        ClearChatCommand   = new RelayCommand(ExecuteClearChat);
        CloseCommand       = new RelayCommand(ExecuteClose);
        NavigateCommand    = new AsyncRelayCommand(async p => await ExecuteNavigate(p as string));
        NavigateTopicRefCommand = new AsyncRelayCommand(async p => await ExecuteNavigate((p as HelpTopicRef)?.Id));
        InvokeActionCommand     = new RelayCommand(p => { if (p is HelpActionRef a) _actions.Invoke(a.ActionId); });
        OpenAiSetupCommand      = new AsyncRelayCommand(async _ => await Services.AppAiSessionHost.ReconfigureAndNotifyAsync());
        RevealCommand           = new RelayCommand(ExecuteReveal, () => _isPaneOpen && _session.CurrentTopic != null && _host.CanReveal());

        // Guide Me — enabled when the pane is open, the host has at least one tour, and the host allows it.
        GuideMeCommand  = new AsyncRelayCommand(async _ => await ExecuteGuideMe(), _ => _isPaneOpen && _host.HostHasWalkthroughs(_session) && _host.CanGuideMe());
        NextStepCommand = new RelayCommand(ExecuteNextStep, () => _isGuideActive);
        BackStepCommand = new RelayCommand(ExecuteBackStep, () => _isGuideActive && _stepIndex > 0);

        // Cache the concrete HelpActionRouter if available (used for walkthrough action steps).
        _hardRouter = _actions as HelpActionRouter;
    }

    // ── Events ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Raised by <see cref="CloseCommand"/> to let the host window close itself.
    /// </summary>
    public event EventHandler? PaneCloseRequested;

    /// <summary>
    /// Raised when a session operation fails unexpectedly.
    /// The <see cref="string"/> argument is a human-readable error description.
    /// The host (MainWindow) subscribes to forward the message to the log pane.
    /// </summary>
    public event EventHandler<string>? SessionError;

    /// <summary>
    /// Raised for user-noticeable but non-error conditions (e.g. thinking aborted by user).
    /// The host (MainWindow) subscribes to forward the message to the log pane as a warning.
    /// </summary>
    public event EventHandler<string>? SessionWarning;

    /// <summary>
    /// Raised with transient informational messages (e.g. "AI is preparing an answer…").
    /// The host (MainWindow) subscribes to forward the message to the log pane as a sub entry.
    /// </summary>
    public event EventHandler<string>? SessionInfo;

    /// <summary>
    /// Raised when <see cref="IsRevealActive"/> changes so <see cref="Controls.HelpPane"/>
    /// can activate or deactivate the <see cref="Help.Overlays.RevealOverlay"/>.
    /// The boolean argument is the new value of <see cref="IsRevealActive"/>.
    /// </summary>
    public event EventHandler<bool>? RevealRequested;

    /// <summary>
    /// Raised when <see cref="IsGuideActive"/> changes so <see cref="Controls.HelpPane"/>
    /// can activate or deactivate the <see cref="Help.Overlays.WalkthroughOverlay"/>.
    /// The boolean argument is the new value of <see cref="IsGuideActive"/>.
    /// </summary>
    public event EventHandler<bool>? GuideRequested;

    // ── Bindable properties ───────────────────────────────────────────────────

    /// <summary>Rendered FlowDocument for the content subpane.</summary>
    public FlowDocument? CurrentDocument
    {
        get => _currentDocument;
        private set => SetProperty(ref _currentDocument, value);
    }

    /// <summary>Title of the currently displayed topic.</summary>
    public string? CurrentTopicTitle
    {
        get => _currentTopicTitle;
        private set => SetProperty(ref _currentTopicTitle, value);
    }

    /// <summary>Id of the currently displayed topic; <c>null</c> when no topic is loaded.</summary>
    public string? CurrentTopicId => _session.CurrentTopic?.Id;

    /// <summary>Text typed in the search box (triggers live suggestions).</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                _ = UpdateSearchSuggestionsAsync(value);
        }
    }

    /// <summary>Text typed in the chat input box.</summary>
    public string PendingQuery
    {
        get => _pendingQuery;
        set => SetProperty(ref _pendingQuery, value);
    }

    /// <summary><see langword="true"/> while an async operation is in flight.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    /// <summary>Whether the HelpPane is currently open/visible.</summary>
    public bool IsPaneOpen
    {
        get => _isPaneOpen;
        set
        {
            if (SetProperty(ref _isPaneOpen, value))
                RelayCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// <see langword="true"/> while the Reveal overlay is active on the host window.
    /// Setting this raises <see cref="RevealRequested"/> so <see cref="Controls.HelpPane"/>
    /// can activate or deactivate the overlay.
    /// </summary>
    public bool IsRevealActive
    {
        get => _isRevealActive;
        set
        {
            if (SetProperty(ref _isRevealActive, value))
            {
                OnPropertyChanged(nameof(RevealButtonLabel));
                RevealRequested?.Invoke(this, value);
            }
        }
    }

    /// <summary>Toggle label for the Reveal button: <c>"Reveal"</c> ↔ <c>"Exit Reveal"</c>.</summary>
    public string RevealButtonLabel => _isRevealActive ? "Exit Reveal" : "Reveal";

    // ── Guide Me (Walkthrough) properties ─────────────────────────────────────

    /// <summary>
    /// <see langword="true"/> while a walkthrough tour is active on the host window.
    /// Setting this raises <see cref="GuideRequested"/> so <see cref="Controls.HelpPane"/>
    /// can activate or deactivate the <see cref="Help.Overlays.WalkthroughOverlay"/>.
    /// </summary>
    public bool IsGuideActive
    {
        get => _isGuideActive;
        private set
        {
            if (SetProperty(ref _isGuideActive, value))
            {
                OnPropertyChanged(nameof(GuideButtonLabel));
                OnPropertyChanged(nameof(IsGuideHeaderVisible));
                OnPropertyChanged(nameof(IsActionStep));
                OnPropertyChanged(nameof(IsLastStep));
                // Re-evaluate all canExecute affected by tour state.
                RelayCommand.RaiseCanExecuteChanged();
                GuideRequested?.Invoke(this, value);
            }
        }
    }

    /// <summary>Toggle label for the Guide Me button: <c>"Guide Me"</c> ↔ <c>"Exit Guide"</c>.</summary>
    public string GuideButtonLabel => _isGuideActive ? "Exit Guide" : "Guide Me";

    /// <summary>Header strip visibility — true when a tour is active.</summary>
    public bool IsGuideHeaderVisible => _isGuideActive;

    /// <summary>Header text shown in the guide strip while a tour is active.</summary>
    public string GuideHeader
    {
        get
        {
            if (_activeTour is null) return string.Empty;
            return $"🚶 {_activeTourTitle} — Step {_stepIndex + 1} of {_activeTour.Steps.Count}";
        }
    }

    /// <summary>
    /// The current walkthrough step, or <c>null</c> when no tour is active or the
    /// index is out of range.
    /// </summary>
    public WalkthroughStep? CurrentStep
        => _activeTour?.Steps.ElementAtOrDefault(_stepIndex);

    /// <summary>
    /// <see langword="true"/> when the current step is an action step so the footer shows
    /// "Do it ▶" rather than "Next ▶".
    /// </summary>
    public bool IsActionStep => CurrentStep?.IsActionStep == true;

    /// <summary>
    /// <see langword="true"/> when the current step is the last step in the tour so the footer displays
    /// "Finish" rather than "Next ▶".
    /// </summary>
    public bool IsLastStep => _activeTour is not null
        && _stepIndex == _activeTour.Steps.Count - 1 && !IsActionStep;

    /// <summary>Step body markdown for the current step (empty when no tour is active).</summary>
    public string CurrentStepBody => CurrentStep?.Body ?? string.Empty;

    /// <summary>Step title for the current step (empty when no tour is active).</summary>
    public string CurrentStepTitle => CurrentStep?.Title ?? string.Empty;

    /// <summary>
    /// Height (pixels) of the chat sub-pane.
    /// Set from <c>AppSettings.HelpPaneChatHeight</c> on pane open; updated live by the
    ///  <c>ChatSplitter_DragCompleted</c> handler in <see cref="Controls.HelpPane"/>; persisted
    ///  back to <c>AppSettings</c> when the pane closes or the window is saved.
    /// </summary>
    public double ChatPaneHeight
    {
        get => _chatPaneHeight;
        set => SetProperty(ref _chatPaneHeight, Math.Max(80.0, value));
    }

    /// <summary>Current retrieval/synthesis mode — shown in the header badge.</summary>
    public HelpAssistantMode AssistantMode
    {
        get => _assistantMode;
        private set => SetProperty(ref _assistantMode, value);
    }

    /// <summary>Human-readable mode badge text.</summary>
    public string AssistantModeBadge => _assistantMode switch
    {
        HelpAssistantMode.Rag      => "AI: RAG",
        HelpAssistantMode.Semantic => "AI: Semantic",
        _                          => "Local Search",
    };

    /// <summary>Navigation history availability — drives Back/Forward button state.</summary>
    public bool CanGoBack    => _session.BackHistory.Count > 0;
    public bool CanGoForward => _session.ForwardHistory.Count > 0;

    /// <summary>
    /// <see langword="true"/> while the AI assistant is preparing an answer.
    /// Drives the thinking animation strip and the Ask/Abort button state.
    /// </summary>
    public bool IsAsking
    {
        get => _isAsking;
        private set
        {
            if (SetProperty(ref _isAsking, value))
            {
                // Refresh the Ask button content and tooltip when thinking state changes
                OnPropertyChanged(nameof(AskButtonContent));
                OnPropertyChanged(nameof(AskButtonTooltip));
                // Re-evaluate canExecute so the button becomes enabled as an abort control
                //  even when the query text box is empty.
                AsyncRelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>
    /// Content of the Ask button: <c>"Ask"</c> normally, stop icon (■) while thinking.
    /// </summary>
    public string AskButtonContent => _isAsking ? StopLabel : AskLabel;

    /// <summary>Tooltip for the Ask button, context-sensitive to thinking state.</summary>
    public string AskButtonTooltip => _isAsking ? "Abort thinking" : "Ask";

    /// <summary>
    /// Pulsing multi-star text displayed below the chat input while the AI is thinking.
    /// </summary>
    public string ThinkingAnimationText
    {
        get => _thinkingAnimationText;
        private set => SetProperty(ref _thinkingAnimationText, value);
    }

    // ── Collections ───────────────────────────────────────────────────────────

    /// <summary>Chat subpane messages (user + assistant turns).</summary>
    public ObservableCollection<ConversationItem> ConversationItems { get; }

    /// <summary>Live search suggestions from the header search box.</summary>
    public ObservableCollection<HelpSearchHit> SearchSuggestions { get; }

    // ── Commands ─────────────────────────────────────────────────────────────

    public ICommand BackCommand             { get; }
    public ICommand ForwardCommand          { get; }
    public ICommand HomeCommand             { get; }
    public ICommand AskCommand              { get; }
    public ICommand ClearChatCommand        { get; }
    public ICommand CloseCommand            { get; }
    public ICommand NavigateCommand         { get; }
    /// <summary>Navigate to a topic from a <see cref="HelpTopicRef"/> chip.</summary>
    public ICommand NavigateTopicRefCommand { get; }
    /// <summary>Invoke a host action from a <see cref="HelpActionRef"/> button.</summary>
    public ICommand InvokeActionCommand     { get; }
    public ICommand OpenAiSetupCommand      { get; }

    /// <summary>
    /// Toggles the Reveal overlay.
    /// Enabled only when the pane is open and a topic is loaded.
    /// </summary>
    public ICommand RevealCommand { get; }

    /// <summary>Starts or exits the Guide Me walkthrough tour.</summary>
    public ICommand GuideMeCommand  { get; }
    /// <summary>Advances to the next step (or runs the action on an action step).</summary>
    public ICommand NextStepCommand { get; }
    /// <summary>Goes back one step. Disabled at step 0.</summary>
    public ICommand BackStepCommand { get; }

    // ── Public helpers ────────────────────────────────────────────────────────

    /// <summary>
    /// Navigates to the given topic id.  Called during pane open to restore the
    /// last-viewed topic or to respond to an F1 press.
    /// </summary>
    public async Task NavigateToAsync(string topicId, CancellationToken ct = default)
    {
        await ExecuteNavigate(topicId, ct);
    }

    /// <summary>Navigates to the home topic.</summary>
    public async Task GoHomeAsync(CancellationToken ct = default)
    {
        await ExecuteHome(ct);
    }

    // ── Session event handlers ────────────────────────────────────────────────

    private void OnCurrentTopicChanged(object? sender, EventArgs e)
    {
        Dispatch(() =>
        {
            var topic = _session.CurrentTopic;
            CurrentTopicTitle = topic?.Title;
            CurrentDocument   = topic is not null
                ? _renderer.Render(topic.MarkdownBody)
                : null;

            OnPropertyChanged(nameof(CanGoBack));
            OnPropertyChanged(nameof(CanGoForward));
            OnPropertyChanged(nameof(CurrentTopicId));
            // Re-evaluate Reveal canExecute whenever the loaded topic changes.
            RelayCommand.RaiseCanExecuteChanged();
        });
    }

    private void OnAnswerReceived(object? sender, HelpAssistantResponse response)
    {
        Dispatch(() =>
        {
            // The user query was already appended in ExecuteAsk; add the answer now.
            var answerDoc = _renderer.Render(response.AnswerMarkdown);
            ConversationItems.Add(new ConversationItem
            {
                Role            = ConversationItemRole.Assistant,
                Document        = answerDoc,
                SuggestedTopics = response.SuggestedTopics,
                SuggestedActions = response.SuggestedActions,
            });
        });
    }

    private void OnAssistantModeChanged(object? sender, EventArgs e)
    {
        Dispatch(() =>
        {
            AssistantMode = _session.AssistantMode;
            OnPropertyChanged(nameof(AssistantModeBadge));
        });
    }

    // ── Command implementations ───────────────────────────────────────────────

    private async Task ExecuteBack()
    {
        await TrySessionAsync(
            () => _session.BackAsync(CancellationToken.None),
            "Help: navigation back failed.");
    }

    private async Task ExecuteForward()
    {
        await TrySessionAsync(
            () => _session.ForwardAsync(CancellationToken.None),
            "Help: navigation forward failed.");
    }

    private async Task ExecuteHome(CancellationToken ct = default)
    {
        await TrySessionAsync(
            () => _session.HomeAsync(ct),
            "Help: could not navigate to home topic. Check that help content is embedded correctly.");
    }

    private async Task ExecuteNavigate(string? topicId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(topicId)) return;
        await TrySessionAsync(
            () => _session.NavigateAsync(new HelpNavigationRequest(topicId), ct),
            $"Help: could not navigate to topic '{topicId}'.");
    }

    private async Task ExecuteAsk()
    {
        // If already thinking, the button acts as abort
        if (_isAsking)
        {
            _askCts?.Cancel();
            return;
        }

        var query = _pendingQuery.Trim();
        if (string.IsNullOrEmpty(query)) return;

        // Append the user bubble immediately
        ConversationItems.Add(new ConversationItem
        {
            Role      = ConversationItemRole.User,
            PlainText = query,
        });
        PendingQuery = string.Empty;

        // Signal that the AI is thinking — starts the button animation
        IsAsking = true;
        _thinkFrame = 0;
        ThinkingAnimationText = ThinkFrames[0];
        _thinkTimer.Start();
        _askCts = new CancellationTokenSource();

        // Notify the log pane (sub-level) which provider is preparing the answer
        var providerLabel = _session.AssistantMode != HelpAssistantMode.Lexical
            ? (App.AiSessionHost.CurrentConfig is { } cfg
                ? cfg.DisplayLabel
                : "AI assistant")
            : null;
        if (providerLabel is not null)
        {
            SessionInfo?.Invoke(this, $"{providerLabel} is preparing an answer…");

            // In-process local models load on their first request — this can take a while
            if (App.AiSessionHost.Current?.ChatClient?.GetService<OnnxGenAiChatClient>() is { IsModelLoaded: false })
                SessionInfo?.Invoke(this, "Loading the local AI model — the first answer may take a while…");
        }

        bool aborted = false;
        try
        {
            await TrySessionAsync(
                () => _session.AskAsync(query, _askCts.Token),
                "Help: the AI assistant did not respond. Check your AI provider settings.");
        }
        finally
        {
            // Check cancellation before disposing the source
            aborted = _askCts?.IsCancellationRequested ?? false;
            _thinkTimer.Stop();
            _askCts?.Dispose();
            _askCts = null;
            IsAsking = false;
            ThinkingAnimationText = string.Empty;
            if (aborted)
                SessionWarning?.Invoke(this, "Answering aborted by the user.");
            else
                SessionInfo?.Invoke(this, "Answering completed");
        }
    }

    private void ExecuteClearChat()
    {
        _session.ClearConversation();
        ConversationItems.Clear();
    }

    private void ExecuteReveal()
        => IsRevealActive = !_isRevealActive;

    private void ExecuteClose()
    {
        // Ensure both overlays are deactivated when the pane closes.
        if (_isRevealActive)
            IsRevealActive = false;
        if (_isGuideActive)
            EndTour();

        IsPaneOpen = false;
        _host.OnPaneClosed();
        PaneCloseRequested?.Invoke(this, EventArgs.Empty);
    }

    // ── Guide Me command implementations ──────────────────────────────────────

    private async Task ExecuteGuideMe()
    {
        // Exit if already running
        if (_isGuideActive)
        {
            EndTour();
            return;
        }

        var tours = _session.GetWalkthroughTopicsForHost(_host.HostName);
        if (tours.Count == 0) return;

        HelpTopic topic;
        WalkthroughScript script;
        if (tours.Count == 1)
        {
            (topic, script) = (tours[0].Topic, tours[0].Script);
        }
        else
        {
            // Show a SelectDialog on the UI thread for the user to choose
            var titles  = (IReadOnlyList<string>)[.. tours.Select(t => t.Topic.Title)];
            int chosen  = await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                var dlg = new SelectDialog("Guide Me", "Choose a tour:", titles)
                {
                    Owner = Window.GetWindow(Application.Current.MainWindow)
                };
                return dlg.ShowDialog() == true ? dlg.SelectedIndex : -1;
            });
            if (chosen < 0) return;
            (topic, script) = (tours[chosen].Topic, tours[chosen].Script);
        }

        StartWalkthrough(topic, script);
    }

    /// <summary>
    /// Starts a walkthrough tour from outside the VM (e.g. continuation handoff from
    /// <see cref="Help.DialogHelpPaneController"/>).
    /// </summary>
    internal void StartWalkthrough(HelpTopic topic, WalkthroughScript script)
    {
        _activeTour      = script;
        _activeTourTitle = topic.Title;
        _stepIndex       = 0;
        RenderCurrentStep();
        IsGuideActive = true;
    }

    private void ExecuteNextStep()
    {
        if (_activeTour is null) return;

        var step = _activeTour.Steps.ElementAtOrDefault(_stepIndex);
        if (step is null) return;

        if (step.IsActionStep)
        {
            // Run the action (with walkthrough handoff hint) then end this tour.
            if (!string.IsNullOrEmpty(step.ActionId))
            {
                if (_hardRouter is not null)
                    _hardRouter.InvokeFromWalkthrough(step.ActionId);
                else
                    _actions.Invoke(step.ActionId);
            }
            EndTour();
            return;
        }

        // Advance to next step
        _stepIndex++;
        if (_stepIndex >= _activeTour.Steps.Count)
        {
            // Tour complete
            EndTour();
            return;
        }

        RenderCurrentStep();
        // Notify the overlay to move the spotlight
        GuideRequested?.Invoke(this, true);
    }

    private void ExecuteBackStep()
    {
        if (_activeTour is null || _stepIndex <= 0) return;
        _stepIndex--;
        RenderCurrentStep();
        GuideRequested?.Invoke(this, true);
    }

    /// <summary>Renders the current step body into the content subpane.</summary>
    private void RenderCurrentStep()
    {
        var step = _activeTour?.Steps.ElementAtOrDefault(_stepIndex);
        if (step is null) return;

        // Render the step body as a FlowDocument so links in the body work.
        CurrentDocument   = string.IsNullOrWhiteSpace(step.Body)
            ? null
            : _renderer.Render(step.Body);
        CurrentTopicTitle = step.Title;

        // Notify all dependent properties
        OnPropertyChanged(nameof(GuideHeader));
        OnPropertyChanged(nameof(CurrentStep));
        OnPropertyChanged(nameof(IsActionStep));
        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(CurrentStepBody));
        OnPropertyChanged(nameof(CurrentStepTitle));
        RelayCommand.RaiseCanExecuteChanged();
        AsyncRelayCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Terminates the active tour and restores the pane to normal mode.</summary>
    private void EndTour()
    {
        _activeTour      = null;
        _activeTourTitle = null;
        _stepIndex       = 0;
        IsGuideActive    = false;

        // Navigate back to the host's default topic after the tour ends.
        var homeTopicId = _host.GetDefaultTopicId();
        _ = homeTopicId is not null
            ? ExecuteNavigate(homeTopicId)
            : ExecuteHome();
    }

    /// <summary>
    /// Called by <see cref="Controls.HelpPane"/> when the Esc key deactivates the overlay
    /// externally (outside the ViewModel command path).
    /// </summary>
    internal void NotifyGuideDeactivated()
    {
        if (_isGuideActive)
            EndTour();
    }

    private async Task UpdateSearchSuggestionsAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            SearchSuggestions.Clear();
            return;
        }

        var hits = await _session.SearchAsync(query, topK: 5, CancellationToken.None);
        Dispatch(() =>
        {
            SearchSuggestions.Clear();
            foreach (var hit in hits)
                SearchSuggestions.Add(hit);
        });
    }

    // ── Disposal ─────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        _thinkTimer.Stop();
        _session.CurrentTopicChanged  -= OnCurrentTopicChanged;
        _session.AnswerReceived       -= OnAnswerReceived;
        _session.AssistantModeChanged -= OnAssistantModeChanged;
        await _session.DisposeAsync();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Executes a session operation, setting <see cref="IsBusy"/> around it and catching
    /// any exception. On failure, raises <see cref="SessionError"/> with a human-readable
    /// message and renders a brief error notice into <see cref="CurrentDocument"/> so the
    /// pane doesn't go blank.
    /// </summary>
    private async Task TrySessionAsync(Func<Task> operation, string friendlyMessage)
    {
        IsBusy = true;
        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
            // Cancellation is intentional — no error to surface.
        }
        catch (Exception ex)
        {
            var detail = $"{friendlyMessage} ({ex.GetType().Name}: {ex.Message})";
            SessionError?.Invoke(this, detail);
            Dispatch(() => CurrentDocument = RenderErrorDocument(friendlyMessage));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Builds a minimal <see cref="FlowDocument"/> error notice for the content subpane.
    /// </summary>
    private static FlowDocument RenderErrorDocument(string message)
    {
        var doc = new FlowDocument();
        var para = new Paragraph(new Run($"⚠ {message}"))
        {
            Foreground = System.Windows.Media.Brushes.OrangeRed,
            FontStyle  = System.Windows.FontStyles.Italic,
            Margin     = new Thickness(8),
        };
        doc.Blocks.Add(para);
        return doc;
    }

    private static void Dispatch(Action action)
    {
        if (Application.Current?.Dispatcher.CheckAccess() == true)
            action();
        else
            Application.Current?.Dispatcher.Invoke(action);
    }
}
