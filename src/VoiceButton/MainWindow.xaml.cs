using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.IO;
using System.Runtime;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WpfAutomationProperties = System.Windows.Automation.AutomationProperties;
using VoiceButton.Models;
using VoiceButton.Services;

namespace VoiceButton;

public partial class MainWindow : Window
{
    private const string StartupRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupAppName = "Voice Button";
    private const string SpeakLatestHotkeyId = "SpeakLatest";
    private const string ClipboardHotkeyId = "Clipboard";
    private const string CodexMicHotkeyId = "CodexMic";
    private const string SendVoiceHotkeyId = "SendVoice";
    private const string ToggleLiveNarrationHotkeyId = "ToggleLiveNarration";
    private const int MaxLiveNarrationHistoryEntries = 20;
    private const int MaxLiveNarrationQueueEntries = 50;
    private const long MemoryWarningBytes = 1L * 1024 * 1024 * 1024;
    private const long MemoryEmergencyBytes = 1536L * 1024 * 1024;
    private static readonly TimeSpan SpeechStreamStartTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MaxDictationDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LiveNarrationDuplicateWindow = TimeSpan.FromMinutes(2);
    private const int MaxRecentLiveNarrationParagraphs = 512;
    private const string LiveNarrationInstructions =
        "Произнеси только переданный текст полностью, от первого до последнего слова, спокойно и естественно, сохраняя язык текста. " +
        "Не добавляй вступления, названия говорящего, фразы вроде «ChatGPT говорит», комментарии или заключения.";

    private readonly VoiceButtonSettings _settings = new();
    private readonly AppSettingsStore _appSettingsStore = new();
    private readonly AppSettings _appSettings;
    private readonly ClipboardService _clipboardService = new();
    private readonly CodexWindowFinder _codexWindowFinder;
    private readonly NoksIntegrationService _noksIntegrationService;
    private readonly CodexCopyService _codexCopyService;
    private readonly CodexMicrophoneService _codexMicrophoneService;
    private readonly CodexLiveNarrationMonitor _liveNarrationMonitor;
    private readonly OpenAiSpeechClient _speechClient;
    private readonly OpenAiTranscriptionClient _transcriptionClient;
    private readonly DictationRecorderService _dictationRecorderService = new();
    private readonly DictationTextInsertionService _dictationTextInsertionService;
    private readonly OpenAiCredentialStore _credentialStore = new();
    private readonly AudioPlaybackService _audioPlaybackService;
    private readonly GlobalHotkeyService _hotkeyService = new();
    private readonly DiagnosticsLogService _diagnosticsLog = new();
    private readonly SpeechAudioCache _speechAudioCache = new();
    private readonly DispatcherTimer _memoryGuardTimer;
    private readonly Queue<LiveNarrationQueueItem> _liveNarrationQueue = [];
    private readonly HashSet<string> _handledLiveNarrationParagraphs = new(StringComparer.Ordinal);
    private readonly Queue<string> _handledLiveNarrationKeys = [];
    private readonly Dictionary<LiveNarrationParagraphSignature, DateTime> _recentLiveNarrationParagraphs = [];
    private readonly List<LiveNarrationQueueItem> _liveNarrationHistory = [];

    private CancellationTokenSource? _currentRun;
    private CancellationTokenSource? _latestCaptureRun;
    private bool _playbackStopped;
    private bool _currentRunIsSpeech;
    private bool _currentRunIsLiveNarration;
    private bool _isReplacingLatest;
    private TrayIconService? _trayIconService;
    private DateTime _lastQuotaNotificationUtc;
    private FloatingButtonWindow? _floatingButtonWindow;
    private bool _exitRequested;
    private bool _isInitializing = true;
    private bool _isRefreshingVoiceOptions;
    private bool _isRefreshingTranscriptionLanguageOptions;
    private bool _isDictationProcessing;
    private DictationTarget? _dictationTarget;
    private CancellationTokenSource? _dictationRun;
    private string _currentPage = "General";
    private string? _capturingHotkeyId;
    private LiveNarrationSnapshot _liveNarrationSnapshot = LiveNarrationSnapshot.Empty;
    private string? _handledLiveNarrationSessionId;
    private bool _liveNarrationActive;
    private bool _liveNarrationPumpRunning;
    private string? _liveNarrationHistorySessionId;
    private int _liveNarrationHistoryPosition = -1;
    private int _completedAnswerOffsetFromLatest;
    private int _completedAnswerCount;
    private bool _isNavigatingSpeech;
    private bool _memoryWarningRaised;
    private bool _memoryEmergencyRaised;

    public MainWindow()
    {
        InitializeComponent();

        _appSettings = _appSettingsStore.Load();
        if (string.IsNullOrWhiteSpace(_appSettings.NoksConversationName)
            || string.Equals(_appSettings.NoksConversationName.Trim(), "Noks", StringComparison.OrdinalIgnoreCase))
        {
            _appSettings.NoksConversationName = "Nox";
            _appSettingsStore.Save(_appSettings);
        }

        if (!AppStorage.IsPortable)
        {
            EnvFile.LoadNearest();
        }

        InitializeApiKeyStorage();

        _codexWindowFinder = new CodexWindowFinder(_appSettings);
        _noksIntegrationService = new NoksIntegrationService(
            _codexWindowFinder,
            _clipboardService,
            _appSettings,
            _diagnosticsLog);
        _codexCopyService = new CodexCopyService(
            _codexWindowFinder,
            _clipboardService,
            _appSettings,
            _noksIntegrationService);
        _codexMicrophoneService = new CodexMicrophoneService(_codexWindowFinder, _appSettings, _diagnosticsLog);
        _liveNarrationMonitor = new CodexLiveNarrationMonitor(_codexWindowFinder, _diagnosticsLog);
        _liveNarrationMonitor.SnapshotChanged += LiveNarrationMonitor_SnapshotChanged;
        _speechClient = new OpenAiSpeechClient(new HttpClient());
        _transcriptionClient = new OpenAiTranscriptionClient(new HttpClient());
        _dictationTextInsertionService = new DictationTextInsertionService(_clipboardService);
        _audioPlaybackService = new AudioPlaybackService(Dispatcher);
        _audioPlaybackService.PlaybackChanged += AudioPlaybackService_PlaybackChanged;
        _memoryGuardTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, MemoryGuardTimer_Tick, Dispatcher);
        _memoryGuardTimer.Start();

        _appSettings.InterfaceLanguage = NormalizeInterfaceLanguage(_appSettings.InterfaceLanguage);
        _appSettings.SpeechModel = NormalizeSpeechModel(_appSettings.SpeechModel);
        _appSettings.TranscriptionModel = NormalizeTranscriptionModel(_appSettings.TranscriptionModel);
        _appSettings.TranscriptionLanguage = NormalizeTranscriptionLanguage(_appSettings.TranscriptionLanguage);
        _settings.Model = _appSettings.SpeechModel;
        _settings.Voice = string.IsNullOrWhiteSpace(_appSettings.Voice) ? _settings.Voice : _appSettings.Voice;
        _settings.Speed = NormalizeSpeechSpeed(_appSettings.SpeechSpeed);

        ModelComboBox.ItemsSource = SpeechModelOption.All;
        ModelComboBox.DisplayMemberPath = nameof(SpeechModelOption.Label);
        ModelComboBox.SelectedValuePath = nameof(SpeechModelOption.Id);
        ModelComboBox.SelectedValue = _settings.Model;

        VoiceComboBox.DisplayMemberPath = nameof(VoiceOption.Label);
        VoiceComboBox.SelectedValuePath = nameof(VoiceOption.Id);
        RefreshVoiceOptionsForModel();

        InterfaceLanguageComboBox.ItemsSource = InterfaceLanguageOption.All;
        InterfaceLanguageComboBox.DisplayMemberPath = nameof(InterfaceLanguageOption.Label);
        InterfaceLanguageComboBox.SelectedValuePath = nameof(InterfaceLanguageOption.Id);
        InterfaceLanguageComboBox.SelectedValue = _appSettings.InterfaceLanguage;

        TranscriptionModelComboBox.ItemsSource = TranscriptionModelOption.All;
        TranscriptionModelComboBox.DisplayMemberPath = nameof(TranscriptionModelOption.Label);
        TranscriptionModelComboBox.SelectedValuePath = nameof(TranscriptionModelOption.Id);
        TranscriptionModelComboBox.SelectedValue = _appSettings.TranscriptionModel;
        TranscriptionLanguageComboBox.DisplayMemberPath = nameof(LocalizedOption.Label);
        TranscriptionLanguageComboBox.SelectedValuePath = nameof(LocalizedOption.Id);

        SpeedSlider.Value = _settings.Speed;
        SpeedValueText.Text = FormatSpeechSpeed(_settings.Speed);

        FloatingButtonToggle.IsChecked = _appSettings.ShowFloatingButton;
        MinimizeToTrayToggle.IsChecked = _appSettings.MinimizeToTray;
        RememberFloatingButtonPositionToggle.IsChecked = _appSettings.RememberFloatingButtonPosition;
        HidePathsToggle.IsChecked = _appSettings.HideFilePathsInSpeech;
        HideCodeBlocksToggle.IsChecked = _appSettings.HideCodeBlocksInSpeech;
        HideInlineCodeToggle.IsChecked = _appSettings.HideInlineCodeInSpeech;
        ShortenLinksToggle.IsChecked = _appSettings.ShortenLinksInSpeech;
        HideSecretsToggle.IsChecked = _appSettings.HideSecretsInSpeech;
        ShortenHashesToggle.IsChecked = _appSettings.ShortenHashesInSpeech;
        CollapseStackTracesToggle.IsChecked = _appSettings.CollapseStackTracesInSpeech;
        RemoveMarkdownNoiseToggle.IsChecked = _appSettings.RemoveMarkdownNoiseInSpeech;
        CollapseTablesToggle.IsChecked = _appSettings.CollapseTablesInSpeech;
        CollapseStructuredDataToggle.IsChecked = _appSettings.CollapseStructuredDataInSpeech;
        ShortenShellCommandsToggle.IsChecked = _appSettings.ShortenShellCommandsInSpeech;
        HideLongNumbersToggle.IsChecked = _appSettings.HideLongNumbersInSpeech;
        CodexWindowKeywordsBox.Text = NormalizeCodexWindowKeywords(_appSettings.CodexWindowKeywords);
        HoverCopyButtonToggle.IsChecked = _appSettings.HoverToRevealCopyButton;
        RestoreClipboardToggle.IsChecked = _appSettings.RestoreClipboardAfterCopy;
        ClipboardFallbackToggle.IsChecked = _appSettings.FallbackToClipboardWhenCopyMissing;
        RetryMicrophoneToggle.IsChecked = _appSettings.RetryMicrophoneIfInactive;
        NoksIntegrationToggle.IsChecked = _appSettings.EnableNoksIntegration;
        LiveNarrationToggle.IsChecked = _appSettings.EnableCodexLiveNarration;
        InsertDictationToggle.IsChecked = _appSettings.InsertDictationAutomatically;
        RestoreDictationClipboardToggle.IsChecked = _appSettings.RestoreClipboardAfterDictation;
        _appSettings.StartWithWindows = IsStartWithWindowsEnabled();
        StartWithWindowsToggle.IsChecked = _appSettings.StartWithWindows;
        _isInitializing = false;

