using System.IO;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;
using InterviewPilot.Models;
using InterviewPilot.Services;
using Microsoft.Win32;

namespace InterviewPilot;

public partial class MainWindow : Window
{
    private readonly SettingsStore _settingsStore = new();
    private readonly ProfileStore _profileStore = new();
    private readonly LlmService _llm = new();
    private readonly TextToSpeechService _tts = new();
    private readonly AnswerService _answers;
    private readonly ConversationController _controller;
    private TeleprompterWindow? _teleprompter;
    private Forms.NotifyIcon? _trayIcon;
    private HwndSource? _hotkeySource;
    private bool _hotkeyRegistered;
    private const int TeleprompterHotkeyId = 0x4143;
    private const int WmHotkey = 0x0312;
    private const uint ModControl = 0x0002, ModShift = 0x0004, ModNoRepeat = 0x4000;

    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private const uint WdaExcludeFromCapture = 0x11;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
    private readonly ObservableCollection<SupportProfile> _profiles = new();
    private readonly ObservableCollection<AudioDeviceOption> _devices = new();
    private readonly ObservableCollection<VoiceOption> _voices = new();
    private readonly ObservableCollection<TranscriptEntry> _transcript = new();
    private TranscriptEntry? _streamingEntry;

    private AppSettings _settings = new();
    private ReplyPlaybackService? _testPlayback;
    private string _testPlaybackDeviceId = string.Empty;
    private CancellationTokenSource? _testCts;
    private CancellationTokenSource? _previewCts;
    private LocalAudioBridge? _audioBridge;
    private SupportProfile? _editingProfile;
    private bool _loadingDevices;
    private bool _loadingProfile;
    private bool _loadingVoice;
    private bool _loadingAiSettings;
    private string _aiFormProvider = LlmService.Gemini;
    private bool _profileDirty;
    private bool _initialized;
    private bool _starting;
    private bool _listening;

    public MainWindow()
    {
        InitializeComponent();

        _answers = new AnswerService(_llm);
        _controller = new ConversationController(Dispatcher, _tts, _answers);

        _controller.StatusChanged += OnStatusChanged;
        _controller.TranscriptAdded += OnTranscriptAdded;
        _controller.AnswerStarted += OnAnswerStarted;
        _controller.AnswerUpdated += OnAnswerUpdated;
        _controller.AnswerError += OnAnswerError;
        _controller.PartialTranscriptChanged += OnPartialTranscriptChanged;
        _controller.LevelChanged += OnLevelChanged;
        _controller.SessionEnded += OnSessionEnded;
        _controller.ReplyAudioReady += OnReplyAudioReady;
        _controller.ReplyStopped += OnReplyAudioStopped;
        _controller.GreetingCancelled += OnReplyAudioStopped;

        ProfilesList.ItemsSource = _profiles;
        CaptureCombo.ItemsSource = _devices;
        ReplyCombo.ItemsSource = _devices;
        TestOutputCombo.ItemsSource = _devices;
        VoiceCombo.ItemsSource = _voices;
        TranscriptList.ItemsSource = _transcript;

        Loaded += MainWindow_Loaded;
        SourceInitialized += MainWindow_SourceInitialized;
        StateChanged += MainWindow_StateChanged;
        InitializeTray();
    }

    private void InitializeTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open InterviewPilot", null, (_, _) => RestoreMainWindow());
        menu.Items.Add("Show / hide teleprompter", null, (_, _) => ToggleTeleprompter());
        menu.Items.Add("Exit", null, (_, _) => { RestoreMainWindow(); Close(); });
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "InterviewPilot",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreMainWindow();
        try
        {
            // The icon is embedded in the assembly, so it also works in the single-file release.
            var iconStream = Application.GetResourceStream(new Uri("Assets/InterviewPilot.ico", UriKind.Relative))?.Stream;
            if (iconStream is not null)
            {
                using (iconStream) _trayIcon.Icon = new System.Drawing.Icon(iconStream);
            }
        }
        catch
        {
            // Keep the default tray icon if the icon cannot be loaded.
        }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        ApplyRoundedCorners(hwnd);
        ApplyCaptureProtection(hwnd);
        _hotkeySource = HwndSource.FromHwnd(hwnd);
        if (_hotkeySource is null) return;
        _hotkeySource.AddHook(HandleHotkey);
        _hotkeyRegistered = RegisterHotKey(_hotkeySource.Handle, TeleprompterHotkeyId,
            ModControl | ModShift | ModNoRepeat, (uint)System.Windows.Input.KeyInterop.VirtualKeyFromKey(System.Windows.Input.Key.S));
        if (!_hotkeyRegistered)
            MessageBox.Show(this, "Ctrl+Shift+S is already in use or could not be registered. Use Show teleprompter or the tray menu instead.",
                "Shortcut unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ApplyCaptureProtection(IntPtr hwnd)
    {
        // Same protection as the teleprompter: hide this window from screen capture and screen share.
        string? problem = null;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            problem = "Capture exclusion requires Windows 10 version 2004 or later.";
        else if (!SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture))
            problem = $"Windows could not enable capture exclusion (error {Marshal.GetLastWin32Error()}).";

        if (problem is not null)
            Dispatcher.BeginInvoke(() => MessageBox.Show(this, problem + " The main window may appear in recordings and screen shares.",
                "Capture protection unavailable", MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    private static void ApplyRoundedCorners(IntPtr hwnd)
    {
        // Windows 11 rounds the window corners; older Windows ignores this silently.
        try
        {
            var preference = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        }
        catch
        {
        }
    }

    private IntPtr HandleHotkey(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam.ToInt32() == TeleprompterHotkeyId)
        {
            ToggleTeleprompter();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized) Hide();
    }

    internal void RestoreMainWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ToggleTeleprompter()
    {
        if (_teleprompter is { IsVisible: true, WindowState: not WindowState.Minimized })
            _teleprompter.Hide();
        else
            ShowTeleprompter();
    }

    private void OnReplyAudioReady(byte[] wav)
    {
        try { _audioBridge?.Publish(wav); } catch { }
    }

    private void OnReplyAudioStopped()
    {
        try { _audioBridge?.Stop(); } catch { }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;

        try
        {
            AppPaths.EnsureCreated();
            _settings = _settingsStore.Load();
            _llm.Configure(_settings);
            _settings.AiProvider = _llm.ProviderId;
            SpeechCredentials.Configure(_settings.AzureSpeechKey, _settings.AzureSpeechRegion);
            _profileStore.LoadOrSeed();

            _profiles.Clear();
            foreach (var profile in _profileStore.Profiles) _profiles.Add(profile);

            LoadDevices();
            SetVoices(TextToSpeechService.GetFallbackVoices());

            try
            {
                _audioBridge = new LocalAudioBridge();
                _audioBridge.Start();
                MicBridgeHintText.Text = "Mic bridge running at http://127.0.0.1:17800.";
            }
            catch (Exception ex)
            {
                MicBridgeHintText.Text = $"Mic bridge unavailable: {ex.Message}";
            }

            var active = _profileStore.GetActive(_settings.ActiveProfileId);
            _settings.ActiveProfileId = active.Id;

            _loadingProfile = true;
            ProfilesList.SelectedItem = active;
            _loadingProfile = false;
            LoadProfileEditor(active, resetTestQuestion: true);

            RateSlider.Value = Math.Clamp(_settings.SpeakingRate, RateSlider.Minimum, RateSlider.Maximum);
            RateValueText.Text = $"{RateSlider.Value:0.00}×";
            TurnDelaySlider.Value = Math.Clamp(_settings.TurnDelayMs / 1000.0, TurnDelaySlider.Minimum, TurnDelaySlider.Maximum);
            TurnDelayValueText.Text = $"{TurnDelaySlider.Value:0.0} s";

            _settings.MuteReply = true;
            _controller.SetMuted(true);
            UpdateMuteButton();

            _initialized = true;
            UpdateActiveProfileLabel();
            UpdateDeviceModeHint();
            UpdateTestRouteWarning();
            LoadAiSettingsUi(_settings.AiProvider);
            LoadSpeechSettingsUi();
            UpdateCredentialsUi();
            UpdateUiForSession(false);
            SetStatus(AssistantStatus.Idle, "Ready. Choose devices, then start listening.");
            _settingsStore.Save(_settings);

            await LoadIndianEnglishVoicesAsync();
        }
        catch (Exception ex)
        {
            SetStatus(AssistantStatus.Error, ex.Message);
            MessageBox.Show(this, $"InterviewPilot could not finish starting up:\n\n{ex.Message}",
                "Startup error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---------------------------------------------------------------- devices

    private void LoadDevices()
    {
        var previousCapture = (CaptureCombo.SelectedItem as AudioDeviceOption)?.Id ?? _settings.CaptureDeviceId;
        var previousReply = (ReplyCombo.SelectedItem as AudioDeviceOption)?.Id ?? _settings.ReplyDeviceId;
        var previousTest = (TestOutputCombo.SelectedItem as AudioDeviceOption)?.Id ?? _settings.TestOutputDeviceId;

        var devices = AudioDeviceService.GetRenderDevices();
        _loadingDevices = true;
        try
        {
            _devices.Clear();
            foreach (var device in devices) _devices.Add(device);

            var fallback = _devices.FirstOrDefault(d => d.IsDefault) ?? _devices.FirstOrDefault();

            CaptureCombo.SelectedItem =
                _devices.FirstOrDefault(d => d.Id == previousCapture) ?? fallback;
            ReplyCombo.SelectedItem =
                _devices.FirstOrDefault(d => d.Id == previousReply) ?? fallback;
            TestOutputCombo.SelectedItem =
                _devices.FirstOrDefault(d => d.Id == previousTest) ?? fallback;

            _settings.CaptureDeviceId = (CaptureCombo.SelectedItem as AudioDeviceOption)?.Id ?? string.Empty;
            _settings.ReplyDeviceId = (ReplyCombo.SelectedItem as AudioDeviceOption)?.Id ?? string.Empty;
            _settings.TestOutputDeviceId = (TestOutputCombo.SelectedItem as AudioDeviceOption)?.Id ?? string.Empty;
        }
        finally
        {
            _loadingDevices = false;
        }

        try { _settingsStore.Save(_settings); } catch { }
        UpdateDeviceModeHint();
        UpdateTestRouteWarning();
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_listening) return;
        LoadDevices();
        SetStatus(AssistantStatus.Idle, $"{_devices.Count} playback device(s) found.");
    }

    private void CaptureCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingDevices || !_initialized) return;
        if (CaptureCombo.SelectedItem is not AudioDeviceOption device) return;
        _settings.CaptureDeviceId = device.Id;
        TrySaveSettings();
        UpdateDeviceModeHint();
    }

    private void ReplyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingDevices || !_initialized) return;
        if (ReplyCombo.SelectedItem is not AudioDeviceOption device) return;
        _settings.ReplyDeviceId = device.Id;
        TrySaveSettings();
        UpdateDeviceModeHint();
        UpdateTestRouteWarning();
    }

    private void UpdateDeviceModeHint()
    {
        var capture = CaptureCombo.SelectedItem as AudioDeviceOption;
        var reply = ReplyCombo.SelectedItem as AudioDeviceOption;
        RoutingSummaryText.Text = capture is null || reply is null
            ? "No playback devices found"
            : $"{capture.Name}  →  {reply.Name}";

        if (capture is null || reply is null)
        {
            DeviceModeBorder.Background = (Brush)FindResource("SoftDanger");
            DeviceModeText.Foreground = (Brush)FindResource("Danger");
            DeviceModeText.Text = "No active playback devices were found. Connect headphones or speakers, then refresh.";
            return;
        }

        if (string.Equals(capture.Id, reply.Id, StringComparison.OrdinalIgnoreCase))
        {
            DeviceModeBorder.Background = (Brush)FindResource("SoftWarning");
            DeviceModeText.Foreground = new SolidColorBrush(Color.FromRgb(0xB5, 0x47, 0x08));
            DeviceModeText.Text =
                $"Local guard: capture and reply both use \"{capture.Name}\". Recognition pauses while the assistant speaks so it cannot hear its own voice. " +
                "Use headphones on a different endpoint, or a virtual cable, if you need interruption detection.";
            return;
        }

        var isCable = IsVirtualCable(reply.Name);
        DeviceModeBorder.Background = (Brush)FindResource("SoftAccent");
        DeviceModeText.Foreground = (Brush)FindResource("AccentDark");

        DeviceModeText.Text = isCable
            ? $"Virtual-cable reply selected (\"{reply.Name}\"). In the website call, choose the cable's recording endpoint, for example \"CABLE Output\", as the microphone. " +
              $"Keep capture on the browser's real output (\"{capture.Name}\"), not on the cable, so the assistant never hears its own reply."
            : $"Separate endpoints: capturing \"{capture.Name}\", replying through \"{reply.Name}\". Loopback captures all audio played on the capture device.";
    }