        ApplyInterfaceLanguage();
        ShowSettingsPage("General");
        RefreshApiKeyStatus();
        SetReady();
    }

    private void InitializeApiKeyStorage()
    {
        var storedKey = _credentialStore.Read();
        if (!string.IsNullOrWhiteSpace(storedKey)
            && !storedKey.Contains("PASTE_YOUR_OPENAI_API_KEY_HERE", StringComparison.OrdinalIgnoreCase))
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", storedKey.Trim());
            EnvFile.DeletePortableFiles();
            return;
        }

        var environmentKey = OpenAiSpeechClient.GetApiKey();
        if (environmentKey is null)
        {
            return;
        }

        _credentialStore.Save(environmentKey);
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", environmentKey);
        EnvFile.DeletePortableFiles();
    }
    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _trayIconService = new TrayIconService(
            ShowFromTray,
            _appSettings.FloatingButtonAlwaysOnTop,
            SetFloatingButtonAlwaysOnTop,
            () => _ = SpeakLatestAnswerAsync("tray-menu"),
            StopCurrentRun,
            ExitApplication);

        ShowFloatingButton();

        if (_appSettings.EnableCodexLiveNarration)
        {
            _liveNarrationMonitor.Start();
        }

        _hotkeyService.Pressed += (_, actionId) => RunHotkeyAction(actionId);
        RegisterConfiguredHotkeys();

        // STARTUPINFO can mark a process hidden even though WPF has shown its window.
        // Restore through Win32 after initialization so shortcuts and external activation stay visible.
        _ = Dispatcher.BeginInvoke(
            ShowFromTray,
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void SettingsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ModelComboBox.IsDropDownOpen
            || VoiceComboBox.IsDropDownOpen
            || InterfaceLanguageComboBox.IsDropDownOpen
            || TranscriptionModelComboBox.IsDropDownOpen
            || TranscriptionLanguageComboBox.IsDropDownOpen)
        {
            return;
        }

        if (sender is not ScrollViewer scrollViewer)
        {
            return;
        }

        var nextOffset = scrollViewer.VerticalOffset - (e.Delta * 0.24);
        scrollViewer.ScrollToVerticalOffset(Math.Clamp(nextOffset, 0, scrollViewer.ScrollableHeight));
        e.Handled = true;
    }

    private void ComboBoxPopup_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer)
        {
            return;
        }

        var nextOffset = scrollViewer.VerticalOffset - (e.Delta * 0.08);
        scrollViewer.ScrollToVerticalOffset(Math.Clamp(nextOffset, 0, scrollViewer.ScrollableHeight));

        e.Handled = true;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exitRequested)
        {
            DisposeApplicationShell();
            return;
        }

        e.Cancel = true;
        Hide();
    }

    private void MemoryGuardTimer_Tick(object? sender, EventArgs e)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            var privateBytes = process.PrivateMemorySize64;

            if (privateBytes >= MemoryEmergencyBytes && !_memoryEmergencyRaised)
            {
                _memoryEmergencyRaised = true;
                _diagnosticsLog.Info("Memory guard", $"state=emergency, privateBytes={privateBytes}");
                CancelCurrentRun();
                _speechAudioCache.Prune();
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                SetStatus("Озвучка остановлена", "Voice Button освободил память после превышения 1,5 ГБ.", "#F25F5C", busy: false);
                return;
            }

            if (privateBytes >= MemoryWarningBytes && !_memoryWarningRaised)
            {
                _memoryWarningRaised = true;
                _diagnosticsLog.Info("Memory guard", $"state=warning, privateBytes={privateBytes}");
            }

            if (privateBytes < 768L * 1024 * 1024)
            {
                _memoryWarningRaised = false;
            }

            if (privateBytes < MemoryWarningBytes)
            {
                _memoryEmergencyRaised = false;
            }
        }
        catch (Exception ex)
        {
            _diagnosticsLog.Error("Memory guard", ex);
        }
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void SpeakButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SpeakLatestAnswerAsync("settings-footer");
    }

    private void ClipboardButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SpeakClipboardFromFloatingAsync();
    }

    private void PreviewVoiceButton_Click(object sender, RoutedEventArgs e)
    {
        _ = PreviewVoiceAsync();
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        StopCurrentRun();
    }

    private void TaskbarMinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MinimizeToTrayButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_appSettings.MinimizeToTray)
        {
            Hide();
            return;
        }

        ExitApplication();
    }

    private async void CheckApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshApiKeyStatus();
        if (!OpenAiSpeechClient.HasUsableApiKey())
        {
            SetStatus(Tr("KeyMissing"), Tr("KeyMissingDetail"), "#F9C74F", busy: false);
            return;
        }

        try
        {
            SetStatus(Tr("CheckingKey"), Tr("CheckingKeyDetail"), "#37D0F4", busy: true);
            var result = await _speechClient.ValidateApiKeyAsync(CancellationToken.None);
            _diagnosticsLog.Info("OpenAI key check", result.Detail);
            if (result.IsValid)
            {
                SetStatus(Tr("KeyConnected"), result.Detail, "#41D6A1", busy: false);
                return;
            }

            SetStatus(Tr("KeyInvalid"), result.Detail, "#F25F5C", busy: false);
        }
        catch (Exception ex)
        {
            _diagnosticsLog.Error("OpenAI key check", ex);
            SetStatus(Tr("Error"), ex.Message, "#F25F5C", busy: false);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SaveApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var apiKey = OpenAiApiKeyBox.Password.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            SetStatus(Tr("KeyMissing"), Tr("PasteKeyFirst"), "#F9C74F", busy: false);
            return;
        }

        try
        {
            _credentialStore.Save(apiKey);
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", apiKey);
            EnvFile.DeletePortableFiles();
            OpenAiApiKeyBox.Password = string.Empty;
            RefreshApiKeyStatus();
            SetStatus(Tr("KeySaved"), Tr("KeySavedDetail"), "#41D6A1", busy: false);
        }
        catch (Exception ex)
        {
            SetStatus(Tr("Error"), ex.Message, "#F25F5C", busy: false);
        }
    }
    private void SidebarButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string page })
        {
            ShowSettingsPage(page);
        }
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (_capturingHotkeyId is null)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            _capturingHotkeyId = null;
            UpdateHotkeyButtons();
            SetStatus("Запись отменена", "Сочетание не изменено.", "#F9C74F", busy: false);
            return;
        }

        if (key is Key.Delete or Key.Back)
        {
            ClearHotkey(_capturingHotkeyId);
            _capturingHotkeyId = null;
            UpdateHotkeyButtons();
            RegisterConfiguredHotkeys();
            return;
        }

        var gesture = HotkeyGesture.FromKeyEvent(e);
        if (gesture is null)
        {
            SetStatus("Нужен хоткей", "Зажмите Ctrl, Alt, Shift или Win вместе с обычной клавишей.", "#F9C74F", busy: false);
            return;
        }

        if (IsDuplicateHotkey(_capturingHotkeyId, gesture.StorageValue))
        {
            SetStatus("Хоткей занят", "Это сочетание уже назначено другому действию Voice Button.", "#F9C74F", busy: false);
            return;
        }

        SetHotkeyValue(_capturingHotkeyId, gesture.StorageValue);
        _appSettingsStore.Save(_appSettings);
        _capturingHotkeyId = null;
        UpdateHotkeyButtons();
        RegisterConfiguredHotkeys();
        SetStatus("Хоткей сохранен", gesture.DisplayText, "#41D6A1", busy: false);
    }

    private void HotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string hotkeyId })
        {
            return;
        }

        _capturingHotkeyId = hotkeyId;
        UpdateHotkeyButtons();
        GetHotkeyButton(hotkeyId).Content = Tr("PressHotkeyButton");
        GetHotkeyButton(hotkeyId).Focus();
        SetStatus("Запись хоткея", "Нажмите новое сочетание. Esc отменяет, Delete очищает.", "#37D0F4", busy: false);
    }

    private void ClearHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string hotkeyId })
        {
            return;
        }

        ClearHotkey(hotkeyId);
        _appSettingsStore.Save(_appSettings);
        UpdateHotkeyButtons();
        RegisterConfiguredHotkeys();
        SetStatus("Хоткей обновлен", GetHotkeyDisplay(GetHotkeyValue(hotkeyId)), "#41D6A1", busy: false);
    }

    private void ClearHotkey(string hotkeyId)
    {
        SetHotkeyValue(hotkeyId, hotkeyId == SpeakLatestHotkeyId ? "Ctrl+Alt+V" : string.Empty);
    }

    private void RunHotkeyAction(string actionId)
    {
        switch (actionId)
        {
            case SpeakLatestHotkeyId:
                _ = SpeakLatestAnswerAsync("hotkey");
                break;
            case ClipboardHotkeyId:
                _ = SpeakClipboardFromFloatingAsync();
                break;
            case CodexMicHotkeyId:
                _ = StartVoiceInputOrWhileStoppedAsync();
                break;
            case SendVoiceHotkeyId:
                _ = SendVoiceInputAsync();
                break;
            case ToggleLiveNarrationHotkeyId:
                ToggleLiveNarration("hotkey");
                break;
        }
    }

    private void RegisterConfiguredHotkeys()
    {
        if (!IsLoaded)
        {
            return;
        }

        var registrations = BuildHotkeyRegistrations();
        var duplicate = registrations
            .GroupBy(registration => registration.Gesture.StorageValue, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            SetStatus("Хоткей занят", "Одно сочетание назначено двум действиям. Измените одно из них.", "#F9C74F", busy: false);
            return;
        }

        if (!_hotkeyService.Register(this, registrations, out var failedHotkeyLabel))
        {
            SetStatus("Хоткей занят", $"{failedHotkeyLabel} уже используется другим приложением.", "#F9C74F", busy: false);
        }
    }

    private List<GlobalHotkeyRegistration> BuildHotkeyRegistrations()
    {
        var registrations = new List<GlobalHotkeyRegistration>();
        AddHotkeyRegistration(registrations, SpeakLatestHotkeyId, SpeakHotkeyLabelText.Text, _appSettings.SpeakLatestHotkey);
        AddHotkeyRegistration(registrations, ClipboardHotkeyId, ClipboardHotkeyLabelText.Text, _appSettings.SpeakClipboardHotkey);
        AddHotkeyRegistration(registrations, CodexMicHotkeyId, CodexMicHotkeyLabelText.Text, _appSettings.CodexMicHotkey);
        AddHotkeyRegistration(registrations, SendVoiceHotkeyId, SendVoiceHotkeyLabelText.Text, _appSettings.SendVoiceInputHotkey);
        AddHotkeyRegistration(registrations, ToggleLiveNarrationHotkeyId, ToggleLiveHotkeyLabelText.Text, _appSettings.ToggleLiveNarrationHotkey);
        return registrations;
    }

    private static void AddHotkeyRegistration(List<GlobalHotkeyRegistration> registrations, string id, string label, string value)
    {
        if (HotkeyGesture.TryParse(value, out var gesture))
        {
            registrations.Add(new GlobalHotkeyRegistration(id, label, gesture));
        }
    }

    private void UpdateHotkeyButtons()
    {
        SpeakLatestHotkeyButton.Content = _capturingHotkeyId == SpeakLatestHotkeyId ? Tr("PressHotkeyButton") : GetHotkeyDisplay(_appSettings.SpeakLatestHotkey);
        ClipboardHotkeyButton.Content = _capturingHotkeyId == ClipboardHotkeyId ? Tr("PressHotkeyButton") : GetHotkeyDisplay(_appSettings.SpeakClipboardHotkey);
        CodexMicHotkeyButton.Content = _capturingHotkeyId == CodexMicHotkeyId ? Tr("PressHotkeyButton") : GetHotkeyDisplay(_appSettings.CodexMicHotkey);
        SendVoiceHotkeyButton.Content = _capturingHotkeyId == SendVoiceHotkeyId ? Tr("PressHotkeyButton") : GetHotkeyDisplay(_appSettings.SendVoiceInputHotkey);
        ToggleLiveHotkeyButton.Content = _capturingHotkeyId == ToggleLiveNarrationHotkeyId ? Tr("PressHotkeyButton") : GetHotkeyDisplay(_appSettings.ToggleLiveNarrationHotkey);
    }

    private bool IsDuplicateHotkey(string currentHotkeyId, string value)
    {
        return HotkeyGesture.TryParse(value, out var gesture)
            && new[]
            {
                (Id: SpeakLatestHotkeyId, Value: _appSettings.SpeakLatestHotkey),
                (Id: ClipboardHotkeyId, Value: _appSettings.SpeakClipboardHotkey),
                (Id: CodexMicHotkeyId, Value: _appSettings.CodexMicHotkey),
                (Id: SendVoiceHotkeyId, Value: _appSettings.SendVoiceInputHotkey),
                (Id: ToggleLiveNarrationHotkeyId, Value: _appSettings.ToggleLiveNarrationHotkey)
            }.Any(item => item.Id != currentHotkeyId
                && HotkeyGesture.TryParse(item.Value, out var existing)
                && string.Equals(existing.StorageValue, gesture.StorageValue, StringComparison.OrdinalIgnoreCase));
    }

    private string GetHotkeyDisplay(string value)
    {
        return HotkeyGesture.TryParse(value, out var gesture) ? gesture.DisplayText : Tr("UnassignedHotkey");
    }

    private System.Windows.Controls.Button GetHotkeyButton(string hotkeyId)
    {
        return hotkeyId switch
        {
            ClipboardHotkeyId => ClipboardHotkeyButton,
            CodexMicHotkeyId => CodexMicHotkeyButton,
            SendVoiceHotkeyId => SendVoiceHotkeyButton,
            ToggleLiveNarrationHotkeyId => ToggleLiveHotkeyButton,
            _ => SpeakLatestHotkeyButton
        };
    }

    private string GetHotkeyValue(string hotkeyId)
    {
        return hotkeyId switch
        {
            ClipboardHotkeyId => _appSettings.SpeakClipboardHotkey,
            CodexMicHotkeyId => _appSettings.CodexMicHotkey,
            SendVoiceHotkeyId => _appSettings.SendVoiceInputHotkey,
            ToggleLiveNarrationHotkeyId => _appSettings.ToggleLiveNarrationHotkey,
            _ => _appSettings.SpeakLatestHotkey
        };
    }

    private void SetHotkeyValue(string hotkeyId, string value)
    {
        switch (hotkeyId)
        {
            case ClipboardHotkeyId:
                _appSettings.SpeakClipboardHotkey = value;
                break;
            case CodexMicHotkeyId:
                _appSettings.CodexMicHotkey = value;
                break;
            case SendVoiceHotkeyId:
                _appSettings.SendVoiceInputHotkey = value;
                break;
            case ToggleLiveNarrationHotkeyId:
                _appSettings.ToggleLiveNarrationHotkey = value;
                break;
            default:
                _appSettings.SpeakLatestHotkey = value;
                break;
        }
    }

    private async Task SendVoiceInputAsync()
    {
        try
        {
            var window = _codexWindowFinder.FindForegroundWindow();
            if (window is null)
            {
                throw new InvalidOperationException(Tr("SendVoiceRequiresActiveAppDetail"));
            }

            for (var attempt = 0; attempt < 50 && IsSendVoiceHotkeyDown(); attempt++)
            {
                await Task.Delay(20);
            }

            if (IsSendVoiceHotkeyDown()
                || NativeMethods.GetForegroundWindow() != window.Handle)
            {
                throw new InvalidOperationException(Tr("SendVoiceActiveAppChangedDetail"));
            }

            if (!NativeMethods.SendEnterKey())
            {
                throw new InvalidOperationException(Tr("SendVoiceFailedDetail"));
            }

            SetStatus(Tr("VoiceInputSent"), string.Format(Tr("VoiceInputSentDetail"), window.AppName), "#41D6A1", busy: false);
        }
        catch (Exception ex)
        {
            SetStatus(Tr("Error"), ex.Message, "#F25F5C", busy: false);
        }
    }

    private bool IsSendVoiceHotkeyDown()
    {
        if (NativeMethods.AreHotkeyModifiersDown())
        {
            return true;
        }

        return HotkeyGesture.TryParse(_appSettings.SendVoiceInputHotkey, out var gesture)
            && NativeMethods.IsVirtualKeyDown(KeyInterop.VirtualKeyFromKey(gesture.Key));
    }
    private void FloatingButtonToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _appSettings.ShowFloatingButton = FloatingButtonToggle.IsChecked == true;
        _appSettingsStore.Save(_appSettings);

        if (_appSettings.ShowFloatingButton)
        {
            ShowFloatingButton();
            SetStatus("Плавающая кнопка", "Плавающая кнопка включена.", "#41D6A1", busy: false);
            return;
        }

        _floatingButtonWindow?.Close();
        _floatingButtonWindow = null;
        SetStatus("Плавающая кнопка", "Плавающая кнопка скрыта.", "#F9C74F", busy: false);
    }

    private void SetFloatingButtonAlwaysOnTop(bool enabled)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetFloatingButtonAlwaysOnTop(enabled));
            return;
        }

        _appSettings.FloatingButtonAlwaysOnTop = enabled;
        _appSettingsStore.Save(_appSettings);
        _floatingButtonWindow?.SetAlwaysOnTop(enabled);
        SetStatus(
            "Плавающая кнопка",
            enabled
                ? "Плеер будет поверх окон, кроме Проводника и системной панели трея."
                : "Плеер остается над Codex и ChatGPT, а остальные окна могут быть выше.",
            enabled ? "#37D0F4" : "#41D6A1",
            busy: false);
    }

    private void MinimizeToTrayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _appSettings.MinimizeToTray = MinimizeToTrayToggle.IsChecked == true;
        _appSettingsStore.Save(_appSettings);
        SetStatus("Общие настройки", _appSettings.MinimizeToTray ? "Крестик будет прятать окно в трей." : "Крестик будет закрывать приложение.", "#41D6A1", busy: false);
    }

    private void RememberFloatingButtonPositionToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _appSettings.RememberFloatingButtonPosition = RememberFloatingButtonPositionToggle.IsChecked == true;
        if (!_appSettings.RememberFloatingButtonPosition)
        {
            _appSettings.FloatingButtonLeft = null;
            _appSettings.FloatingButtonTop = null;
            RestartFloatingButtonIfVisible();
        }

        _appSettingsStore.Save(_appSettings);
        SetStatus("Позиция кнопки", _appSettings.RememberFloatingButtonPosition ? "Позиция плавающей кнопки будет сохраняться." : "Кнопка будет возвращаться в правый нижний угол.", "#41D6A1", busy: false);
    }

    private void StartWithWindowsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var enabled = StartWithWindowsToggle.IsChecked == true;
        try
        {
            SetStartWithWindows(enabled);
            _appSettings.StartWithWindows = enabled;
            _appSettingsStore.Save(_appSettings);
            SetStatus("Автозапуск", enabled ? "Voice Button добавлен в автозапуск Windows." : "Voice Button убран из автозапуска Windows.", "#41D6A1", busy: false);
        }
        catch (Exception ex)
        {
            _isInitializing = true;
            StartWithWindowsToggle.IsChecked = _appSettings.StartWithWindows;
            _isInitializing = false;
            SetStatus("Ошибка", ex.Message, "#F25F5C", busy: false);
        }
    }

    private void ResetFloatingButtonPosition_Click(object sender, RoutedEventArgs e)
    {
        _appSettings.FloatingButtonLeft = null;
        _appSettings.FloatingButtonTop = null;
        _appSettingsStore.Save(_appSettings);

        RestartFloatingButtonIfVisible();

        SetStatus("Позиция сброшена", "Плавающая кнопка вернется в правый нижний угол.", "#41D6A1", busy: false);
    }

    private void ShowSettingsPage(string page)
    {
        _currentPage = page;
        GeneralPage.Visibility = page == "General" ? Visibility.Visible : Visibility.Collapsed;
        SpeechPage.Visibility = page == "Speech" ? Visibility.Visible : Visibility.Collapsed;
        DictationPage.Visibility = page == "Dictation" ? Visibility.Visible : Visibility.Collapsed;
        HotkeysPage.Visibility = page == "Hotkeys" ? Visibility.Visible : Visibility.Collapsed;
        IntegrationPage.Visibility = page == "Integration" ? Visibility.Visible : Visibility.Collapsed;

        SetNavigationState(GeneralNavButton, GeneralNavIcon, page == "General");
        SetNavigationState(SpeechNavButton, SpeechNavIcon, page == "Speech");
        SetNavigationState(DictationNavButton, DictationNavIcon, page == "Dictation");
        SetNavigationState(HotkeysNavButton, HotkeysNavIcon, page == "Hotkeys");
        SetNavigationState(IntegrationNavButton, IntegrationNavIcon, page == "Integration");

        UpdateHeaderTitle();
    }

    private void SetNavigationState(System.Windows.Controls.Button button, TextBlock icon, bool selected)
    {
        button.Style = (Style)FindResource(selected ? "SelectedSidebarButton" : "SidebarButton");
        icon.Foreground = BrushFromHex(selected ? "#24A3FF" : "#9EB4D0");
    }

    private void RefreshVoiceOptionsForModel()
    {
        var options = IsLegacySpeechModel(_settings.Model) ? VoiceOption.Legacy : VoiceOption.All;
        if (!options.Any(option => string.Equals(option.Id, _settings.Voice, StringComparison.Ordinal)))
        {
            _settings.Voice = options[0].Id;
            _appSettings.Voice = _settings.Voice;
        }

        _isRefreshingVoiceOptions = true;
        VoiceComboBox.ItemsSource = options;
        VoiceComboBox.SelectedValue = _settings.Voice;
        _isRefreshingVoiceOptions = false;
    }

    private static bool IsLegacySpeechModel(string model)
    {
        return string.Equals(model, "tts-1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(model, "tts-1-hd", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSpeechModel(string? model)
    {
        return SpeechModelOption.All.Any(option => string.Equals(option.Id, model, StringComparison.Ordinal))
            ? model!
            : "gpt-4o-mini-tts";
    }

    private static string NormalizeInterfaceLanguage(string? language)
    {
        return InterfaceLanguageOption.All.Any(option => string.Equals(option.Id, language, StringComparison.Ordinal))
            ? language!
            : InterfaceLanguageOption.DetectWindowsLanguage();
    }

    private static string NormalizeTranscriptionModel(string? model)
    {
        return TranscriptionModelOption.All.Any(option => string.Equals(option.Id, model, StringComparison.Ordinal))
            ? model!
            : "gpt-4o-transcribe";
    }

    private static string NormalizeTranscriptionLanguage(string? language)
    {
        return TranscriptionLanguageOption.All.Any(option => string.Equals(option.Id, language, StringComparison.Ordinal))
            ? language!
            : "auto";
    }

    private void RefreshTranscriptionLanguageOptions()
    {
        _isRefreshingTranscriptionLanguageOptions = true;
        TranscriptionLanguageComboBox.ItemsSource = TranscriptionLanguageOption.All
            .Select(option => new LocalizedOption(option.Id, Tr(option.TranslationKey)))
            .ToArray();
        TranscriptionLanguageComboBox.SelectedValue = _appSettings.TranscriptionLanguage;
        _isRefreshingTranscriptionLanguageOptions = false;
    }

    private static double NormalizeSpeechSpeed(double speed)
    {
        return Math.Clamp(Math.Round(speed, 2), 0.25, 4.0);
    }

    private static string FormatSpeechSpeed(double speed)
    {
        return $"{NormalizeSpeechSpeed(speed):0.00}x";
    }
    private void InterfaceLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (InterfaceLanguageComboBox.SelectedValue is not string language)
        {
            return;
        }

        _appSettings.InterfaceLanguage = NormalizeInterfaceLanguage(language);
        ApplyInterfaceLanguage();

        if (_isInitializing)
        {
            return;
        }

        _appSettingsStore.Save(_appSettings);
        SetStatus(Tr("InterfaceLanguage"), Tr("InterfaceLanguageDetail"), "#41D6A1", busy: false);
    }

    private void TranscriptionModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TranscriptionModelComboBox.SelectedValue is not string model)
        {
            return;
        }

        _appSettings.TranscriptionModel = NormalizeTranscriptionModel(model);
        if (!_isInitializing)
        {
            _appSettingsStore.Save(_appSettings);
            SetStatus(Tr("TranscriptionModelLabel"), _appSettings.TranscriptionModel, "#41D6A1", busy: false);
        }
    }

    private void TranscriptionLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshingTranscriptionLanguageOptions
            || TranscriptionLanguageComboBox.SelectedValue is not string language)
        {
            return;
        }

        _appSettings.TranscriptionLanguage = NormalizeTranscriptionLanguage(language);
        if (!_isInitializing)
        {
            _appSettingsStore.Save(_appSettings);
            SetStatus(Tr("TranscriptionLanguageLabel"), Tr("DictationSettingsSaved"), "#41D6A1", busy: false);
        }
    }

    private void DictationToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _appSettings.InsertDictationAutomatically = InsertDictationToggle.IsChecked == true;
        _appSettings.RestoreClipboardAfterDictation = RestoreDictationClipboardToggle.IsChecked == true;
        _appSettingsStore.Save(_appSettings);
        SetStatus(Tr("DictationPageTitle"), Tr("DictationSettingsSaved"), "#41D6A1", busy: false);
    }

    private void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_appSettings is null || SpeedValueText is null)
        {
            return;
        }

        var speed = NormalizeSpeechSpeed(e.NewValue);
        _settings.Speed = speed;
        SpeedValueText.Text = FormatSpeechSpeed(speed);

        if (_isInitializing)
        {
            return;
        }

        _appSettings.SpeechSpeed = speed;
        _appSettingsStore.Save(_appSettings);
    }
    private void ModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelComboBox.SelectedValue is not string model)
        {
            return;
        }

        _settings.Model = NormalizeSpeechModel(model);
        _appSettings.SpeechModel = _settings.Model;
        RefreshVoiceOptionsForModel();

        if (_isInitializing)
        {
            return;
        }

        _appSettingsStore.Save(_appSettings);
        SetStatus(Tr("VoiceModel"), _settings.Model, "#41D6A1", busy: false);
    }

    private void VoiceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshingVoiceOptions || VoiceComboBox.SelectedValue is not string voice)
        {
            return;
        }

        _settings.Voice = voice;
        _appSettings.Voice = voice;

        if (!_isInitializing)
        {
            _appSettingsStore.Save(_appSettings);
        }
    }

    private void TextPreparationToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _appSettings.HideFilePathsInSpeech = HidePathsToggle.IsChecked == true;
        _appSettings.HideCodeBlocksInSpeech = HideCodeBlocksToggle.IsChecked == true;
        _appSettings.HideInlineCodeInSpeech = HideInlineCodeToggle.IsChecked == true;
        _appSettings.ShortenLinksInSpeech = ShortenLinksToggle.IsChecked == true;
        _appSettings.HideSecretsInSpeech = HideSecretsToggle.IsChecked == true;
        _appSettings.ShortenHashesInSpeech = ShortenHashesToggle.IsChecked == true;
        _appSettings.CollapseStackTracesInSpeech = CollapseStackTracesToggle.IsChecked == true;
        _appSettings.RemoveMarkdownNoiseInSpeech = RemoveMarkdownNoiseToggle.IsChecked == true;
        _appSettings.CollapseTablesInSpeech = CollapseTablesToggle.IsChecked == true;
        _appSettings.CollapseStructuredDataInSpeech = CollapseStructuredDataToggle.IsChecked == true;
        _appSettings.ShortenShellCommandsInSpeech = ShortenShellCommandsToggle.IsChecked == true;
        _appSettings.HideLongNumbersInSpeech = HideLongNumbersToggle.IsChecked == true;
        _appSettingsStore.Save(_appSettings);
        SetStatus(Tr("TextPreparationSectionTitle"), Tr("TextPreparationSavedDetail"), "#41D6A1", busy: false);
    }

    private void IntegrationToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _appSettings.HoverToRevealCopyButton = HoverCopyButtonToggle.IsChecked == true;
        _appSettings.RestoreClipboardAfterCopy = RestoreClipboardToggle.IsChecked == true;
        _appSettings.FallbackToClipboardWhenCopyMissing = ClipboardFallbackToggle.IsChecked == true;
        _appSettings.RetryMicrophoneIfInactive = RetryMicrophoneToggle.IsChecked == true;
        _appSettings.EnableNoksIntegration = NoksIntegrationToggle.IsChecked == true;
        var liveNarrationWasEnabled = _appSettings.EnableCodexLiveNarration;
        _appSettings.EnableCodexLiveNarration = LiveNarrationToggle.IsChecked == true;
        _appSettingsStore.Save(_appSettings);

        if (liveNarrationWasEnabled != _appSettings.EnableCodexLiveNarration)
        {
            ApplyLiveNarrationFeatureState();
        }

        SetStatus(Tr("IntegrationPageTitle"), Tr("IntegrationSavedDetail"), "#41D6A1", busy: false);
    }

    private void ApplyLiveNarrationFeatureState()
    {
        if (_appSettings.EnableCodexLiveNarration)
        {
            _liveNarrationMonitor.Start();
            _floatingButtonWindow?.SetLiveNarrationState(available: true, active: _liveNarrationActive);
            return;
        }

        DisableLiveNarration();
        _liveNarrationMonitor.Stop();
        _floatingButtonWindow?.SetLiveNarrationState(available: false, active: false);
    }

    private void CodexWindowKeywordsBox_LostFocus(object sender, RoutedEventArgs e)
    {
        SaveCodexWindowKeywords(report: false);
    }

    private void CodexWindowKeywordsBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SaveCodexWindowKeywords(report: true);
            Keyboard.ClearFocus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            CodexWindowKeywordsBox.Text = NormalizeCodexWindowKeywords(_appSettings.CodexWindowKeywords);
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void TestCodexWindowButton_Click(object sender, RoutedEventArgs e)
    {
        SaveCodexWindowKeywords(report: false);
        var window = new CodexWindowFinder(_appSettings).FindBestWindow();
        if (window is null)
        {
            _diagnosticsLog.Info("Assistant window diagnostic", "window not found");
            SetStatus(Tr("CodexWindowNotFound"), Tr("CodexWindowNotFoundDetail"), "#F9C74F", busy: false);
            return;
        }

        var windowLabel = string.IsNullOrWhiteSpace(window.Title)
            ? window.ProcessName
            : $"{window.Title} ({window.ProcessName})";
        var detail = $"{window.AppName}: {windowLabel}";
        _diagnosticsLog.Info("Assistant window diagnostic", detail);
        SetStatus(Tr("CodexWindowFound"), detail, "#41D6A1", busy: false);
    }

    private async void TestCopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetStatus(Tr("DiagnosticRunning"), Tr("DiagnosticCopyDetail"), "#37D0F4", busy: true);
            var diagnostics = await _codexCopyService.DiagnoseAsync(CancellationToken.None);
            _diagnosticsLog.Info("Assistant Copy diagnostic", diagnostics.ToLogLine());
            if (!diagnostics.WindowFound)
            {
                SetStatus(Tr("CodexWindowNotFound"), Tr("CodexWindowNotFoundDetail"), "#F9C74F", busy: false);
                return;
            }

            if (!diagnostics.CopyButtonFound)
            {
                SetStatus(Tr("CopyNotFound"), string.Format(Tr("DiagnosticWindowDetail"), diagnostics.WindowLabel), "#F9C74F", busy: false);
                return;
            }

            SetStatus(Tr("CopyFound"), string.Format(Tr("CopyFoundDetail"), diagnostics.CopyButtonCount), "#41D6A1", busy: false);
        }
        catch (Exception ex)
        {
            _diagnosticsLog.Error("Assistant Copy diagnostic", ex);
            SetStatus(Tr("Error"), ex.Message, "#F25F5C", busy: false);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void TestMicrophoneButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetStatus(Tr("DiagnosticRunning"), Tr("DiagnosticMicrophoneDetail"), "#37D0F4", busy: true);
            var diagnostics = await _codexMicrophoneService.DiagnoseAsync(CancellationToken.None);
            _diagnosticsLog.Info("Assistant microphone diagnostic", diagnostics.ToLogLine());
            if (!diagnostics.WindowFound)
            {
                SetStatus(Tr("CodexWindowNotFound"), Tr("CodexWindowNotFoundDetail"), "#F9C74F", busy: false);
                return;
            }

            if (!diagnostics.MicrophoneButtonFound)
            {
                SetStatus(Tr("MicrophoneNotFound"), string.Format(Tr("DiagnosticWindowDetail"), diagnostics.WindowLabel), "#F9C74F", busy: false);
                return;
            }

            SetStatus(Tr("MicrophoneFound"), string.Format(Tr("MicrophoneFoundDetail"), diagnostics.MicrophoneButtonCount), "#41D6A1", busy: false);
        }
        catch (Exception ex)
        {
            _diagnosticsLog.Error("Assistant microphone diagnostic", ex);
            SetStatus(Tr("Error"), ex.Message, "#F25F5C", busy: false);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SaveCodexWindowKeywords(bool report)
    {
        var normalized = NormalizeCodexWindowKeywords(CodexWindowKeywordsBox.Text);
        if (!string.Equals(CodexWindowKeywordsBox.Text, normalized, StringComparison.Ordinal))
        {
            CodexWindowKeywordsBox.Text = normalized;
        }

        if (string.Equals(_appSettings.CodexWindowKeywords, normalized, StringComparison.Ordinal) && !report)
        {
            return;
        }

        _appSettings.CodexWindowKeywords = normalized;
        if (!_isInitializing)
        {
            _appSettingsStore.Save(_appSettings);
        }

        if (report)
        {
            SetStatus(Tr("CodexWindowKeywordsSaved"), normalized, "#41D6A1", busy: false);
        }
    }

    private static string NormalizeCodexWindowKeywords(string? value)
    {
        var keywords = (value ?? string.Empty)
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return keywords.Length == 0 ? "Codex" : string.Join(", ", keywords);
    }

    private void LiveNarrationMonitor_SnapshotChanged(object? sender, LiveNarrationSnapshot snapshot)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                _ = Dispatcher.BeginInvoke(() => ApplyLiveNarrationSnapshot(snapshot));
            }

            return;
        }

        ApplyLiveNarrationSnapshot(snapshot);
    }

    private void ApplyLiveNarrationSnapshot(LiveNarrationSnapshot snapshot)
    {
        _liveNarrationSnapshot = snapshot;
        if (!string.IsNullOrWhiteSpace(snapshot.SessionId)
            && !string.Equals(snapshot.SessionId, _handledLiveNarrationSessionId, StringComparison.Ordinal))
        {
            _handledLiveNarrationSessionId = snapshot.SessionId;
            _handledLiveNarrationParagraphs.Clear();
            _handledLiveNarrationKeys.Clear();
        }

        UpdateLiveNarrationHistory(snapshot);
        if (_liveNarrationActive)
        {
            QueueLiveNarrationSnapshot(snapshot);
        }

        UpdateFloatingNavigationState();
    }

    private void ToggleLiveNarration(string source)
    {
        if (!_appSettings.EnableCodexLiveNarration)
        {
            _diagnosticsLog.Info("Live narration control", $"source={source}, state=unavailable");
            SetStatus(Tr("LiveNarrationUnavailable"), Tr("LiveNarrationUnavailableDetail"), "#F9C74F", busy: false);
            return;
        }

        if (_liveNarrationActive)
        {
            PauseLiveNarration(source);
            return;
        }

        try
        {
            EnsureApiKeyReady();
            _liveNarrationActive = true;
            if (_liveNarrationHistoryPosition < 0 && _liveNarrationHistory.Count > 0)
            {
                _liveNarrationHistoryPosition = _liveNarrationHistory.Count - 1;
            }

            if (_currentRunIsLiveNarration)
            {
                _audioPlaybackService.SetPaused(false);
            }

            _floatingButtonWindow?.SetLiveNarrationState(available: true, active: true);
            UpdateFloatingNavigationState();
            QueueLiveNarrationSnapshot(_liveNarrationSnapshot);
            _diagnosticsLog.Info("Live narration control", $"source={source}, state=enabled");
            SetStatus(Tr("LiveNarrationOn"), Tr("LiveNarrationOnDetail"), "#41D6A1", busy: false);
        }
        catch (Exception ex)
        {
            SetStatus(Tr("Error"), ex.Message, "#F25F5C", busy: false);
        }
    }

    private void PauseLiveNarration(string source)
    {
        _liveNarrationActive = false;
        if (_currentRunIsLiveNarration)
        {
            _audioPlaybackService.SetPaused(true);
        }

        _floatingButtonWindow?.SetLiveNarrationState(available: true, active: false);
        UpdateFloatingNavigationState();
        _diagnosticsLog.Info("Live narration control", $"source={source}, state=paused");
        SetStatus(Tr("LiveNarrationPaused"), Tr("LiveNarrationPausedDetail"), "#F9C74F", busy: false);
    }

    private void DisableLiveNarration()
    {
        _liveNarrationActive = false;
        _liveNarrationQueue.Clear();

        if (_currentRunIsLiveNarration)
        {
            _currentRun?.Cancel();
            _audioPlaybackService.Cancel();
        }

        _floatingButtonWindow?.SetLiveNarrationState(
            _appSettings.EnableCodexLiveNarration,
            active: false);
        UpdateFloatingNavigationState();
    }

    private void UpdateLiveNarrationHistory(LiveNarrationSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.SessionId))
        {
            return;
        }

        if (snapshot.Paragraphs.Count == 0
            && !string.Equals(snapshot.SessionId, _liveNarrationHistorySessionId, StringComparison.Ordinal))
        {
            return;
        }

        LiveNarrationQueueItem? previousItem = null;
        if (!string.Equals(snapshot.SessionId, _liveNarrationHistorySessionId, StringComparison.Ordinal))
        {
            if (_liveNarrationHistoryPosition >= 0
                && _liveNarrationHistoryPosition < _liveNarrationHistory.Count)
            {
                previousItem = _liveNarrationHistory[_liveNarrationHistoryPosition];
            }

            _liveNarrationHistorySessionId = snapshot.SessionId;
            _liveNarrationHistory.Clear();
            _liveNarrationHistoryPosition = -1;
        }

        foreach (var paragraph in snapshot.Paragraphs)
        {
            var existingPosition = _liveNarrationHistory.FindIndex(item => item.Index == paragraph.Index);
            var item = new LiveNarrationQueueItem(snapshot.SessionId, paragraph.Index, paragraph.Text);
            if (existingPosition >= 0)
            {
                _liveNarrationHistory[existingPosition] = item;
            }
            else
            {
                _liveNarrationHistory.Add(item);
            }
        }

        _liveNarrationHistory.Sort((left, right) => left.Index.CompareTo(right.Index));
        if (previousItem is not null)
        {
            _liveNarrationHistoryPosition = _liveNarrationHistory.FindIndex(item =>
                item.Index == previousItem.Index
                && string.Equals(item.Text, previousItem.Text, StringComparison.Ordinal));
        }

        if (_liveNarrationActive && _liveNarrationHistoryPosition < 0 && _liveNarrationHistory.Count > 0)
        {
            _liveNarrationHistoryPosition = _liveNarrationHistory.Count - 1;
        }

        while (_liveNarrationHistory.Count > MaxLiveNarrationHistoryEntries)
        {
            var removed = _liveNarrationHistory[0];
            _liveNarrationHistory.RemoveAt(0);
            if (_liveNarrationHistoryPosition > 0)
            {
                _liveNarrationHistoryPosition--;
            }
            else if (_liveNarrationHistoryPosition == 0
                     && _liveNarrationHistory.Count > 0
                     && removed.Index != _liveNarrationHistory[0].Index)
            {
                _liveNarrationHistoryPosition = 0;
            }
        }
    }

    private void QueueLiveNarrationSnapshot(LiveNarrationSnapshot snapshot)
    {
        if (!_liveNarrationActive || string.IsNullOrWhiteSpace(snapshot.SessionId))
        {
            return;
        }

        PruneRecentLiveNarrationParagraphs();
        var now = DateTime.UtcNow;
        foreach (var paragraph in snapshot.Paragraphs)
        {
            var key = $"{snapshot.SessionId}:{paragraph.Index}";
            var signature = new LiveNarrationParagraphSignature(paragraph.Text);
            var wasRecentlyQueued = _recentLiveNarrationParagraphs.TryGetValue(signature, out var queuedAt)
                && now - queuedAt < LiveNarrationDuplicateWindow;
            if (!_handledLiveNarrationParagraphs.Add(key))
            {
                continue;
            }

            _handledLiveNarrationKeys.Enqueue(key);
            while (_handledLiveNarrationKeys.Count > MaxRecentLiveNarrationParagraphs)
            {
                _handledLiveNarrationParagraphs.Remove(_handledLiveNarrationKeys.Dequeue());
            }

            if (wasRecentlyQueued)
            {
                _diagnosticsLog.Info(
                    "Codex live narration speech",
                    $"session={snapshot.SessionId}, paragraph={paragraph.Index}, chars={paragraph.Text.Length}, state=duplicate-suppressed");
                continue;
            }

            _recentLiveNarrationParagraphs[signature] = now;
            _liveNarrationQueue.Enqueue(new LiveNarrationQueueItem(
                snapshot.SessionId,
                paragraph.Index,
                paragraph.Text));
            while (_liveNarrationQueue.Count > MaxLiveNarrationQueueEntries)
            {
                _liveNarrationQueue.Dequeue();
            }
        }

        StartLiveNarrationPump();
    }

    private void PruneRecentLiveNarrationParagraphs()
    {
        var cutoff = DateTime.UtcNow - LiveNarrationDuplicateWindow;
        foreach (var signature in _recentLiveNarrationParagraphs
                     .Where(pair => pair.Value < cutoff)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _recentLiveNarrationParagraphs.Remove(signature);
        }

        if (_recentLiveNarrationParagraphs.Count <= MaxRecentLiveNarrationParagraphs)
        {
            return;
        }

        foreach (var signature in _recentLiveNarrationParagraphs
                     .OrderBy(pair => pair.Value)
                     .Take(_recentLiveNarrationParagraphs.Count - MaxRecentLiveNarrationParagraphs)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _recentLiveNarrationParagraphs.Remove(signature);
        }
    }

    private void StartLiveNarrationPump()
    {
        if (!_liveNarrationActive
            || _liveNarrationPumpRunning
            || _liveNarrationQueue.Count == 0
            || _currentRun is not null
            || _dictationRecorderService.IsRecording
            || _isDictationProcessing)
        {
            return;
        }

        _liveNarrationPumpRunning = true;
        _ = PumpLiveNarrationAsync();
    }

    private async Task PumpLiveNarrationAsync()
    {
        try
        {
            while (_liveNarrationActive && _liveNarrationQueue.Count > 0)
            {
                if (_currentRun is not null
                    || _dictationRecorderService.IsRecording
                    || _isDictationProcessing)
                {
                    break;
                }

                var paragraph = _liveNarrationQueue.Dequeue();
                if (!TryStartRun(out var cancellationToken, isSpeech: true, isLiveNarration: true))
                {
                    break;
                }

                try
                {
                    _liveNarrationHistoryPosition = _liveNarrationHistory.FindIndex(item =>
                        string.Equals(item.SessionId, paragraph.SessionId, StringComparison.Ordinal)
                        && item.Index == paragraph.Index
                        && string.Equals(item.Text, paragraph.Text, StringComparison.Ordinal));
                    UpdateFloatingNavigationState();
                    SetStatus(Tr("LiveNarrationSpeaking"), Tr("LiveNarrationParagraphDetail"), "#41D6A1", busy: true);
                    _diagnosticsLog.Info(
                        "Codex live narration speech",
                        $"session={paragraph.SessionId}, paragraph={paragraph.Index}, chars={paragraph.Text.Length}, state=started");
                    await SpeakTextAsync(
                        paragraph.Text,
                        cancellationToken,
                        keepAsSingleChunk: true,
                        instructionsOverride: LiveNarrationInstructions);
                    _diagnosticsLog.Info(
                        "Codex live narration speech",
                        $"session={paragraph.SessionId}, paragraph={paragraph.Index}, chars={paragraph.Text.Length}, state=completed");
                }
                catch (OperationCanceledException)
                {
                    if (_liveNarrationActive)
                    {
                        SetStatus(Tr("LiveNarrationWaiting"), Tr("LiveNarrationWaitingDetail"), "#F9C74F", busy: false);
                    }
                }
                catch (Exception ex)
                {
                    ShowSpeechError(ex, "Codex live narration playback");
                }
                finally
                {
                    FinishRun();
                }
            }
        }
        finally
        {
            _liveNarrationPumpRunning = false;
            if (_liveNarrationActive && _liveNarrationQueue.Count > 0 && _currentRun is null)
            {
                StartLiveNarrationPump();
            }
            else if (_liveNarrationActive && _currentRun is null)
            {
                SetStatus(Tr("LiveNarrationWaiting"), Tr("LiveNarrationWaitingDetail"), "#41D6A1", busy: false);
            }
        }
    }

    private void StopLiveNarrationQueue()
    {
        _liveNarrationQueue.Clear();
        if (_currentRunIsLiveNarration)
        {
            _currentRun?.Cancel();
            _audioPlaybackService.Cancel();
        }

        _playbackStopped = false;
        _floatingButtonWindow?.SetResumeAvailable(false);
        SetStatus(Tr("LiveNarrationWaiting"), Tr("LiveNarrationStoppedDetail"), "#F9C74F", busy: false);
    }

    private void NavigatePreviousSpeech()
    {
        _ = NavigateSpeechHistoryAsync(-1);
    }

    private void NavigateNextSpeech()
    {
        _ = NavigateSpeechHistoryAsync(1);
    }

    private async Task NavigateSpeechHistoryAsync(int direction)
    {
        if (_isNavigatingSpeech || direction is not (-1 or 1))
        {
            return;
        }

        _isNavigatingSpeech = true;
        try
        {
            if (_liveNarrationActive)
            {
                await NavigateLiveNarrationHistoryAsync(direction);
            }
            else
            {
                await NavigateCompletedAnswerHistoryAsync(direction);
            }
        }
        catch (OperationCanceledException)
        {
            _floatingButtonWindow?.SetPlaybackPending(false);
        }
        catch (Exception ex)
        {
            _floatingButtonWindow?.SetPlaybackPending(false);
            _diagnosticsLog.Error("Speech history navigation", ex);
            SetStatus("Ошибка", ex.Message, "#F25F5C", busy: false);
        }
        finally
        {
            _isNavigatingSpeech = false;
            UpdateFloatingNavigationState();
        }
    }

    private async Task NavigateLiveNarrationHistoryAsync(int direction)
    {
        var targetPosition = _liveNarrationHistoryPosition + direction;
        if (targetPosition < 0 || targetPosition >= _liveNarrationHistory.Count)
        {
            return;
        }

        if (_currentRun is not null && !_currentRunIsSpeech)
        {
            return;
        }

        _liveNarrationQueue.Clear();
        _floatingButtonWindow?.SetPlaybackPending(true);
        await CancelCurrentSpeechRunAndWaitAsync();
        var item = _liveNarrationHistory[targetPosition];
        _liveNarrationHistoryPosition = targetPosition;
        UpdateFloatingNavigationState();
        _ = SpeakLiveNarrationHistoryItemAsync(item);
    }

    private async Task SpeakLiveNarrationHistoryItemAsync(LiveNarrationQueueItem item)
    {
        if (!TryStartRun(out var cancellationToken, isSpeech: true, isLiveNarration: true))
        {
            _floatingButtonWindow?.SetPlaybackPending(false);
            return;
        }

        try
        {
            SetStatus(Tr("LiveNarrationSpeaking"), Tr("LiveNarrationParagraphDetail"), "#41D6A1", busy: true);
            _diagnosticsLog.Info(
                "Codex live narration navigation",
                $"session={item.SessionId}, paragraph={item.Index}, chars={item.Text.Length}, state=started");
            await SpeakTextAsync(
                item.Text,
                cancellationToken,
                keepAsSingleChunk: true,
                instructionsOverride: LiveNarrationInstructions);
            _diagnosticsLog.Info(
                "Codex live narration navigation",
                $"session={item.SessionId}, paragraph={item.Index}, chars={item.Text.Length}, state=completed");
        }
        catch (OperationCanceledException)
        {
            if (_liveNarrationActive)
            {
                SetStatus(Tr("LiveNarrationWaiting"), Tr("LiveNarrationWaitingDetail"), "#F9C74F", busy: false);
            }
        }
        catch (Exception ex)
        {
            ShowSpeechError(ex, "Codex live narration navigation");
        }
        finally
        {
            _floatingButtonWindow?.SetPlaybackPending(false);
            FinishRun();
        }
    }

    private async Task NavigateCompletedAnswerHistoryAsync(int direction)
    {
        var targetOffset = _completedAnswerOffsetFromLatest - direction;
        if (targetOffset < 0 || targetOffset >= _completedAnswerCount)
        {
            return;
        }

        if (_currentRun is not null && !_currentRunIsSpeech)
        {
            return;
        }

        _floatingButtonWindow?.SetPlaybackPending(true);
        await CancelCurrentSpeechRunAndWaitAsync();
        using var captureRun = new CancellationTokenSource();
        _latestCaptureRun = captureRun;
        SetBusy(true);

        try
        {
            var answer = await _codexCopyService.CopyAnswerAsync(targetOffset, SetCopyStatus, captureRun.Token);
            _completedAnswerOffsetFromLatest = answer.OffsetFromLatest;
            _completedAnswerCount = answer.AnswerCount;
            UpdateFloatingNavigationState();
            _diagnosticsLog.Info(
                "Answer history navigation",
                $"offset={answer.OffsetFromLatest}, answers={answer.AnswerCount}, chars={answer.Text.Length}");
            _ = SpeakCapturedAnswerAsync(answer.Text);
        }
        catch (OperationCanceledException)
        {
            _floatingButtonWindow?.SetPlaybackPending(false);
            SetStatus("Остановлено", "Переход к соседнему ответу отменен.", "#F9C74F", busy: false);
        }
        catch (Exception ex)
        {
            _floatingButtonWindow?.SetPlaybackPending(false);
            _diagnosticsLog.Error("Answer history navigation", ex);
            SetStatus("Ошибка", ex.Message, "#F25F5C", busy: false);
        }
        finally
        {
            if (ReferenceEquals(_latestCaptureRun, captureRun))
            {
                _latestCaptureRun = null;
            }

            if (_currentRun is null)
            {
                SetBusy(false);
            }
        }
    }

    private void UpdateFloatingNavigationState()
    {
        var useLiveHistory = _liveNarrationActive;
        var canPrevious = useLiveHistory
            ? _liveNarrationHistoryPosition > 0
            : _completedAnswerCount > 0
                && _completedAnswerOffsetFromLatest + 1 < _completedAnswerCount;
        var canNext = useLiveHistory
            ? _liveNarrationHistoryPosition >= 0
                && _liveNarrationHistoryPosition + 1 < _liveNarrationHistory.Count
            : _completedAnswerOffsetFromLatest > 0;

        _floatingButtonWindow?.SetNavigationState(canPrevious, canNext, useLiveHistory);
    }

    private void ResumeSavedPlayback()
    {
        if (!_playbackStopped || _currentRun is null)
        {
            _floatingButtonWindow?.SetResumeAvailable(false);
            return;
        }

        var resumedPlayback = _audioPlaybackService.Resume();
        if (!resumedPlayback)
        {
            SetStatus(
                "Готовлю аудио",
                "Аудио еще не готово. Попробуй открыть плеер через волну чуть позже.",
                "#37D0F4",
                busy: true);
            return;
        }

        _playbackStopped = false;
        _floatingButtonWindow?.SetResumeAvailable(false);
        SetBusy(true);
        SetStatus(
            "Озвучиваю",
            "Продолжаю с места остановки.",
            "#41D6A1",
            busy: true);
    }

    private async Task StartVoiceInputOrWhileStoppedAsync()
    {
        if (_dictationRecorderService.IsRecording)
        {
            await StopDictationAsync();
            return;
        }

        if (_isDictationProcessing)
        {
            return;
        }

        if (_codexWindowFinder.FindForegroundWindow() is null)
        {
            StartDictation();
            return;
        }

        if (!_playbackStopped || _currentRun is null)
        {
            await StartActiveVoiceInputAsync();
            return;
        }

        try
        {
            var appName = await _codexMicrophoneService.StartVoiceInputAsync(SetCopyStatus, CancellationToken.None);
            SetStatus($"Микрофон {appName}", "Голосовой ввод запущен. Остановленную озвучку можно продолжить.", "#41D6A1", busy: false);
        }
        catch (Exception ex)
        {
            SetStatus(Tr("Error"), ex.Message, "#F25F5C", busy: false);
        }
    }

    private void StartDictation()
    {
        if ((_currentRun is not null && (!_playbackStopped || !_currentRunIsSpeech)) || _dictationRun is not null)
        {
            SetStatus(Tr("DictationBusy"), Tr("DictationBusyDetail"), "#F9C74F", busy: true);
            return;
        }

        try
        {
            EnsureApiKeyReady();
            _dictationTarget = _dictationTextInsertionService.CaptureTarget();
            _dictationRun = new CancellationTokenSource();
            _dictationRecorderService.Start();
            _ = StopDictationAtLimitAsync(_dictationRun);
            _floatingButtonWindow?.SetDictationState(recording: true, processing: false);
            _diagnosticsLog.Info(
                "Dictation target captured",
                $"process={_dictationTarget.ProcessName}, pasteAttempt={_dictationTarget.ShouldAttemptPaste}, " +
                $"verified={_dictationTarget.HasVerifiedEditableFocus}, focus={_dictationTarget.FocusDescription}");
            SetStatus(
                Tr("DictationListening"),
                _dictationTarget.ShouldAttemptPaste ? Tr("DictationListeningInsertDetail") : Tr("DictationListeningClipboardDetail"),
                "#37D0F4",
                busy: true);
        }
        catch (Exception ex)
        {
            _dictationRun?.Dispose();
            _dictationRun = null;
            _dictationTarget = null;
            _floatingButtonWindow?.SetDictationState(recording: false, processing: false);
            SetStatus(Tr("Error"), ex.Message, "#F25F5C", busy: false);
        }
    }

    private async Task StopDictationAsync()
    {
        if (!_dictationRecorderService.IsRecording || _dictationRun is null || _isDictationProcessing)
        {
            return;
        }

        var run = _dictationRun;
        _isDictationProcessing = true;
        _floatingButtonWindow?.SetDictationState(recording: false, processing: true);
        SetStatus(Tr("DictationTranscribing"), Tr("DictationTranscribingDetail"), "#37D0F4", busy: true);

        try
        {
            var audio = await _dictationRecorderService.StopAsync(run.Token);
            var language = TranscriptionLanguageOption.All
                .First(option => string.Equals(option.Id, _appSettings.TranscriptionLanguage, StringComparison.Ordinal))
                .ApiLanguage;
            var text = await _transcriptionClient.TranscribeAsync(
                audio,
                _appSettings.TranscriptionModel,
                language,
                run.Token);
            if (await _noksIntegrationService.TrySendAddressedMessageAsync(text, SetCopyStatus, run.Token))
            {
                SetStatus(Tr("NoksMessageSent"), Tr("NoksMessageSentDetail"), "#41D6A1", busy: false);
                return;
            }

            var target = _dictationTarget ?? new DictationTarget(IntPtr.Zero, null, false, false, string.Empty, "unavailable");
            var delivery = await _dictationTextInsertionService.DeliverAsync(
                target,
                text,
                _appSettings.InsertDictationAutomatically,
                _appSettings.RestoreClipboardAfterDictation,
                run.Token);

            _diagnosticsLog.Info(
                "Dictation completed",
                $"model={_appSettings.TranscriptionModel}, language={_appSettings.TranscriptionLanguage}, delivery={delivery}");
            if (delivery == DictationDeliveryResult.Inserted)
            {
                SetStatus(Tr("DictationInserted"), Tr("DictationInsertedDetail"), "#41D6A1", busy: false);
            }
            else if (delivery == DictationDeliveryResult.PasteAttempted)
            {
                SetStatus(Tr("DictationPasteAttempted"), Tr("DictationPasteAttemptedDetail"), "#41D6A1", busy: false);
            }
            else
            {
                SetStatus(Tr("DictationCopied"), Tr("DictationCopiedDetail"), "#41D6A1", busy: false);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus(Tr("DictationCanceled"), Tr("DictationCanceledDetail"), "#F9C74F", busy: false);
        }
        catch (Exception ex)
        {
            _diagnosticsLog.Error("Dictation failed", ex);
            SetStatus(Tr("Error"), ex.Message, "#F25F5C", busy: false);
        }
        finally
        {
            _isDictationProcessing = false;
            _dictationTarget = null;
            _dictationRun = null;
            run.Cancel();
            run.Dispose();
            _floatingButtonWindow?.SetDictationState(recording: false, processing: false);
            SetBusy(false);
            StartLiveNarrationPump();
        }
    }

    private async Task StopDictationAtLimitAsync(CancellationTokenSource run)
    {
        try
        {
            await Task.Delay(MaxDictationDuration, run.Token);
            if (!ReferenceEquals(_dictationRun, run) || !_dictationRecorderService.IsRecording)
            {
                return;
            }

            _diagnosticsLog.Info("Dictation", $"state=duration-limit, minutes={MaxDictationDuration.TotalMinutes:0}");
            SetStatus(Tr("DictationTranscribing"), "Достигнут лимит записи 10 минут.", "#F9C74F", busy: true);
            await StopDictationAsync();
        }
        catch (OperationCanceledException)
        {
            // Normal completion cancels the duration watchdog.
        }
    }

    private async Task StartActiveVoiceInputAsync()
    {
        if (!TryStartRun(out var cancellationToken))
        {
            return;
        }

        try
        {
            var appName = await _codexMicrophoneService.StartVoiceInputAsync(SetCopyStatus, cancellationToken);
            SetStatus($"Микрофон {appName}", "Голосовой ввод запущен.", "#41D6A1", busy: false);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Остановлено", "Действие прервано.", "#F9C74F", busy: false);
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка", ex.Message, "#F25F5C", busy: false);
        }
        finally
        {
            FinishRun();
        }
    }

    private async Task SpeakLatestAnswerAsync(string requestSource)
    {
        _diagnosticsLog.Info(
            "Latest answer request",
            $"source={requestSource}, liveActive={_liveNarrationActive}, replacing={_isReplacingLatest}, " +
            $"dictation={_dictationRecorderService.IsRecording || _isDictationProcessing}, run={_currentRun is not null}");

        if (_isReplacingLatest)
        {
            _diagnosticsLog.Info("Latest answer request", $"source={requestSource}, state=ignored, reason=capture-in-progress");
            return;
        }

        if (_dictationRecorderService.IsRecording || _isDictationProcessing)
        {
            SetStatus(Tr("DictationBusy"), Tr("DictationBusyDetail"), "#F9C74F", busy: true);
            return;
        }

        if (_currentRun is not null && !_currentRunIsSpeech)
        {
            SetStatus("Занято", "Заверши текущее действие или нажми Стоп.", "#F9C74F", busy: true);
            return;
        }

        _isReplacingLatest = true;
        try
        {
            if (_currentRun is not null && _currentRunIsSpeech)
            {
                if (_currentRunIsLiveNarration)
                {
                    _liveNarrationQueue.Clear();
                    await CancelCurrentSpeechRunAndWaitAsync();
                }
                else
                {
                    _playbackStopped = true;
                    _floatingButtonWindow?.SetResumeAvailable(true);
                    _audioPlaybackService.StopAndCollapse();
                    _floatingButtonWindow?.SetPlaybackSnapshot(PlaybackSnapshot.Inactive);
                }
            }

            using var captureRun = new CancellationTokenSource();
            _latestCaptureRun = captureRun;
            SetBusy(true);

            CopiedAssistantAnswer answer;
            try
            {
                answer = await _codexCopyService.CopyAnswerAsync(0, SetCopyStatus, captureRun.Token);
            }
            finally
            {
                if (ReferenceEquals(_latestCaptureRun, captureRun))
                {
                    _latestCaptureRun = null;
                }
            }

            _completedAnswerOffsetFromLatest = answer.OffsetFromLatest;
            _completedAnswerCount = answer.AnswerCount;
            UpdateFloatingNavigationState();
            _diagnosticsLog.Info(
                "Latest answer capture",
                $"source={requestSource}, chars={answer.Text.Length}, answers={answer.AnswerCount}");
            await CancelCurrentSpeechRunAndWaitAsync();
            _playbackStopped = false;
            _floatingButtonWindow?.SetResumeAvailable(false);
            _ = SpeakCapturedAnswerAsync(answer.Text);
        }
        catch (OperationCanceledException)
        {
            var detail = _playbackStopped && _currentRun is not null
                ? "Новый ответ не запущен. Сохраненное аудио доступно через волну."
                : "Озвучка прервана.";
            SetStatus("Остановлено", detail, "#F9C74F", busy: false);
        }
        catch (Exception ex)
        {
            var detail = _playbackStopped && _currentRun is not null
                ? $"{ex.Message} Сохраненное аудио осталось доступно через волну."
                : ex.Message;
            SetStatus("Ошибка", detail, "#F25F5C", busy: false);
        }
        finally
        {
            _latestCaptureRun = null;
            _isReplacingLatest = false;
            if (_currentRun is null || _playbackStopped)
            {
                SetBusy(false);
            }
        }
    }

    private async Task SpeakCapturedAnswerAsync(string text)
    {
        if (!TryStartRun(out var cancellationToken, isSpeech: true))
        {
            _floatingButtonWindow?.SetPlaybackPending(false);
            return;
        }

        try
        {
            await SpeakTextAsync(text, cancellationToken);
            SetReady();
        }
        catch (OperationCanceledException)
        {
            _diagnosticsLog.Info("Completed answer speech", "state=canceled");
            SetStatus("Остановлено", "Озвучка прервана.", "#F9C74F", busy: false);
        }
        catch (Exception ex)
        {
            ShowSpeechError(ex, "Completed answer speech");
        }
        finally
        {
            _floatingButtonWindow?.SetPlaybackPending(false);
            FinishRun();
        }
    }

    private async Task CancelCurrentSpeechRunAndWaitAsync()
    {
        var run = _currentRun;
        if (run is null)
        {
            return;
        }

        run.Cancel();
        _audioPlaybackService.Cancel();

        for (var attempt = 0; attempt < 250 && ReferenceEquals(_currentRun, run); attempt++)
        {
            await Task.Delay(20);
        }

        if (ReferenceEquals(_currentRun, run))
        {
            throw new TimeoutException("Не удалось завершить предыдущую озвучку.");
        }
    }

    private async Task SpeakClipboardFromFloatingAsync()
    {
        if (_dictationRecorderService.IsRecording || _isDictationProcessing)
        {
            SetStatus(Tr("DictationBusy"), Tr("DictationBusyDetail"), "#F9C74F", busy: true);
            return;
        }

        if (_isReplacingLatest)
        {
            return;
        }

        if (_currentRun is null)
        {
            await SpeakClipboardAsync();
            return;
        }

        if (!_currentRunIsSpeech)
        {
            SetStatus("Занято", "Заверши текущее действие или нажми Стоп.", "#F9C74F", busy: true);
            return;
        }

        _isReplacingLatest = true;
        try
        {
            var text = _clipboardService.GetText();
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidOperationException("В clipboard нет текста для озвучки.");
            }

            _diagnosticsLog.Info("Clipboard speech capture", $"chars={text.Length}, replacement=true");

            if (_currentRunIsLiveNarration)
            {
                _liveNarrationQueue.Clear();
            }

            await CancelCurrentSpeechRunAndWaitAsync();
            _playbackStopped = false;
            _floatingButtonWindow?.SetResumeAvailable(false);
            _ = SpeakCapturedAnswerAsync(text.Trim());
        }
        catch (OperationCanceledException)
        {
            SetStatus("Остановлено", "Озвучка clipboard отменена.", "#F9C74F", busy: false);
        }
        catch (Exception ex)
        {
            var hasSavedAudio = _playbackStopped && _currentRun is not null;
            var detail = hasSavedAudio
                ? $"{ex.Message} Сохраненное аудио осталось доступно через волну."
                : ex.Message;
            SetStatus("Ошибка", detail, "#F25F5C", busy: _currentRun is not null && !_playbackStopped);
        }
        finally
        {
            _isReplacingLatest = false;
            if (_currentRun is null || _playbackStopped)
            {
                SetBusy(false);
            }
        }
    }

    private async Task SpeakClipboardAsync()
    {
        if (!TryStartRun(out var cancellationToken, isSpeech: true))
        {
            return;
        }

        try
        {
            var text = _clipboardService.GetText();
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidOperationException("В clipboard нет текста для озвучки.");
            }

            _diagnosticsLog.Info("Clipboard speech capture", $"chars={text.Length}, replacement=false");

            await SpeakTextAsync(text.Trim(), cancellationToken);
            SetReady();
        }
        catch (OperationCanceledException)
        {
            SetStatus("Остановлено", "Озвучка прервана.", "#F9C74F", busy: false);
        }
        catch (Exception ex)
        {
            ShowSpeechError(ex);
        }
        finally
        {
            FinishRun();
        }
    }

    private async Task PreviewVoiceAsync()
    {
        if (!TryStartRun(out var cancellationToken, isSpeech: true))
        {
            return;
        }

        try
        {
            EnsureApiKeyReady();
            var voiceLabel = GetSelectedVoiceLabel();
            SetStatus("Пробую голос", voiceLabel, "#37D0F4", busy: true);
            await using var audio = await _speechClient.CreateSpeechStreamAsync(
                "Проверка голоса. Так будет звучать озвучка ответов Codex и ChatGPT.",
                _settings,
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            SetStatus("Озвучиваю", voiceLabel, "#41D6A1", busy: true);
            await _audioPlaybackService.PlayStreamingAsync(
                audio.AudioStream,
                _settings.ResponseFormat,
                cancellationToken);
            SetReady();
        }
        catch (OperationCanceledException)
        {
            SetStatus("Остановлено", "Озвучка прервана.", "#F9C74F", busy: false);
        }
        catch (Exception ex)
        {
            ShowSpeechError(ex);
        }
        finally
        {
            FinishRun();
        }
    }

    private void ShowSpeechError(Exception error, string? logArea = null)
    {
        if (error is not SpeechQuotaExceededException)
        {
            if (logArea is not null)
            {
                _diagnosticsLog.Error(logArea, error);
            }

            SetStatus(Tr("Error"), error.Message, "#F25F5C", busy: false);
            return;
        }

        _diagnosticsLog.Info("Speech pipeline", "state=failed, http=429, code=insufficient_quota");
        var title = Tr("SpeechQuotaTitle");
        var detail = Tr("SpeechQuotaDetail");
        SetStatus(title, detail, "#F25F5C", busy: false);

        // Hotkeys and the floating speaker work even when the settings window is hidden.
        var now = DateTime.UtcNow;
        if (!IsActive && (!_currentRunIsLiveNarration || now - _lastQuotaNotificationUtc >= TimeSpan.FromMinutes(1)))
        {
            _lastQuotaNotificationUtc = now;
            _trayIconService?.ShowWarning(title, detail);
        }
    }

    private async Task SpeakTextAsync(
        string text,
        CancellationToken cancellationToken,
        bool keepAsSingleChunk = false,
        string? instructionsOverride = null)
    {
        var speakableText = TtsTextSanitizer.Sanitize(text, TtsTextSanitizerOptions.FromSettings(_appSettings));
        if (string.IsNullOrWhiteSpace(speakableText))
        {
            throw new InvalidOperationException("Нет текста для озвучки.");
        }

        IReadOnlyList<string> chunks = keepAsSingleChunk
            ? [speakableText]
            : TextChunker.Split(speakableText, _settings.MaxChunkLength);
        if (chunks.Count == 0)
        {
            throw new InvalidOperationException("Нет текста для озвучки.");
        }

        var effectiveInstructions = instructionsOverride ?? _settings.Instructions;
        var speechConfiguration = $"{_settings.Model}|{_settings.Voice}|{_settings.Speed:F2}|{_settings.ResponseFormat}|{effectiveInstructions}";
        const string tableMarker = "[таблица скрыта]";
        var lastTableMarker = speakableText.LastIndexOf(tableMarker, StringComparison.Ordinal);
        var charsAfterLastTable = lastTableMarker < 0
            ? -1
            : speakableText.Length - lastTableMarker - tableMarker.Length;
        _diagnosticsLog.Info(
            "Speech pipeline",
            $"sourceChars={text.Length}, sanitizedChars={speakableText.Length}, chunks={chunks.Count}, chunkChars={string.Join(',', chunks.Select(chunk => chunk.Length))}, charsAfterLastTable={charsAfterLastTable}, maxChunkChars={_settings.MaxChunkLength}, singleChunk={keepAsSingleChunk}");
        var cacheKey = _speechAudioCache.CreateKey(speakableText, speechConfiguration);
        if (_speechAudioCache.TryGetEntry(cacheKey, chunks.Count, out var cachedChunkPaths))
        {
            await ReplayCachedAudioAsync(cachedChunkPaths, cancellationToken);
            return;
        }

        EnsureApiKeyReady();
        _speechAudioCache.BeginEntry(cacheKey);
        try
        {
            for (var index = 0; index < chunks.Count; index++)
            {
                await PlaySpeechChunkWithRetryAsync(
                    chunks[index],
                    index,
                    chunks.Count,
                    cacheKey,
                    cancellationToken,
                    instructionsOverride);
            }

            _speechAudioCache.CompleteEntry(cacheKey, chunks.Count);
            _diagnosticsLog.Info("Speech pipeline", $"state=completed, chunks={chunks.Count}");
        }
        catch
        {
            _speechAudioCache.AbortEntry(cacheKey);
            throw;
        }
    }

    private Task PlaySpeechChunkWithRetryAsync(
        string chunk,
        int index,
        int chunkCount,
        string cacheKey,
        CancellationToken cancellationToken,
        string? instructionsOverride)
    {
        return SpeechChunkRetry.RunAsync(
            index + 1,
            chunkCount,
            async attempt =>
            {
                _diagnosticsLog.Info(
                    "Speech chunk",
                    $"chunk={index + 1}/{chunkCount}, chars={chunk.Length}, attempt={attempt}, state=generating");
                SetStatus(
                    attempt == 1 ? "Генерирую аудио" : "Повторяю генерацию",
                    $"{index + 1}/{chunkCount}",
                    "#37D0F4",
                    busy: true);

                await using var audio = await CreateSpeechStreamWithTimeoutAsync(
                    chunk,
                    cancellationToken,
                    instructionsOverride);
                _diagnosticsLog.Info(
                    "Speech chunk",
                    $"chunk={index + 1}/{chunkCount}, chars={chunk.Length}, attempt={attempt}, state=stream-ready");
                var cacheTarget = _speechAudioCache.GetChunkTarget(cacheKey, index);
                using var capturedAudio = new CapturingReadStream(audio.AudioStream, cacheTarget.TemporaryPath);

                cancellationToken.ThrowIfCancellationRequested();
                SetStatus("Озвучиваю", $"{index + 1}/{chunkCount}", "#41D6A1", busy: true);
                await _audioPlaybackService.PlayStreamingAsync(
                    capturedAudio,
                    _settings.ResponseFormat,
                    cancellationToken,
                    startStopped: _playbackStopped);

                var capturedBytes = capturedAudio.CapturedLength;
                if (capturedAudio.IsComplete)
                {
                    capturedAudio.CommitTo(cacheTarget.FinalPath);
                }

                _diagnosticsLog.Info(
                    "Speech chunk",
                    $"chunk={index + 1}/{chunkCount}, chars={chunk.Length}, attempt={attempt}, capturedBytes={capturedBytes}, state=completed");
            },
            (attempt, ex) =>
            {
                _diagnosticsLog.Error(
                    $"Speech chunk {index + 1}/{chunkCount} attempt {attempt}",
                    ex);
                if (attempt == SpeechChunkRetry.MaxAttempts)
                {
                    return;
                }

                _audioPlaybackService.Cancel();
                SetStatus(
                    "Повторяю часть аудио",
                    $"{index + 1}/{chunkCount}, попытка {attempt + 1}/{SpeechChunkRetry.MaxAttempts}",
                    "#F9C74F",
                    busy: true);
            },
            cancellationToken);
    }

    private async Task<OpenAiSpeechStream> CreateSpeechStreamWithTimeoutAsync(
        string text,
        CancellationToken cancellationToken,
        string? instructionsOverride = null)
    {
        using var requestRun = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestRun.CancelAfter(SpeechStreamStartTimeout);

        try
        {
            return await _speechClient.CreateSpeechStreamAsync(
                text,
                _settings,
                requestRun.Token,
                instructionsOverride);
        }
        catch (OperationCanceledException ex)
            when (!cancellationToken.IsCancellationRequested && requestRun.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"OpenAI не начал отдавать аудио за {SpeechStreamStartTimeout.TotalSeconds:0} секунд.",
                ex);
        }
    }

    private async Task ReplayCachedAudioAsync(
        IReadOnlyList<string> cachedChunkPaths,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < cachedChunkPaths.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SetStatus("Воспроизвожу сохраненное аудио", $"{index + 1}/{cachedChunkPaths.Count}", "#41D6A1", busy: true);
            using var audio = new FileStream(
                cachedChunkPaths[index],
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.SequentialScan);
            await _audioPlaybackService.PlayStreamingAsync(
                audio,
                "mp3",
                cancellationToken,
                startStopped: _playbackStopped);
        }
    }

    private bool TryStartRun(
        out CancellationToken cancellationToken,
        bool isSpeech = false,
        bool isLiveNarration = false)
    {
        cancellationToken = CancellationToken.None;
        if (_dictationRecorderService.IsRecording || _isDictationProcessing)
        {
            SetStatus(Tr("DictationBusy"), Tr("DictationBusyDetail"), "#F9C74F", busy: true);
            return false;
        }

        if (_currentRun is not null)
        {
            SetStatus("Озвучиваю", "Дождись завершения или нажми Стоп.", "#F9C74F", busy: true);
            return false;
        }

        RefreshApiKeyStatus();
        _playbackStopped = false;
        _floatingButtonWindow?.SetResumeAvailable(false);
        _currentRun = new CancellationTokenSource();
        _currentRunIsSpeech = isSpeech;
        _currentRunIsLiveNarration = isLiveNarration;
        cancellationToken = _currentRun.Token;
        SetBusy(true);
        return true;
    }

    private void FinishRun()
    {
        _currentRun?.Dispose();
        _currentRun = null;
        _playbackStopped = false;
        _currentRunIsSpeech = false;
        _currentRunIsLiveNarration = false;
        _floatingButtonWindow?.SetResumeAvailable(false);
        SetBusy(_isReplacingLatest);
        StartLiveNarrationPump();
    }

    private void StopCurrentRun()
    {
        _floatingButtonWindow?.SetPlaybackPending(false);

        if (_dictationRecorderService.IsRecording)
        {
            _ = StopDictationAsync();
            return;
        }

        if (_isDictationProcessing)
        {
            _dictationRun?.Cancel();
            return;
        }

        if (_latestCaptureRun is not null)
        {
            _latestCaptureRun.Cancel();
            if (_currentRun is null)
            {
                SetStatus("Остановлено", "Поиск нового ответа отменен.", "#F9C74F", busy: false);
                return;
            }
        }

        if (_currentRun is null)
        {
            if (_liveNarrationActive && _liveNarrationQueue.Count > 0)
            {
                StopLiveNarrationQueue();
                return;
            }

            _audioPlaybackService.StopAndCollapse();
            _floatingButtonWindow?.SetPlaybackSnapshot(PlaybackSnapshot.Inactive);
            _floatingButtonWindow?.SetResumeAvailable(false);
            return;
        }

        if (!_currentRunIsSpeech)
        {
            _currentRun.Cancel();
            SetStatus("Остановлено", "Текущее действие прервано.", "#F9C74F", busy: false);
            return;
        }

        if (_currentRunIsLiveNarration)
        {
            StopLiveNarrationQueue();
            return;
        }

        _playbackStopped = true;
        _floatingButtonWindow?.SetResumeAvailable(true);
        _audioPlaybackService.StopAndCollapse();
        _floatingButtonWindow?.SetPlaybackSnapshot(PlaybackSnapshot.Inactive);
        SetBusy(false);
        SetStatus("Остановлено", "Аудио сохранено. Нажми волну, чтобы продолжить.", "#F9C74F", busy: false);
    }

    private void CancelCurrentRun()
    {
        _floatingButtonWindow?.SetPlaybackPending(false);
        _playbackStopped = false;
        _latestCaptureRun?.Cancel();
        _dictationRun?.Cancel();
        _dictationRecorderService.Cancel();
        _currentRun?.Cancel();
        _audioPlaybackService.Cancel();
        _liveNarrationQueue.Clear();
        _floatingButtonWindow?.SetResumeAvailable(false);
    }

    private void EnsureApiKeyReady()
    {
        if (!OpenAiSpeechClient.HasUsableApiKey())
        {
            throw new InvalidOperationException(Tr("KeyMissingDetail"));
        }
    }

    private void SetCopyStatus(string status, string? detail)
    {
        SetStatus(status, detail ?? string.Empty, "#37D0F4", busy: true);
    }

    private void SetReady()
    {
        SetStatus(Tr("Ready"), string.Format(Tr("ReadyDetail"), GetHotkeyDisplay(_appSettings.SpeakLatestHotkey)), "#41D6A1", busy: false);
    }

    private void SetStatus(string status, string detail, string color, bool busy)
    {
        StatusText.Text = status;
        DetailText.Text = detail;
        StatusLight.Fill = (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
        SetBusy(busy);
    }

    private void SetBusy(bool busy)
    {
        SpeakButton.IsEnabled = !busy;
        ClipboardButton.IsEnabled = !busy;
        PreviewVoiceButton.IsEnabled = !busy;
        TranscriptionModelComboBox.IsEnabled = !busy;
        TranscriptionLanguageComboBox.IsEnabled = !busy;
        InsertDictationToggle.IsEnabled = !busy;
        RestoreDictationClipboardToggle.IsEnabled = !busy;
        TestCodexWindowButton.IsEnabled = !busy;
        TestCopyButton.IsEnabled = !busy;
        TestMicrophoneButton.IsEnabled = !busy;
        CheckApiKeyButton.IsEnabled = !busy;
        SaveApiKeyButton.IsEnabled = !busy;
        ProgressBar.IsIndeterminate = busy;
        ProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Hidden;

    }

    private void AudioPlaybackService_PlaybackChanged(object? sender, PlaybackSnapshot snapshot)
    {
        _floatingButtonWindow?.SetPlaybackSnapshot(snapshot);
        if (snapshot.IsActive)
        {
            _floatingButtonWindow?.SetPlaybackPending(false);
            _floatingButtonWindow?.SetResumeAvailable(false);
        }
    }
    private void ApplyAccessibilityNames()
    {
        SetAutomationName(GeneralNavButton, GeneralNavText.Text);
        SetAutomationName(SpeechNavButton, SpeechNavText.Text);
        SetAutomationName(DictationNavButton, DictationNavText.Text);
        SetAutomationName(HotkeysNavButton, HotkeysNavText.Text);
        SetAutomationName(IntegrationNavButton, IntegrationNavText.Text);

        SetAutomationName(InterfaceLanguageComboBox, InterfaceLanguageLabelText.Text, InterfaceLanguageHintText.Text);
        SetAutomationName(FloatingButtonToggle, FloatingButtonLabelText.Text, FloatingButtonHintText.Text);
        SetAutomationName(MinimizeToTrayToggle, MinimizeToTrayLabelText.Text, MinimizeToTrayHintText.Text);
        SetAutomationName(StartWithWindowsToggle, StartWithWindowsLabelText.Text, StartWithWindowsHintText.Text);
        SetAutomationName(RememberFloatingButtonPositionToggle, RememberFloatingPositionLabelText.Text, RememberFloatingPositionHintText.Text);
        SetAutomationName(ResetFloatingPositionButton, ResetFloatingPositionButton.Content?.ToString() ?? string.Empty);

        SetAutomationName(OpenAiApiKeyBox, ApiKeyLabelText.Text);
        SetAutomationName(SaveApiKeyButton, SaveApiKeyButton.Content?.ToString() ?? string.Empty);
        SetAutomationName(CheckApiKeyButton, CheckApiKeyButton.Content?.ToString() ?? string.Empty);
        SetAutomationName(ModelComboBox, ModelLabelText.Text);
        SetAutomationName(VoiceComboBox, VoiceLabelText.Text);
        SetAutomationName(SpeedSlider, SpeedLabelText.Text);
        SetAutomationName(PreviewVoiceButton, PreviewVoiceButton.Content?.ToString() ?? string.Empty);
        SetAutomationName(HidePathsToggle, HidePathsLabelText.Text, HidePathsHintText.Text);
        SetAutomationName(HideCodeBlocksToggle, HideCodeBlocksLabelText.Text, HideCodeBlocksHintText.Text);
        SetAutomationName(HideInlineCodeToggle, HideInlineCodeLabelText.Text, HideInlineCodeHintText.Text);
        SetAutomationName(ShortenLinksToggle, ShortenLinksLabelText.Text, ShortenLinksHintText.Text);
        SetAutomationName(HideSecretsToggle, HideSecretsLabelText.Text, HideSecretsHintText.Text);
        SetAutomationName(ShortenHashesToggle, ShortenHashesLabelText.Text, ShortenHashesHintText.Text);
        SetAutomationName(CollapseStackTracesToggle, CollapseStackTracesLabelText.Text, CollapseStackTracesHintText.Text);
        SetAutomationName(RemoveMarkdownNoiseToggle, RemoveMarkdownNoiseLabelText.Text, RemoveMarkdownNoiseHintText.Text);
        SetAutomationName(CollapseTablesToggle, CollapseTablesLabelText.Text, CollapseTablesHintText.Text);
        SetAutomationName(CollapseStructuredDataToggle, CollapseStructuredDataLabelText.Text, CollapseStructuredDataHintText.Text);
        SetAutomationName(ShortenShellCommandsToggle, ShortenShellCommandsLabelText.Text, ShortenShellCommandsHintText.Text);
        SetAutomationName(HideLongNumbersToggle, HideLongNumbersLabelText.Text, HideLongNumbersHintText.Text);

        SetAutomationName(TranscriptionModelComboBox, TranscriptionModelLabelText.Text, TranscriptionModelHintText.Text);
        SetAutomationName(TranscriptionLanguageComboBox, TranscriptionLanguageLabelText.Text, TranscriptionLanguageHintText.Text);
        SetAutomationName(InsertDictationToggle, InsertDictationLabelText.Text, InsertDictationHintText.Text);
        SetAutomationName(RestoreDictationClipboardToggle, RestoreDictationClipboardLabelText.Text, RestoreDictationClipboardHintText.Text);

        SetAutomationName(SpeakLatestHotkeyButton, SpeakHotkeyLabelText.Text, SpeakHotkeyHintText.Text);
        SetAutomationName(ClipboardHotkeyButton, ClipboardHotkeyLabelText.Text, ClipboardHotkeyHintText.Text);
        SetAutomationName(CodexMicHotkeyButton, CodexMicHotkeyLabelText.Text, CodexMicHotkeyHintText.Text);
        SetAutomationName(SendVoiceHotkeyButton, SendVoiceHotkeyLabelText.Text, SendVoiceHotkeyHintText.Text);
        SetAutomationName(ToggleLiveHotkeyButton, ToggleLiveHotkeyLabelText.Text, ToggleLiveHotkeyHintText.Text);

        SetAutomationName(CodexWindowKeywordsBox, CodexWindowKeywordsLabelText.Text, CodexWindowKeywordsHintText.Text);
        SetAutomationName(TestCodexWindowButton, TestCodexWindowButton.Content?.ToString() ?? string.Empty);
        SetAutomationName(HoverCopyButtonToggle, HoverCopyButtonLabelText.Text, HoverCopyButtonHintText.Text);
        SetAutomationName(RestoreClipboardToggle, RestoreClipboardLabelText.Text, RestoreClipboardHintText.Text);
        SetAutomationName(ClipboardFallbackToggle, ClipboardFallbackLabelText.Text, ClipboardFallbackHintText.Text);
        SetAutomationName(NoksIntegrationToggle, NoksIntegrationLabelText.Text, NoksIntegrationHintText.Text);
        SetAutomationName(LiveNarrationToggle, LiveNarrationLabelText.Text, LiveNarrationHintText.Text);
        SetAutomationName(RetryMicrophoneToggle, RetryMicrophoneLabelText.Text, RetryMicrophoneHintText.Text);
        SetAutomationName(TestCopyButton, TestCopyButton.Content?.ToString() ?? string.Empty, DiagnosticsHintText.Text);
        SetAutomationName(TestMicrophoneButton, TestMicrophoneButton.Content?.ToString() ?? string.Empty, DiagnosticsHintText.Text);
        SetAutomationName(StopButton, StopButton.Content?.ToString() ?? string.Empty);
        SetAutomationName(ClipboardButton, ClipboardButton.Content?.ToString() ?? string.Empty);
        SetAutomationName(SpeakButton, SpeakButton.Content?.ToString() ?? string.Empty);
        SetAutomationName(TrayMinimizeButton, TrayMinimizeButton.Content?.ToString() ?? string.Empty);
    }

    private static void SetAutomationName(FrameworkElement element, string name, string? helpText = null)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            WpfAutomationProperties.SetName(element, name);
        }

        if (!string.IsNullOrWhiteSpace(helpText))
        {
            WpfAutomationProperties.SetHelpText(element, helpText);
        }
    }

    private void RefreshApiKeyStatus()
    {
        if (OpenAiSpeechClient.HasUsableApiKey())
        {
            ApiKeyStateText.Text = Tr("KeyConnected");
            ApiKeyStateText.Foreground = BrushFromHex("#8AF2D2");
            ApiKeyBadge.Background = BrushFromHex("#0E2A28");
            ApiKeyBadge.BorderBrush = BrushFromHex("#1D7A66");
            ApiKeyDot.Fill = BrushFromHex("#41D6A1");
            return;
        }

        ApiKeyStateText.Text = Tr("KeyMissing");
        ApiKeyStateText.Foreground = BrushFromHex("#FFD48A");
        ApiKeyBadge.Background = BrushFromHex("#2A1F0E");
        ApiKeyBadge.BorderBrush = BrushFromHex("#8A6A1D");
        ApiKeyDot.Fill = BrushFromHex("#F9C74F");
    }

    private string GetSelectedVoiceLabel()
    {
        return VoiceComboBox.SelectedItem is VoiceOption option ? option.Label : _settings.Voice;
    }

    private SolidColorBrush BrushFromHex(string color)
    {
        return (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
    }

    private void ShowFromTray()
    {
        if (!IsVisible)
        {
            Show();
        }

        WindowState = WindowState.Normal;
        ForceMainWindowToForeground();
    }

    private void ForceMainWindowToForeground()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            _ = NativeMethods.ShowWindow(handle, NativeMethods.SwRestore);
            var flags = NativeMethods.SwpNoMove
                | NativeMethods.SwpNoSize
                | NativeMethods.SwpNoActivate
                | NativeMethods.SwpNoOwnerZOrder;
            _ = NativeMethods.SetWindowPos(
                handle,
                NativeMethods.HwndTopmost,
                0,
                0,
                0,
                0,
                flags);
            _ = NativeMethods.SetWindowPos(
                handle,
                NativeMethods.HwndNotTopmost,
                0,
                0,
                0,
                0,
                flags);
            _ = NativeMethods.SetForegroundWindow(handle);
        }

        Activate();
        Focus();

        _diagnosticsLog.Info(
            "Main window activation",
            $"handle={handle}, visible={handle != IntPtr.Zero && NativeMethods.IsWindowVisible(handle)}, state={WindowState}");
    }

    internal void ShowFromExternalLaunch()
    {
        _diagnosticsLog.Info("Single-instance activation", "external launch requested");
        ShowFromTray();
    }

    private void ShowFloatingButton()
    {
        if (!_appSettings.ShowFloatingButton || _floatingButtonWindow is not null)
        {
            return;
        }

        _floatingButtonWindow = new FloatingButtonWindow(
            () => _ = StartVoiceInputOrWhileStoppedAsync(),
            ResumeSavedPlayback,
            () => _ = SpeakLatestAnswerAsync("floating-speaker"),
            () => _ = SpeakClipboardFromFloatingAsync(),
            NavigatePreviousSpeech,
            NavigateNextSpeech,
            _audioPlaybackService.TogglePause,
            _audioPlaybackService.Seek,
            StopCurrentRun,
            () => ToggleLiveNarration("floating-indicator"),
            _appSettings,
            _codexWindowFinder,
            SaveFloatingButtonPosition);
        _floatingButtonWindow.SetPlaybackSnapshot(_audioPlaybackService.CurrentSnapshot);
        _floatingButtonWindow.SetResumeAvailable(_playbackStopped && _currentRun is not null);
        _floatingButtonWindow.SetDictationState(_dictationRecorderService.IsRecording, _isDictationProcessing);
        _floatingButtonWindow.SetLiveNarrationState(
            _appSettings.EnableCodexLiveNarration,
            _liveNarrationActive);
        UpdateFloatingNavigationState();
        ApplyFloatingButtonLocalization();
        _floatingButtonWindow.Show();
    }

    private void SaveFloatingButtonPosition(double left, double top)
    {
        if (!_appSettings.RememberFloatingButtonPosition)
        {
            return;
        }

        _appSettings.FloatingButtonLeft = left;
        _appSettings.FloatingButtonTop = top;
        _appSettingsStore.Save(_appSettings);
    }

    private void RestartFloatingButtonIfVisible()
    {
        if (_floatingButtonWindow is null)
        {
            return;
        }

        _floatingButtonWindow.Close();
        _floatingButtonWindow = null;
        ShowFloatingButton();
    }

    private bool IsStartWithWindowsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryPath, writable: false);
        return key?.GetValue(StartupAppName) is string value && !string.IsNullOrWhiteSpace(value);
    }

    private void SetStartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(StartupRegistryPath, writable: true);
        if (key is null)
        {
            throw new InvalidOperationException("Не удалось открыть настройки автозапуска Windows.");
        }

        if (!enabled)
        {
            key.DeleteValue(StartupAppName, throwOnMissingValue: false);
            return;
        }

        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new InvalidOperationException("Не удалось определить путь к VoiceButton.exe.");
        }

        key.SetValue(StartupAppName, "\"" + executablePath + "\"");
    }

    private void DisposeApplicationShell()
    {
        _memoryGuardTimer.Stop();
        _dictationRun?.Cancel();
        _dictationRecorderService.Dispose();
        _liveNarrationMonitor.Dispose();
        _floatingButtonWindow?.Close();
        _floatingButtonWindow = null;
        _hotkeyService.Dispose();
        _trayIconService?.Dispose();
    }

    private void ExitApplication()
    {
        _exitRequested = true;
        CancelCurrentRun();
        _floatingButtonWindow?.Close();
        _floatingButtonWindow = null;
        Close();
    }

    private sealed record LocalizedOption(string Id, string Label);

    private sealed record LiveNarrationQueueItem(string SessionId, int Index, string Text);

    private readonly record struct LiveNarrationParagraphSignature(string Text);
}