    private void UpdateTestRouteWarning()
    {
        var test = TestOutputCombo.SelectedItem as AudioDeviceOption;
        var reply = ReplyCombo.SelectedItem as AudioDeviceOption;

        var risky = test is not null && reply is not null
                    && string.Equals(test.Id, reply.Id, StringComparison.OrdinalIgnoreCase)
                    && (_listening || IsVirtualCable(reply.Name));

        TestRouteWarning.Visibility = risky ? Visibility.Visible : Visibility.Collapsed;
        TestRouteWarning.Text =
            "This test output is also the live reply device. Test audio could enter the call. Pick headphones or speakers for tests.";
    }

    private static bool IsVirtualCable(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.Contains("cable")
               || lower.Contains("vb-audio")
               || lower.Contains("voicemeeter")
               || lower.Contains("virtual audio");
    }

    // ---------------------------------------------------------------- profiles

    private void LoadProfileEditor(SupportProfile profile, bool resetTestQuestion)
    {
        _editingProfile = profile;
        _loadingProfile = true;
        try
        {
            ProfileNameBox.Text = profile.Name;
            GreetingBox.Text = profile.Greeting;
            InstructionsBox.Text = profile.Instructions;
            FaqFolderBox.Text = profile.FaqFolder;
            if (resetTestQuestion) TestQuestionBox.Text = SampleQuestionFor(profile);
            _profileDirty = false;
            UnsavedText.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _loadingProfile = false;
        }

        UpdateActiveProfileLabel();
    }

    private void ProfilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProfile || !_initialized) return;
        if (ProfilesList.SelectedItem is not SupportProfile selected) return;

        if (_profileDirty && _editingProfile is not null && !ReferenceEquals(selected, _editingProfile))
        {
            var result = MessageBox.Show(this,
                $"Save your changes to “{_editingProfile.Name}” before switching profiles?",
                "Unsaved profile changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

            if (result == MessageBoxResult.Cancel)
            {
                SelectProfileWithoutEvent(_editingProfile);
                return;
            }

            if (result == MessageBoxResult.Yes && !ApplyAndSaveProfile())
            {
                SelectProfileWithoutEvent(_editingProfile);
                return;
            }
        }

        _settings.ActiveProfileId = selected.Id;
        TrySaveSettings();
        LoadProfileEditor(selected, resetTestQuestion: true);
        ProfileHintText.Text = "This AI profile will guide answers in the next session.";
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, MainTabs)) return;
        if (MainTabs.SelectedIndex != 1) return;

        // Opening AI Settings should always start at the top. WPF can otherwise scroll
        // the pane to the selected profile when the tab's content is realized.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (SettingsScroll.VerticalOffset > 0) SettingsScroll.ScrollToTop();
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void SettingsScroll_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        // The profile list manages its own scrolling. Letting its bring-into-view
        // requests bubble up makes the whole settings pane jump and hides the headings.
        if (e.TargetObject is DependencyObject target && IsInsideProfilesList(target))
        {
            e.Handled = true;
        }
    }

    private bool IsInsideProfilesList(DependencyObject node)
    {
        for (DependencyObject? current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ProfilesList)) return true;
            if (current is Window) break;
        }

        return false;
    }

    private void SelectProfileWithoutEvent(SupportProfile profile)
    {
        _loadingProfile = true;
        try
        {
            ProfilesList.SelectedItem = profile;
        }
        finally
        {
            _loadingProfile = false;
        }
    }

    private void ProfileEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingProfile || !_initialized || _editingProfile is null) return;
        _profileDirty = true;
        UnsavedText.Visibility = Visibility.Visible;
        ProfileHintText.Text = "Unsaved changes — save the profile before starting a session to use them.";
    }

    private void SaveProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (ApplyAndSaveProfile())
        {
            ProfileHintText.Text = "Profile saved. Changes apply when the next session starts.";
            UnsavedText.Visibility = Visibility.Collapsed;
        }
    }

    private bool ApplyAndSaveProfile()
    {
        if (_editingProfile is null) return false;

        var name = ProfileNameBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "Give the profile a name before saving.", "Profile name required",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (_profileStore.Profiles.Any(p =>
                p.Id != _editingProfile.Id
                && string.Equals(p.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "Another profile already uses that name. Choose a different name.",
                "Duplicate profile name", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        _editingProfile.Name = name;
        _editingProfile.Greeting = GreetingBox.Text;
        _editingProfile.Instructions = InstructionsBox.Text;

        try
        {
            _profileStore.Save();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"The profile could not be saved:\n\n{ex.Message}",
                "Save failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }

        _profileDirty = false;
        UnsavedText.Visibility = Visibility.Collapsed;
        ProfilesList.Items.Refresh();
        UpdateActiveProfileLabel();
        return true;
    }

    private bool ConfirmDiscardOrSave()
    {
        if (!_profileDirty) return true;

        var result = MessageBox.Show(this,
            $"Save your changes to “{_editingProfile?.Name ?? "this profile"}”?",
            "Unsaved profile changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        return result switch
        {
            MessageBoxResult.Yes => ApplyAndSaveProfile(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private void NewProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardOrSave()) return;

        var profile = _profileStore.CreateCustom();
        _profiles.Add(profile);
        _settings.ActiveProfileId = profile.Id;
        TrySaveSettings();
        SelectProfileWithoutEvent(profile);
        LoadProfileEditor(profile, resetTestQuestion: true);
        ProfileHintText.Text = "New custom profile created. Edit its instructions, then save.";
    }

    private void DuplicateProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editingProfile is null) return;
        if (!ConfirmDiscardOrSave()) return;

        try
        {
            var copy = _profileStore.Duplicate(_editingProfile);
            _profiles.Add(copy);
            _settings.ActiveProfileId = copy.Id;
            TrySaveSettings();
            SelectProfileWithoutEvent(copy);
            LoadProfileEditor(copy, resetTestQuestion: true);
            ProfileHintText.Text = "Profile duplicated. Changes apply when the next session starts.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"The profile could not be duplicated:\n\n{ex.Message}",
                "Duplicate failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RestoreProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editingProfile is null) return;

        var result = MessageBox.Show(this,
            $"Restore “{_editingProfile.Name}” to its starter instructions and greeting?",
            "Restore defaults", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        try
        {
            _profileStore.RestoreDefaults(_editingProfile);
            ProfilesList.Items.Refresh();
            LoadProfileEditor(_editingProfile, resetTestQuestion: false);
            ProfileHintText.Text = "Starter defaults restored. Changes apply when the next session starts.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Defaults could not be restored:\n\n{ex.Message}",
                "Restore failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BrowseFaqButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the Markdown FAQ folder",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(FaqFolderBox.Text) && Directory.Exists(FaqFolderBox.Text))
        {
            dialog.InitialDirectory = FaqFolderBox.Text;
        }

        if (dialog.ShowDialog(this) == true)
        {
            FaqFolderBox.Text = dialog.FolderName;
        }
    }

    private void OpenFaqButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = FaqFolderBox.Text.Trim();
        if (folder.Length == 0 || !Directory.Exists(folder))
        {
            MessageBox.Show(this, "The FAQ folder does not exist yet. Save the profile to create it, or choose an existing folder.",
                "FAQ folder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open folder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------------------------------------------------------------- AI provider settings

    private void LoadAiSettingsUi(string provider)
    {
        _loadingAiSettings = true;
        try
        {
            _aiFormProvider = LlmService.NormalizeProvider(provider);
            ProviderCombo.SelectedValue = _aiFormProvider;
            var (key, baseUrl, model) = GetAiForm(_aiFormProvider);
            SetAiKeyInput(key);
            AiBaseUrlBox.Text = baseUrl;
            ModelCombo.ItemsSource = new[] { string.IsNullOrWhiteSpace(model) ? LlmService.DefaultModel(_aiFormProvider) : model };
            ModelCombo.Text = string.IsNullOrWhiteSpace(model) ? LlmService.DefaultModel(_aiFormProvider) : model;
            AiSettingsHintText.Text = $"Active provider: {LlmService.ProviderDisplayName(_aiFormProvider)}. Click Load models to fetch available models.";
        }
        finally
        {
            _loadingAiSettings = false;
        }
    }

    private (string Key, string BaseUrl, string Model) GetAiForm(string provider)
    {
        return LlmService.NormalizeProvider(provider) switch
        {
            LlmService.OpenAi => (_settings.OpenAiApiKey, _settings.OpenAiBaseUrl, _settings.OpenAiModel),
            LlmService.Claude => (_settings.ClaudeApiKey, _settings.ClaudeBaseUrl, _settings.ClaudeModel),
            _ => (_settings.GeminiApiKey, _settings.GeminiBaseUrl, _settings.GeminiModel)
        };
    }

    private void StoreAiForm(string provider)
    {
        var key = GetAiKeyInput().Trim();
        var baseUrl = AiBaseUrlBox.Text.Trim();
        var model = (ModelCombo.Text ?? string.Empty).Trim();
        switch (LlmService.NormalizeProvider(provider))
        {
            case LlmService.OpenAi:
                _settings.OpenAiApiKey = key;
                _settings.OpenAiBaseUrl = baseUrl;
                _settings.OpenAiModel = model;
                break;
            case LlmService.Claude:
                _settings.ClaudeApiKey = key;
                _settings.ClaudeBaseUrl = baseUrl;
                _settings.ClaudeModel = model;
                break;
            default:
                _settings.GeminiApiKey = key;
                _settings.GeminiBaseUrl = baseUrl;
                _settings.GeminiModel = model;
                break;
        }
    }

    private bool ApplyAiSettings(bool showHint)
    {
        if (_loadingAiSettings) return _llm.IsConfigured;
        StoreAiForm(_aiFormProvider);
        _settings.AiProvider = _aiFormProvider;
        _llm.Configure(_settings);
        TrySaveSettings();
        UpdateCredentialsUi();
        if (showHint)
        {
            AiSettingsHintText.Text = _llm.IsConfigured
                ? $"Saved. Active AI provider: {_llm.Provider} ({_llm.Model})."
                : $"Saved, but the API key for {LlmService.ProviderDisplayName(_aiFormProvider)} is empty.";
        }

        return _llm.IsConfigured;
    }

    private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingAiSettings || !_initialized) return;
        if (ProviderCombo.SelectedValue is not string provider) return;
        StoreAiForm(_aiFormProvider);
        LoadAiSettingsUi(provider);
        ApplyAiSettings(showHint: true);
        AiSettingsHintText.Text = $"Provider set to {LlmService.ProviderDisplayName(_aiFormProvider)}. Enter its API key and click Save AI settings.";
    }

    private void SaveAiSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyAiSettings(showHint: true);
    }

    private async void LoadModelsButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = _aiFormProvider;
        var key = GetAiKeyInput().Trim();
        var baseUrl = AiBaseUrlBox.Text.Trim();

        LoadModelsButton.IsEnabled = false;
        AiSettingsHintText.Text = $"Loading models for {LlmService.ProviderDisplayName(provider)}…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var models = await LlmService.GetModelsAsync(provider, key, baseUrl, cts.Token);
            var current = (ModelCombo.Text ?? string.Empty).Trim();
            ModelCombo.ItemsSource = models;
            ModelCombo.Text = current.Length > 0 ? current : models.FirstOrDefault() ?? LlmService.DefaultModel(provider);
            AiSettingsHintText.Text = models.Count > 0
                ? $"{models.Count} model(s) found. Pick one, then click Save AI settings."
                : "No models were returned. Type a model name manually.";
        }
        catch (OperationCanceledException)
        {
            AiSettingsHintText.Text = "Loading models timed out.";
        }
        catch (Exception ex)
        {
            AiSettingsHintText.Text = $"Could not load models: {ex.Message}";
        }
        finally
        {
            LoadModelsButton.IsEnabled = true;
        }
    }

    private void LoadSpeechSettingsUi()
    {
        AzureKeyBox.Password = _settings.AzureSpeechKey;
        AzureRegionBox.Text = _settings.AzureSpeechRegion;
        SpeechSettingsHintText.Text = SpeechCredentials.IsConfigured
            ? $"Azure Speech is configured in region \"{SpeechCredentials.Region}\"."
            : "Azure Speech is not configured.";
    }

    private void SaveSpeechSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.AzureSpeechKey = AzureKeyBox.Password.Trim();
        _settings.AzureSpeechRegion = AzureRegionBox.Text.Trim();
        SpeechCredentials.Configure(_settings.AzureSpeechKey, _settings.AzureSpeechRegion);
        TrySaveSettings();
        UpdateCredentialsUi();
        SpeechSettingsHintText.Text = SpeechCredentials.IsConfigured
            ? $"Saved. Azure Speech region: {SpeechCredentials.Region}."
            : "Saved, but the speech key or region is empty.";
        _ = LoadIndianEnglishVoicesAsync();
    }

    // ---------------------------------------------------------------- voices

    private async Task LoadIndianEnglishVoicesAsync()
    {
        if (!SpeechCredentials.IsConfigured)
        {
            VoiceHintText.Text =
                "Azure Speech is not configured, so this built-in en-IN list is shown. Enter the key and region in AI Settings and save.";
            return;
        }

        VoiceHintText.Text = "Loading supported Indian English voices from Azure…";
        var voices = await _tts.GetIndianEnglishVoicesAsync();
        SetVoices(voices);
        VoiceHintText.Text = voices.Count > 0
            ? $"{voices.Count} Indian English voice(s) available. Default is Neerja (en-IN)."
            : "No en-IN voices were returned; the built-in list is in use.";
    }

    private void SetVoices(IReadOnlyList<VoiceOption> voices)
    {
        _loadingVoice = true;
        try
        {
            _voices.Clear();
            foreach (var voice in voices) _voices.Add(voice);

            var selected = _voices.FirstOrDefault(v => v.ShortName == _settings.VoiceName)
                           ?? _voices.FirstOrDefault();
            VoiceCombo.SelectedItem = selected;

            if (selected is not null && selected.ShortName != _settings.VoiceName)
            {
                _settings.VoiceName = selected.ShortName;
                TrySaveSettings();
            }
        }
        finally
        {
            _loadingVoice = false;
        }
    }

    private VoiceOption? SelectedVoice => VoiceCombo.SelectedItem as VoiceOption;

    private void VoiceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingVoice || !_initialized) return;
        if (VoiceCombo.SelectedItem is not VoiceOption voice) return;
        _settings.VoiceName = voice.ShortName;
        TrySaveSettings();
    }

    private void RateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (RateValueText is null) return;
        RateValueText.Text = $"{e.NewValue:0.00}×";
        if (!_initialized) return;

        _settings.SpeakingRate = Math.Round(e.NewValue, 2);
        TrySaveSettings();
    }

    private void TurnDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TurnDelayValueText is null) return;
        TurnDelayValueText.Text = $"{e.NewValue:0.0} s";
        if (!_initialized) return;

        _settings.TurnDelayMs = (int)Math.Round(e.NewValue * 1000);
        _controller.SetTurnDelayMs(_settings.TurnDelayMs);
        TrySaveSettings();
    }

    private void TestOutputCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingDevices || !_initialized) return;
        if (TestOutputCombo.SelectedItem is not AudioDeviceOption device) return;

        _settings.TestOutputDeviceId = device.Id;
        TrySaveSettings();

        _testCts?.Cancel();
        _previewCts?.Cancel();
        if (_testPlayback is not null && _testPlaybackDeviceId != device.Id)
        {
            try { _testPlayback.Dispose(); } catch { }
            _testPlayback = null;
        }

        UpdateTestRouteWarning();
    }

    private async void PreviewVoiceButton_Click(object sender, RoutedEventArgs e)
    {
        if (!SpeechCredentials.IsConfigured)
        {
            MessageBox.Show(this,
                "Azure Speech is not configured. Open AI Settings, enter the speech key and region, then save to preview voices.",
                "Azure Speech not configured", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var voice = SelectedVoice;
        if (voice is null)
        {
            MessageBox.Show(this, "Select a voice first.", "Voice", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _previewCts?.Cancel();
        _testCts?.Cancel();
        var cts = new CancellationTokenSource();
        _previewCts = cts;

        PreviewVoiceButton.IsEnabled = false;
        VoiceHintText.Text = "Synthesizing preview…";

        try
        {
            var playback = EnsureTestPlayback();
            playback.StopAndClear();

            var wav = await _tts.SynthesizeAsync(
                "Hello, I am your Indian English support assistant. This is how I will sound on the call.",
                voice.ShortName,
                RateSlider.Value,
                cts.Token);

            if (cts.IsCancellationRequested) return;

            _audioBridge?.Publish(wav);
            playback.Enqueue(wav);
            VoiceHintText.Text = $"Preview playing on {playback.DeviceName}.";
            await playback.WaitForIdleAsync(cts.Token);
            if (!cts.IsCancellationRequested)
            {
                VoiceHintText.Text = $"Preview finished on {playback.DeviceName}.";
            }
        }
        catch (OperationCanceledException)
        {
            VoiceHintText.Text = "Preview cancelled.";
        }
        catch (Exception ex)
        {
            VoiceHintText.Text = $"Preview failed: {ex.Message}";
        }
        finally
        {
            PreviewVoiceButton.IsEnabled = true;
            if (ReferenceEquals(_previewCts, cts)) _previewCts = null;
        }
    }

    private ReplyPlaybackService EnsureTestPlayback()
    {
        var device = TestOutputCombo.SelectedItem as AudioDeviceOption
                     ?? throw new InvalidOperationException("Select a test output device in AI Settings.");

        if (_testPlayback is not null && _testPlaybackDeviceId == device.Id) return _testPlayback;

        try { _testPlayback?.Dispose(); } catch { }
        _testPlayback = new ReplyPlaybackService(device.Id, device.Name);
        _testPlaybackDeviceId = device.Id;
        _testPlayback.PlaybackError += message =>
            Dispatcher.BeginInvoke(() => TestStatusText.Text = message);
        return _testPlayback;
    }

    // ---------------------------------------------------------------- test reply

    private async void SpeakTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized) ApplyAiSettings(showHint: false);
        _testCts?.Cancel();
        _previewCts?.Cancel();

        var cts = new CancellationTokenSource();
        _testCts = cts;

        var question = TestQuestionBox.Text.Trim();
        if (question.Length == 0)
        {
            TestStatusText.Text = "Type a sample customer question first.";
            return;
        }

        var profile = BuildProfileFromEditor();
        ShowTeleprompter();
        _teleprompter?.BeginAnswer(question);
        var voice = SelectedVoice?.ShortName ?? _settings.VoiceName;
        var voiceAvailable = SpeechCredentials.IsConfigured;
        ReplyPlaybackService? playback = null;

        if (voiceAvailable)
        {
            try
            {
                playback = EnsureTestPlayback();
                playback.StopAndClear();
            }
            catch (Exception ex)
            {
                TestStatusText.Text = $"Test output unavailable: {ex.Message}";
                return;
            }
        }
        else
        {
            TestStatusText.Text = "Generating text only — Azure Speech is not configured, so no audio will play.";
        }

        SpeakTestButton.IsEnabled = false;
        TestLoadingBar.Visibility = Visibility.Visible;
        TestAnswerBox.Text = string.Empty;
        var answer = new System.Text.StringBuilder();
        var streamedAnswer = new System.Text.StringBuilder();
        var answerTruncated = false;

        try
        {
            await foreach (var sentence in _answers.GenerateSentencesAsync(question, profile, cts.Token, delta =>
            {
                streamedAnswer.Append(delta);
                var current = streamedAnswer.ToString();
                void UpdateText()
                {
                    if (!cts.IsCancellationRequested && ReferenceEquals(_testCts, cts))
                    {
                        TestAnswerBox.Text = current;
                        _teleprompter?.SetAnswer(current);
                    }
                }
                if (Dispatcher.CheckAccess()) UpdateText();
                else Dispatcher.BeginInvoke(UpdateText);
            }, () => answerTruncated = true))
            {
                if (cts.IsCancellationRequested) break;

                if (answer.Length > 0) answer.Append(' ');
                answer.Append(sentence);

                if (!voiceAvailable) continue;

                var wav = await _tts.SynthesizeAsync(sentence, voice, RateSlider.Value, cts.Token);
                if (cts.IsCancellationRequested) break;

                _audioBridge?.Publish(wav);
                playback!.Enqueue(wav);
                TestStatusText.Text = $"Speaking the test reply on {playback.DeviceName}…";
            }

            if (voiceAvailable && playback is not null && !cts.IsCancellationRequested)
            {
                await playback.WaitForIdleAsync(cts.Token);
            }

            if (!cts.IsCancellationRequested)
            {
                var finalText = streamedAnswer.ToString();
                if (answerTruncated) finalText += "\n\n[Answer ended early. Please ask again or use a more focused question.]";
                TestAnswerBox.Text = finalText;
                _teleprompter?.SetAnswer(finalText);
                TestStatusText.Text = answerTruncated ? "The answer ended before the AI confirmed it was complete." : voiceAvailable
                    ? $"Test reply finished on {playback?.DeviceName}."
                    : "Test answer generated. Set Azure Speech credentials to hear it.";
            }
        }
        catch (OperationCanceledException)
        {
            TestStatusText.Text = "Test reply stopped.";
        }
        catch (Exception ex)
        {
            TestStatusText.Text = $"Test reply failed: {ex.Message}";
            _teleprompter?.ShowError(ex.Message);
        }
        finally
        {
            SpeakTestButton.IsEnabled = true;
            TestLoadingBar.Visibility = Visibility.Collapsed;
            if (ReferenceEquals(_testCts, cts)) _testCts = null;
        }
    }

    private void ClearTestButton_Click(object sender, RoutedEventArgs e)
    {
        _testCts?.Cancel();
        TestAnswerBox.Text = string.Empty;
        TestStatusText.Text = string.Empty;
        try { _testPlayback?.StopAndClear(); } catch { }
    }

    private SupportProfile BuildProfileFromEditor()
    {
        var baseProfile = _editingProfile ?? new SupportProfile
        {
            Id = "test",
            TemplateId = "custom",
            Name = "Test profile"
        };

        return new SupportProfile
        {
            Id = baseProfile.Id,
            TemplateId = baseProfile.TemplateId,
            Name = ProfileNameBox.Text.Trim().Length == 0 ? baseProfile.Name : ProfileNameBox.Text.Trim(),
            Description = baseProfile.Description,
            Instructions = InstructionsBox.Text,
            Greeting = GreetingBox.Text,
            FaqFolder = FaqFolderBox.Text.Trim(),
            IsBuiltIn = baseProfile.IsBuiltIn
        };
    }

    private void ShowTeleprompter_Click(object sender, RoutedEventArgs e) => ShowTeleprompter();

    private void ShowTeleprompter()
    {
        if (_teleprompter is null)
        {
            _teleprompter = new TeleprompterWindow();
            _teleprompter.StartRequested += () => StartButton_Click(this, new RoutedEventArgs());
            _teleprompter.StopRequested += () => StopButton_Click(this, new RoutedEventArgs());
        }
        _teleprompter.SetListening(_listening, _starting);
        if (!_teleprompter.IsVisible) _teleprompter.Show();
        if (_teleprompter.WindowState == WindowState.Minimized) _teleprompter.WindowState = WindowState.Normal;
    }

    // ---------------------------------------------------------------- live session

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_starting) return;
        if (_listening)
        {
            await StopSessionAsync();
            return;
        }

        if (_initialized) ApplyAiSettings(showHint: false);

        if (!SpeechCredentials.IsConfigured)
        {
            MessageBox.Show(this,
                "Azure Speech is not configured.\n\nOpen the AI Settings tab, enter your Azure Speech key and region, then save.\n\nAlso add an AI provider key (Gemini, OpenAI, or Claude) in AI Settings.",
                "Credentials required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (CaptureCombo.SelectedItem is not AudioDeviceOption capture ||
            ReplyCombo.SelectedItem is not AudioDeviceOption reply)
        {
            MessageBox.Show(this, "Select both a capture device and a reply device.",
                "Audio devices", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_profileDirty)
        {
            var result = MessageBox.Show(this,
                "This profile has unsaved changes. Save them before starting the session?\n\n" +
                "If you choose No, the last saved version will answer.",
                "Unsaved profile changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

            if (result == MessageBoxResult.Cancel) return;
            if (result == MessageBoxResult.Yes && !ApplyAndSaveProfile()) return;
        }

        ShowTeleprompter();
        var profile = _profileStore.GetActive(_settings.ActiveProfileId);
        var voice = SelectedVoice?.ShortName ?? _settings.VoiceName;

        _starting = true;
        UpdateUiForSession(true);
        UpdateActiveProfileLabel();

        try
        {
            _controller.SetMuted(_settings.MuteReply);
            await _controller.StartAsync(new SessionOptions(
                profile,
                capture.Id,
                capture.Name,
                reply.Id,
                reply.Name,
                voice,
                RateSlider.Value,
                _settings.TurnDelayMs));

            _listening = true;
            ProfileHintText.Text = $"This session is using {profile.Name}. Profile changes apply when the next session starts.";
            SetStatus(AssistantStatus.Listening, $"Listening to {capture.Name}.");
        }
        catch (Exception ex)
        {
            _listening = false;
            SetStatus(AssistantStatus.Error, ex.Message);
            MessageBox.Show(this, $"The session could not start:\n\n{ex.Message}",
                "Could not start", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _starting = false;
            UpdateUiForSession(_listening);
            UpdateActiveProfileLabel();
        }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e) => await StopSessionAsync();

    private async Task StopSessionAsync()
    {
        if (!_listening) return;

        try
        {
            await _controller.StopAsync();
        }
        catch (Exception ex)
        {
            SetStatus(AssistantStatus.Error, ex.Message);
        }
        finally
        {
            _listening = false;
            UpdateUiForSession(false);
            UpdateActiveProfileLabel();
        }
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        var muted = !_controller.IsMuted;
        _controller.SetMuted(muted);
        _settings.MuteReply = muted;
        TrySaveSettings();
        UpdateMuteButton();
    }

    private void UpdateMuteButton()
    {
        MuteButtonText.Text = _controller.IsMuted ? "Unmute" : "Mute";
        MuteButton.ToolTip = _controller.IsMuted
            ? "Re-enable spoken replies. Answers are still written to the transcript while muted."
            : "Stop speaking immediately and keep generating text in the transcript.";
    }

    private void UpdateUiForSession(bool running)
    {
        StartButton.IsEnabled = !_starting;
        StartButtonText.Text = _starting ? "Starting…" : running ? "Stop listening" : "Start listening";
        StartButton.Background = (Brush)FindResource(running ? "Danger" : "Accent");
        StartButton.BorderBrush = StartButton.Background;
        MuteButton.IsEnabled = true;
        CaptureCombo.IsEnabled = !running;
        ReplyCombo.IsEnabled = !running;
        RefreshDevicesButton.IsEnabled = !running;
        RefreshDevicesSettingsButton.IsEnabled = !running;
        UpdateTestRouteWarning();
        _teleprompter?.SetListening(_listening, _starting);
    }

    private void UpdateActiveProfileLabel()
    {
        if (!_initialized && _profileStore.Profiles.Count == 0)
        {
            ActiveProfileText.Text = "Telecom Support";
            return;
        }

        var name = _listening && !string.IsNullOrWhiteSpace(_controller.RunningProfileName)
            ? _controller.RunningProfileName!
            : _profileStore.GetActive(_settings.ActiveProfileId).Name;

        ActiveProfileText.Text = name;
    }

    // ---------------------------------------------------------------- controller events

    private void OnStatusChanged(AssistantStatus status, string detail)
    {
        StatusTextBlock.Text = status switch
        {
            AssistantStatus.Starting => "Starting",
            AssistantStatus.Listening => "Listening",
            AssistantStatus.Hearing => "Hearing you",
            AssistantStatus.Thinking => "Thinking",
            AssistantStatus.Speaking => "Speaking",
            AssistantStatus.Muted => "Muted",
            AssistantStatus.Error => "Error",
            _ => "Idle"
        };

        StatusDetailText.Text = detail;
        _teleprompter?.SetStatus(status == AssistantStatus.Muted ? "Listening" : StatusTextBlock.Text);
        StatusDot.Fill = new SolidColorBrush(status switch
        {
            AssistantStatus.Starting => Color.FromRgb(0x3B, 0x82, 0xF6),
            AssistantStatus.Listening => Color.FromRgb(0x22, 0xC5, 0x5E),
            AssistantStatus.Hearing => Color.FromRgb(0x2D, 0xD4, 0xBF),
            AssistantStatus.Thinking => Color.FromRgb(0xF5, 0x9E, 0x0B),
            AssistantStatus.Speaking => Color.FromRgb(0x3B, 0x82, 0xF6),
            AssistantStatus.Muted => Color.FromRgb(0xA7, 0x8B, 0xFA),
            AssistantStatus.Error => Color.FromRgb(0xEF, 0x44, 0x44),
            _ => Color.FromRgb(0x64, 0x74, 0x8B)
        });

        if (status == AssistantStatus.Error)
        {
            StatusDetailText.Foreground = (Brush)FindResource("Danger");
        }
        else
        {
            StatusDetailText.Foreground = (Brush)FindResource("MutedInk");
        }

        if (status == AssistantStatus.Error)
        {
            ProfileHintText.Text = "The last operation reported an error. Check the transcript and device routing.";
        }
    }

    private void OnTranscriptAdded(string speaker, string text)
    {
        var trimmed = text.Trim();
        var isAssistant = speaker.Equals("Assistant", StringComparison.OrdinalIgnoreCase);
        var isUser = speaker.Equals("You", StringComparison.OrdinalIgnoreCase);

        if (isAssistant && _streamingEntry is not null)
        {
            // Finish the bubble that was already shown while the answer streamed in.
            _streamingEntry.Text = trimmed;
            _streamingEntry = null;
        }
        else
        {
            _transcript.Add(new TranscriptEntry
            {
                Speaker = speaker,
                Time = DateTime.Now,
                IsUser = isUser,
                IsAssistant = isAssistant,
                IsSystem = !isUser && !isAssistant,
                Text = trimmed
            });
        }

        UpdateTranscriptEmptyState();
        ScrollTranscriptToEnd();
    }

    private void OnAnswerStarted(string question)
    {
        _teleprompter?.BeginAnswer(question);
        _streamingEntry = new TranscriptEntry
        {
            Speaker = "Assistant",
            Time = DateTime.Now,
            IsAssistant = true,
            Text = "…"
        };
        _transcript.Add(_streamingEntry);
        UpdateTranscriptEmptyState();
        ScrollTranscriptToEnd();
    }

    private void OnAnswerUpdated(string answer)
    {
        _teleprompter?.SetAnswer(answer);
        if (_streamingEntry is null)
        {
            _streamingEntry = new TranscriptEntry
            {
                Speaker = "Assistant",
                Time = DateTime.Now,
                IsAssistant = true
            };
            _transcript.Add(_streamingEntry);
        }

        _streamingEntry.Text = answer;
        UpdateTranscriptEmptyState();
        ScrollTranscriptToEnd();
    }

    private void OnAnswerError(string error)
    {
        _teleprompter?.ShowError(error);
        if (_streamingEntry is not null && (_streamingEntry.Text.Length == 0 || _streamingEntry.Text == "…"))
        {
            _streamingEntry.Text = "Answer error: " + error;
        }

        _streamingEntry = null;
    }

    private void UpdateTranscriptEmptyState()
    {
        TranscriptEmptyState.Visibility = _transcript.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ScrollTranscriptToEnd()
    {
        Dispatcher.BeginInvoke(new Action(() => TranscriptScroll.ScrollToEnd()), DispatcherPriority.Background);
    }

    private void OnPartialTranscriptChanged(string text)
    {
        PartialTextBlock.Text = string.IsNullOrWhiteSpace(text) ? string.Empty : $"Hearing: {text}";
        if (string.IsNullOrWhiteSpace(text)) LevelBar.Value = 0;
    }

    private void OnLevelChanged(double level)
    {
        LevelBar.Value = Math.Clamp(level * 100, 0, 100);
    }

    private void OnSessionEnded()
    {
        _listening = false;
        UpdateUiForSession(false);
        UpdateActiveProfileLabel();
        PartialTextBlock.Text = string.Empty;
        LevelBar.Value = 0;
    }

    private void ClearTranscriptButton_Click(object sender, RoutedEventArgs e)
    {
        _transcript.Clear();
        _streamingEntry = null;
        PartialTextBlock.Text = string.Empty;
        UpdateTranscriptEmptyState();
    }

    private void CopyTranscriptButton_Click(object sender, RoutedEventArgs e)
    {
        var last = _transcript.LastOrDefault(entry => entry.IsAssistant && !string.IsNullOrWhiteSpace(entry.Text));
        if (last is null) return;
        try { Clipboard.SetText(last.Text); } catch { }
    }

    // ---------------------------------------------------------------- window chrome / toggles

    private void TitleBar_Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void TitleBar_Close_Click(object sender, RoutedEventArgs e) => Close();

    private void AudioDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        AudioRoutingPanel.Visibility = AudioRoutingPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private string GetAiKeyInput() =>
        ShowKeyToggle.IsChecked == true ? AiKeyVisibleBox.Text : AiKeyBox.Password;

    private void SetAiKeyInput(string key)
    {
        AiKeyBox.Password = key;
        AiKeyVisibleBox.Text = key;
    }

    private void ShowKeyToggle_Click(object sender, RoutedEventArgs e)
    {
        var show = ShowKeyToggle.IsChecked == true;
        if (show) AiKeyVisibleBox.Text = AiKeyBox.Password;
        else AiKeyBox.Password = AiKeyVisibleBox.Text;

        AiKeyBox.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        AiKeyVisibleBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ShowKeyToggle.Content = show ? "Hide" : "Show";
    }

    // ---------------------------------------------------------------- credentials / misc

    private void UpdateCredentialsUi()
    {
        var azureOk = SpeechCredentials.IsConfigured;
        var llmText = _llm.IsConfigured
            ? $"AI answers: {_llm.Provider} configured ({_llm.Model})."
            : "AI answers: not configured. Add a Gemini, OpenAI, or Claude API key in AI Settings.";

        LiveProviderText.Text = _llm.IsConfigured
            ? $"{_llm.Provider} · {_llm.Model}"
            : "AI not configured";

        if (azureOk)
        {
            CredentialsBanner.Visibility = Visibility.Collapsed;
            CredentialsStatusText.Text =
                $"Azure Speech: configured in region \"{SpeechCredentials.Region}\". {llmText} " +
                "Keys are saved locally in this app's settings file, not in profiles.";
        }
        else
        {
            CredentialsBanner.Visibility = Visibility.Visible;
            CredentialsBannerText.Text =
                "Azure Speech credentials are missing. Open AI Settings, enter the speech key and region, then save. " +
                "Add a Gemini, OpenAI, or Claude API key for AI answers.";
            CredentialsStatusText.Text =
                "Azure Speech: not configured. " + llmText +
                " Keys are saved locally in this app's settings file, not in profiles.";
        }
    }

    private void TrySaveSettings()
    {
        try
        {
            _settingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            StatusDetailText.Text = $"Could not save preferences: {ex.Message}";
        }
    }

    private void SetStatus(AssistantStatus status, string detail)
    {
        OnStatusChanged(status, detail);
    }

    private static string SampleQuestionFor(SupportProfile profile)
    {
        return profile.TemplateId?.ToLowerInvariant() switch
        {
            "telecom" => "My mobile data is not working even though I have balance.",
            "creditcard" => "When is my credit card statement generated?",
            "technical" => "My app crashes when I open the settings page.",
            "interview" => "Tell me about yourself.",
            "general" => "How long does a refund take?",
            _ => "How do I reset my password?"
        };
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_profileDirty)
        {
            var result = MessageBox.Show(this,
                $"Save your changes to “{_editingProfile?.Name ?? "this profile"}” before closing?",
                "Unsaved profile changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

            if (result == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            if (result == MessageBoxResult.Yes && !ApplyAndSaveProfile())
            {
                e.Cancel = true;
                return;
            }
        }

        _testCts?.Cancel();
        _previewCts?.Cancel();
        try { _testPlayback?.Dispose(); } catch { }
        if (_hotkeyRegistered && _hotkeySource is not null)
            UnregisterHotKey(_hotkeySource.Handle, TeleprompterHotkeyId);
        _hotkeySource?.RemoveHook(HandleHotkey);
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.ContextMenuStrip?.Dispose();
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _controller.Shutdown();
        _teleprompter?.CloseForShutdown();
        try { _audioBridge?.Dispose(); } catch { }
        TrySaveSettings();
    }
}
