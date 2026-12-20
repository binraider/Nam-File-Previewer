using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.Nam;
using NamFilePreviewer.Audio;
using NamFilePreviewer.Localization;
using NamFilePreviewer.Models;
using NamFilePreviewer.Themes;

namespace NamFilePreviewer;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<NamListItem> _items = new();
    private readonly DispatcherTimer _cycleTimer;
    private readonly DispatcherTimer _recordUiTimer;
    private IMonitorEngine? _engine;
    private SampleRecorder? _recorder;
    private GuitarSample? _guitarSample;
    private NamModel? _loadedModel;
    private NamProcessor? _processor;
    private string? _activePath;
    private double _quality = 1.0;
    private int _loadVersion;
    private bool _cycling;
    private int _cycleIndex;
    private bool _loopMode;
    /// <summary>Armed: list clicks one-shot the guitar sample through the loaded NAM.</summary>
    private bool _oneshotMode;
    private FloatClipPlayer? _oneshotPlayer;
    private readonly BackingTrackPlayer _backingTrack = new();
    private readonly AudioSettingsWindow _audioSettings = new();
    private BackingOnlyOutput? _backingOnlyOutput;
    /// <summary>Coalesce audio-thread loop-pass events onto one UI advance.</summary>
    private int _loopPassPending;
    private bool _languageComboReady;
    private bool _themeComboReady;

    public MainWindow()
    {
        InitializeComponent();
        NamList.ItemsSource = _items;
        _cycleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _cycleTimer.Tick += CycleTimer_Tick;
        _recordUiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _recordUiTimer.Tick += (_, _) => UpdateRecordProgressUi();
        _backingTrack.PlaybackEnded += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            StopBackingOnlyOutput();
            UpdateMp3Ui();
            StatusText.Text = Loc.Get("Mp3Ended");
        });
        _audioSettings.StatusReported += (_, message) =>
            Dispatcher.Invoke(() => StatusText.Text = message);
        Loc.LanguageChanged += (_, _) => Dispatcher.Invoke(RefreshLocalizedChrome);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        PopulateLanguageCombo();
        PopulateThemeCombo();
        var deviceHint = _audioSettings.RefreshDevices();
        UpdateCycleIntervalLabel();
        TryLoadPersistedSample();
        ApplyMp3VolumeFromSlider();
        UpdateMp3Ui();
        UpdateTransportUi();
        StatusText.Text = deviceHint ?? Loc.Get("StartupHint");
        if (!string.IsNullOrWhiteSpace(App.StartupFolder) && Directory.Exists(App.StartupFolder))
            LoadFolder(App.StartupFolder);
    }

    private void PopulateLanguageCombo()
    {
        LanguageCombo.ItemsSource = Loc.Languages
            .Select(l => new LanguageChoice(l.Code, l.Display))
            .ToList();
        LanguageCombo.SelectedItem = LanguageCombo.Items
            .Cast<LanguageChoice>()
            .FirstOrDefault(c => c.Code == Loc.Current)
            ?? LanguageCombo.Items[0];
        _languageComboReady = true;
    }

    private void PopulateThemeCombo()
    {
        ThemeCombo.ItemsSource = Theme.Skins
            .Select(s => new ThemeChoice(s.Id, s.Display))
            .ToList();
        ThemeCombo.SelectedItem = ThemeCombo.Items
            .Cast<ThemeChoice>()
            .FirstOrDefault(c => c.Id == Theme.Current)
            ?? ThemeCombo.Items[0];
        _themeComboReady = true;
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_languageComboReady || LanguageCombo.SelectedItem is not LanguageChoice choice)
            return;
        if (choice.Code == Loc.Current)
            return;
        Loc.Apply(choice.Code);
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_themeComboReady || ThemeCombo.SelectedItem is not ThemeChoice choice)
            return;
        if (choice.Id == Theme.Current)
            return;
        Theme.Apply(choice.Id);
    }

    private void AudioPanelButton_Click(object sender, RoutedEventArgs e)
        => _audioSettings.ShowOwned(this);

    private void RefreshLocalizedChrome()
    {
        Title = Loc.Get("AppTitle");
        if (!_cycling)
            CycleButtonLabel.Text = Loc.Get("StartCycling");
        else
            CycleButtonLabel.Text = Loc.Get("StopCycling");
        UpdateSampleStatus();
        UpdateMp3FileLabel();
        UpdateMp3Ui();
        if (_loadedModel is null && _activePath is null)
            ActiveModelText.Text = Loc.Get("NoModelLoaded");
    }

    private sealed record LanguageChoice(string Code, string Display)
    {
        public override string ToString() => Display;
    }

    private sealed record ThemeChoice(string Id, string Display)
    {
        public override string ToString() => Display;
    }

    private void TryLoadPersistedSample()
    {
        var loaded = GuitarSampleStore.TryLoadLast();
        if (loaded is null)
        {
            UpdateSampleStatus();
            return;
        }

        _guitarSample = loaded;
        UpdateSampleStatus();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        StopCycling(updateUi: false);
        CancelRecording();
        StopOneshotPlayback();
        _oneshotMode = false;
        TeardownEngine();
        _backingTrack.Stop();
        StopBackingOnlyOutput();
        _backingTrack.Dispose();
        _audioSettings.AllowClose();
        _audioSettings.Close();
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Get("BrowseFolderTitle")
        };
        if (dialog.ShowDialog(this) != true)
            return;

        LoadFolder(dialog.FolderName);
    }

    private void LoadFolder(string folder)
    {
        StopCycling();
        FolderPathBox.Text = folder;
        _items.Clear();

        try
        {
            var root = Path.GetFullPath(folder);
            var files = Directory.EnumerateFiles(root, "*.nam", SearchOption.AllDirectories)
                .OrderBy(f => Path.GetRelativePath(root, f), StringComparer.OrdinalIgnoreCase);
            foreach (var path in files)
            {
                var relative = Path.GetRelativePath(root, path);
                _items.Add(new NamListItem
                {
                    FullPath = path,
                    DisplayName = relative.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
                });
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Format("CouldNotReadFolder", ex.Message);
            return;
        }

        StatusText.Text = _items.Count == 0
            ? Loc.Get("NoNamFiles")
            : Loc.Format("NamFilesLoaded", _items.Count);
    }

    private async void NamList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NamList.SelectedItem is not NamListItem item)
            return;
        if (_cycling)
            _cycleIndex = NamList.SelectedIndex;
        await LoadModelAsync(item.FullPath);
    }

    private async void QualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
            return;
        if (QualityCombo.SelectedItem is ComboBoxItem { Tag: string tag }
            && double.TryParse(tag, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var q))
        {
            _quality = q;
        }

        if (_activePath is not null)
            await LoadModelAsync(_activePath);
    }

    private async Task LoadModelAsync(string path)
    {
        var version = Interlocked.Increment(ref _loadVersion);
        ActiveModelText.Text = Loc.Format("LoadingModel", Path.GetFileName(path));
        StatusText.Text = ActiveModelText.Text;

        try
        {
            var quality = _quality;
            var (model, processor) = await Task.Run(() =>
            {
                var m = NamModel.Load(path);
                var p = m.CreateProcessor(quality);
                return (m, p);
            });

            if (version != _loadVersion)
                return;

            _loadedModel = model;
            _processor = processor;
            _activePath = path;
            _engine?.SetProcessor(processor);
            ApplyLoudnessGain(model);

            var sub = processor.Submodel;
            var rate = sub.SampleRate is int r and > 0 ? $"{r} Hz" : Loc.Get("UnknownRate");
            var kind = sub.IsA2Full ? "A2-Full" : sub.IsA2Lite ? "A2-Lite" : sub.Architecture;
            var cycleNote = _cycling ? Loc.Get("ModeCycling") : "";
            var modeNote = _loopMode
                ? Loc.Get("ModeLoop")
                : _oneshotMode
                    ? Loc.Get("ModeOneshot")
                    : "";
            var loudNote = LoudnessMatching.Describe(model.Metadata, LoudnessMatchEnabled);
            ActiveModelText.Text = $"{Path.GetFileName(path)} · {kind} · {rate}{cycleNote}{modeNote}";
            StatusText.Text = Loc.Format("LoadedModel", Path.GetFileName(path), kind, sub.WeightCount, loudNote);

            if (_oneshotMode)
                PlaySampleOnceThroughCurrentNam();
        }
        catch (Exception ex)
        {
            if (version != _loadVersion)
                return;
            ActiveModelText.Text = Loc.Get("LoadFailed");
            StatusText.Text = Loc.Format("FailedToLoad", Path.GetFileName(path), ex.Message);
        }
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder?.IsRecording == true)
        {
            StatusText.Text = Loc.Get("StopRecordingBeforeLive");
            return;
        }
        StopOneshotPlayback();
        _oneshotMode = false;
        TryStartAudio(loop: false, showErrorDialog: true);
    }

    private void PlaySampleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_guitarSample is null)
        {
            StatusText.Text = Loc.Get("NeedSampleForPlay");
            return;
        }
        if (_recorder?.IsRecording == true)
        {
            StatusText.Text = Loc.Get("StopRecordingBeforePlaySample");
            return;
        }

        StopCycling();
        StopOneshotPlayback();
        TeardownEngine();
        _loopMode = false;
        _oneshotMode = true;
        UpdateTransportUi();
        StatusText.Text = Loc.Get("PlaySampleModeHint");

        if (_processor is not null && _activePath is not null)
            PlaySampleOnceThroughCurrentNam();
        else if (NamList.SelectedItem is NamListItem item)
            _ = LoadModelAsync(item.FullPath);
        else
            StatusText.Text = Loc.Get("OneshotNeedsModel");
    }

    private void LoopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_guitarSample is null)
        {
            StatusText.Text = Loc.Get("RecordSampleFirst");
            return;
        }
        if (_recorder?.IsRecording == true)
        {
            StatusText.Text = Loc.Get("StopRecordingBeforeLoop");
            return;
        }
        StopOneshotPlayback();
        _oneshotMode = false;
        TryStartAudio(loop: true, showErrorDialog: true);
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        StopCycling();
        StopOneshotPlayback();
        _oneshotMode = false;
        TeardownEngine();
        // Keep MP3 playing if it was running — reopen backing-only output.
        EnsureBackingOutputIfNeeded();
        UpdateTransportUi();
        UpdateMp3Ui();
        StatusText.Text = Loc.Get("Stopped");
    }

    private void PlaySampleOnceThroughCurrentNam()
    {
        if (!_oneshotMode)
            return;
        if (_guitarSample is null)
        {
            StatusText.Text = Loc.Get("NeedSampleForPlay");
            return;
        }
        if (_processor is null)
        {
            StatusText.Text = Loc.Get("OneshotNeedsModel");
            return;
        }

        try
        {
            var route = BuildClipPlaybackRoute();
            var gain = LoudnessMatching.LinearGainFromMetadata(_loadedModel?.Metadata, LoudnessMatchEnabled);
            var rendered = RenderSampleThroughNam(_guitarSample, _processor, gain);

            StopOneshotPlayback();
            StopBackingOnlyOutput();
            _oneshotPlayer = new FloatClipPlayer(route, _backingTrack);
            _oneshotPlayer.PlaybackStopped += OneshotPlayer_PlaybackStopped;
            _oneshotPlayer.Play(rendered, _guitarSample.SampleRate, 0, rendered.Length);
            UpdateTransportUi();
            UpdateMp3Ui();
            var name = _activePath is null ? "?" : Path.GetFileName(_activePath);
            StatusText.Text = Loc.Format("PlayingSampleOnce", name);
        }
        catch (Exception ex)
        {
            StopOneshotPlayback();
            UpdateTransportUi();
            StatusText.Text = Loc.Format("CouldNotStartAudio", ex.Message);
            MessageBox.Show(this, ex.Message, Loc.Get("AudioStartFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static float[] RenderSampleThroughNam(GuitarSample sample, NamProcessor processor, float gain)
    {
        var input = sample.Samples;
        var output = new float[input.Length];
        // Process in blocks to keep NAM buffers bounded.
        const int block = 256;
        var inBlock = new float[block];
        var outBlock = new float[block];
        var offset = 0;
        while (offset < input.Length)
        {
            var n = Math.Min(block, input.Length - offset);
            if (n == block)
            {
                Array.Copy(input, offset, inBlock, 0, block);
                processor.Process(inBlock, outBlock);
                Array.Copy(outBlock, 0, output, offset, block);
            }
            else
            {
                var inTail = new float[n];
                var outTail = new float[n];
                Array.Copy(input, offset, inTail, 0, n);
                processor.Process(inTail, outTail);
                Array.Copy(outTail, 0, output, offset, n);
            }
            offset += n;
        }

        if (gain != 1f)
        {
            for (var i = 0; i < output.Length; i++)
                output[i] *= gain;
        }

        return output;
    }

    private void StopOneshotPlayback()
    {
        if (_oneshotPlayer is not null)
        {
            _oneshotPlayer.PlaybackStopped -= OneshotPlayer_PlaybackStopped;
            _oneshotPlayer.Stop();
            _oneshotPlayer.Dispose();
            _oneshotPlayer = null;
        }
    }

    private void OneshotPlayer_PlaybackStopped(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var player = _oneshotPlayer;
            if (player is not null && ReferenceEquals(sender, player))
            {
                player.PlaybackStopped -= OneshotPlayer_PlaybackStopped;
                player.Dispose();
                _oneshotPlayer = null;
            }

            EnsureBackingOutputIfNeeded();
            UpdateTransportUi();
            UpdateMp3Ui();
        });
    }

    private void SelectMp3Button_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.Get("SelectMp3Title"),
            Filter = Loc.Get("Mp3Filter"),
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var wasActive = _backingTrack.IsActive;
            _backingTrack.Stop();
            StopBackingOnlyOutput();
            _backingTrack.Load(dialog.FileName);
            ApplyMp3VolumeFromSlider();
            UpdateMp3Ui();
            StatusText.Text = _backingTrack.FileName ?? dialog.FileName;
            if (wasActive)
                PlayMp3Internal(fromStart: true);
        }
        catch (Exception ex)
        {
            UpdateMp3Ui();
            StatusText.Text = ex.Message;
            MessageBox.Show(this, ex.Message, Loc.Get("Mp3LoadFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void PlayMp3Button_Click(object sender, RoutedEventArgs e) => PlayMp3Internal(fromStart: true);

    private void PlayMp3Internal(bool fromStart)
    {
        if (!_backingTrack.HasFile)
        {
            StatusText.Text = Loc.Get("NoMp3Selected");
            return;
        }

        try
        {
            ApplyMp3VolumeFromSlider();
            _backingTrack.Play(fromStart);
            EnsureBackingOutputIfNeeded();
            UpdateMp3Ui();
            StatusText.Text = Loc.Format("Mp3Playing", _backingTrack.FileName ?? "");
        }
        catch (Exception ex)
        {
            _backingTrack.Stop();
            StopBackingOnlyOutput();
            UpdateMp3Ui();
            StatusText.Text = ex.Message;
            MessageBox.Show(this, ex.Message, Loc.Get("Mp3LoadFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void PauseMp3Button_Click(object sender, RoutedEventArgs e)
    {
        if (!_backingTrack.HasFile)
            return;

        if (_backingTrack.IsPaused)
        {
            try
            {
                _backingTrack.Resume();
                EnsureBackingOutputIfNeeded();
                UpdateMp3Ui();
                StatusText.Text = Loc.Format("Mp3Playing", _backingTrack.FileName ?? "");
            }
            catch (Exception ex)
            {
                _backingTrack.Stop();
                StopBackingOnlyOutput();
                UpdateMp3Ui();
                StatusText.Text = ex.Message;
                MessageBox.Show(this, ex.Message, Loc.Get("Mp3LoadFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (!_backingTrack.IsPlaying)
            return;

        _backingTrack.Pause();
        // Keep shared graphs; drop backing-only output while frozen.
        if (!HasSharedAudioGraph)
            StopBackingOnlyOutput();
        UpdateMp3Ui();
        StatusText.Text = Loc.Get("Mp3Paused");
    }

    private void StopMp3Button_Click(object sender, RoutedEventArgs e)
    {
        _backingTrack.Stop();
        StopBackingOnlyOutput();
        UpdateMp3Ui();
        StatusText.Text = Loc.Get("Mp3Stopped");
    }

    private void Mp3VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded)
            return;
        ApplyMp3VolumeFromSlider();
        if (Mp3VolumeLabel is not null)
            Mp3VolumeLabel.Text = $"{Mp3VolumeSlider.Value:0}%";
    }

    private void ApplyMp3VolumeFromSlider()
    {
        if (Mp3VolumeSlider is null)
            return;
        _backingTrack.Volume = (float)(Mp3VolumeSlider.Value / 100.0);
        if (Mp3VolumeLabel is not null)
            Mp3VolumeLabel.Text = $"{Mp3VolumeSlider.Value:0}%";
    }

    private void UpdateMp3FileLabel()
    {
        if (Mp3FileNameText is null)
            return;
        Mp3FileNameText.Text = _backingTrack.HasFile
            ? (_backingTrack.FileName ?? "")
            : Loc.Get("NoMp3Selected");
    }

    private void UpdateMp3Ui()
    {
        if (PlayMp3Button is null)
            return;

        UpdateMp3FileLabel();
        var hasFile = _backingTrack.HasFile;
        var playing = _backingTrack.IsPlaying;
        var paused = _backingTrack.IsPaused;
        var active = playing || paused;
        // Play always restarts from the beginning when a file is loaded.
        PlayMp3Button.IsEnabled = hasFile;
        PauseMp3Button.IsEnabled = active;
        if (PauseMp3ButtonLabel is not null)
            PauseMp3ButtonLabel.Text = paused ? Loc.Get("ResumeMp3") : Loc.Get("PauseMp3");
        StopMp3Button.IsEnabled = active;
        // Volume always usable once UI exists (including while playing).
        if (Mp3VolumeSlider is not null)
            Mp3VolumeSlider.IsEnabled = true;
    }

    private bool HasSharedAudioGraph =>
        _engine?.IsRunning == true || _oneshotPlayer?.IsPlaying == true;

    private void EnsureBackingOutputIfNeeded()
    {
        if (!_backingTrack.IsPlaying)
        {
            StopBackingOnlyOutput();
            return;
        }

        if (HasSharedAudioGraph)
        {
            StopBackingOnlyOutput();
            return;
        }

        if (_backingOnlyOutput?.IsRunning == true)
            return;

        try
        {
            var route = BuildClipPlaybackRoute();
            StopBackingOnlyOutput();
            _backingOnlyOutput = new BackingOnlyOutput(route, _backingTrack);
            var sr = _guitarSample?.SampleRate
                     ?? _processor?.Submodel.SampleRate
                     ?? 48000;
            _backingOnlyOutput.Start(sr);
        }
        catch (Exception ex)
        {
            _backingTrack.Stop();
            StopBackingOnlyOutput();
            StatusText.Text = Loc.Format("CouldNotStartAudio", ex.Message);
            MessageBox.Show(this, ex.Message, Loc.Get("AudioStartFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StopBackingOnlyOutput()
    {
        _backingOnlyOutput?.Stop();
        _backingOnlyOutput?.Dispose();
        _backingOnlyOutput = null;
    }

    private bool TryStartAudio(bool loop, bool showErrorDialog)
    {
        // Restart engine when switching live ↔ loop or when stopped.
        if (_engine?.IsRunning == true && _loopMode == loop && !_oneshotMode)
            return true;

        try
        {
            StopOneshotPlayback();
            _oneshotMode = false;
            TeardownEngine();
            _loopMode = loop;
            StopBackingOnlyOutput();
            _engine = CreateEngine(loop ? _guitarSample : null);
            _engine.StatusChanged += (_, _) =>
                Dispatcher.Invoke(() =>
                {
                    if (!_cycling)
                        StatusText.Text = _engine?.StatusText ?? "";
                });
            _engine.LoopPassCompleted += Engine_LoopPassCompleted;
            _engine.SetBackingTrack(_backingTrack);
            if (_processor is not null)
                _engine.SetProcessor(_processor);
            ApplyLoudnessGain(_loadedModel);
            _engine.Start();
            UpdateTransportUi();
            UpdateMp3Ui();
            SyncCycleAdvanceMode();
            StatusText.Text = _engine.StatusText;
            return true;
        }
        catch (Exception ex)
        {
            TeardownEngine();
            _loopMode = false;
            UpdateTransportUi();
            StatusText.Text = Loc.Format("CouldNotStartAudio", ex.Message);
            if (showErrorDialog)
                MessageBox.Show(this, ex.Message, Loc.Get("AudioStartFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private bool LoudnessMatchEnabled => LoudnessMatchCheck.IsChecked == true;

    private void LoudnessMatchCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;
        ApplyLoudnessGain(_loadedModel);
        StatusText.Text = LoudnessMatching.Describe(_loadedModel?.Metadata, LoudnessMatchEnabled);
    }

    private void ApplyLoudnessGain(NamModel? model)
    {
        var gain = LoudnessMatching.LinearGainFromMetadata(model?.Metadata, LoudnessMatchEnabled);
        _engine?.SetOutputGain(gain);
    }

    private void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_engine?.IsRunning == true || _cycling)
        {
            StatusText.Text = Loc.Get("StopBeforeRecord");
            return;
        }
        if (_recorder?.IsRecording == true)
            return;

        try
        {
            CancelRecording();
            _recorder = new SampleRecorder();
            _recorder.ProgressChanged += (_, _) => { /* timer updates UI */ };
            _recorder.MaxReached += (_, _) => Dispatcher.Invoke(FinishRecordingFromMax);

            var sampleRate = 48000;
            if (_processor?.Submodel.SampleRate is int rate and > 0)
                sampleRate = rate;

            _audioSettings.StartRecorder(_recorder, sampleRate, GuitarSample.MaxDurationSeconds);

            _recordUiTimer.Start();
            UpdateTransportUi();
            StatusText.Text = Loc.Format("RecordingNow", GuitarSample.MaxDurationSeconds);
        }
        catch (Exception ex)
        {
            CancelRecording();
            StatusText.Text = Loc.Format("CouldNotStartRecording", ex.Message);
            MessageBox.Show(this, ex.Message, Loc.Get("RecordFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StopRecordButton_Click(object sender, RoutedEventArgs e)
    {
        FinishRecording();
    }

    private void FinishRecordingFromMax()
    {
        FinishRecording();
        if (_guitarSample is not null)
            StatusText.Text = Loc.Format("HitMaxPrefix", GuitarSample.MaxDurationSeconds, StatusText.Text);
    }

    private void FinishRecording()
    {
        _recordUiTimer.Stop();
        var recorder = _recorder;
        _recorder = null;
        if (recorder is null)
        {
            UpdateTransportUi();
            return;
        }

        var trimSilence = TrimSilenceCheck.IsChecked == true;
        var sample = recorder.StopAndCreateSample(trimSilence);
        recorder.Dispose();
        if (sample is null)
        {
            StatusText.Text = Loc.Get("RecordingTooShort");
            UpdateSampleStatus();
            UpdateTransportUi();
            return;
        }

        _guitarSample = sample;
        string? saveNote = null;
        try
        {
            GuitarSampleStore.Save(sample);
            saveNote = GuitarSampleStore.LastSamplePath;
        }
        catch (Exception ex)
        {
            saveNote = Loc.Format("DiskSaveFailed", ex.Message);
        }

        UpdateSampleStatus();
        UpdateTransportUi();
        var trimNote = trimSilence ? Loc.Get("TrimOnNote") : Loc.Get("TrimOffNote");
        StatusText.Text = Loc.Format("SampleReady", sample.DurationSeconds, trimNote, saveNote);
    }

    private void CancelRecording()
    {
        _recordUiTimer.Stop();
        _recorder?.Dispose();
        _recorder = null;
        UpdateTransportUi();
    }

    private void UpdateRecordProgressUi()
    {
        if (_recorder is null)
            return;
        SampleStatusText.Text = Loc.Format(
            "RecordingProgress", _recorder.RecordedSeconds, GuitarSample.MaxDurationSeconds);
    }

    private void UpdateSampleStatus()
    {
        if (_guitarSample is null)
        {
            SampleStatusText.Text = Loc.Format(
                "SampleNoneWithPath", GuitarSample.MaxDurationSeconds, GuitarSampleStore.SamplesDirectory);
            return;
        }

        SampleStatusText.Text = Loc.Format(
            "SampleReadyStatus",
            _guitarSample.DurationSeconds,
            _guitarSample.SampleRate,
            GuitarSampleStore.LastSamplePath);
    }

    private void UpdateTransportUi()
    {
        var running = _engine?.IsRunning == true;
        var recording = _recorder?.IsRecording == true;
        var oneshotBusy = _oneshotPlayer?.IsPlaying == true;
        // Same rule as monitor/loop: while any transport mode is active, grey all three start buttons.
        var modeActive = running || _oneshotMode || oneshotBusy;
        StartButton.IsEnabled = !modeActive && !recording;
        PlaySampleButton.IsEnabled = !modeActive && !recording && _guitarSample is not null;
        LoopButton.IsEnabled = !modeActive && !recording && _guitarSample is not null;
        StopButton.IsEnabled = modeActive;
        RecordButton.IsEnabled = !modeActive && !recording && !_cycling;
        StopRecordButton.IsEnabled = recording;
        EditSampleButton.IsEnabled = !modeActive && !recording && !_cycling && _guitarSample is not null;
    }

    private void EditSampleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_guitarSample is null)
        {
            StatusText.Text = Loc.Get("RecordOrLoadSample");
            return;
        }

        if (_engine?.IsRunning == true || _cycling || _oneshotMode || _recorder?.IsRecording == true)
        {
            StatusText.Text = Loc.Get("StopBeforeEdit");
            return;
        }

        ClipPlaybackRoute route;
        try
        {
            route = BuildClipPlaybackRoute();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            MessageBox.Show(this, ex.Message, Loc.Get("PlaybackRouteTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var editor = new SampleEditorWindow(_guitarSample, route) { Owner = this };
        var changed = editor.ShowDialog() == true;
        _guitarSample = editor.CurrentSample;
        UpdateSampleStatus();
        UpdateTransportUi();
        if (changed)
            StatusText.Text = Loc.Format(
                "SampleTrimmedSaved", _guitarSample.DurationSeconds, GuitarSampleStore.LastSamplePath);
    }

    private ClipPlaybackRoute BuildClipPlaybackRoute() => _audioSettings.BuildClipPlaybackRoute();

    private void CycleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cycling)
        {
            StopCycling();
            StatusText.Text = Loc.Get("CyclingStoppedKeepAudio");
            UpdateTransportUi();
            return;
        }

        if (_items.Count == 0)
        {
            StatusText.Text = Loc.Get("LoadFolderBeforeCycle");
            return;
        }

        if (_recorder?.IsRecording == true)
        {
            StatusText.Text = Loc.Get("StopRecordingBeforeCycle");
            return;
        }

        // Prefer keeping current mode (live or loop); start live if nothing running.
        if (_engine?.IsRunning != true)
        {
            if (!TryStartAudio(loop: _guitarSample is not null && _loopMode, showErrorDialog: true)
                && !TryStartAudio(loop: false, showErrorDialog: true))
                return;
        }

        _cycleIndex = NamList.SelectedIndex >= 0 ? NamList.SelectedIndex : 0;
        _cycling = true;
        CycleButtonLabel.Text = Loc.Get("StopCycling");
        SelectCycleIndex(_cycleIndex);
        SyncCycleAdvanceMode();
        UpdateTransportUi();
        StatusText.Text = DescribeCycleStatus();
    }

    private void Engine_LoopPassCompleted(object? sender, EventArgs e)
    {
        // Audio thread (ASIO) or feeder thread (WASAPI) — one pending UI advance at a time.
        if (Interlocked.CompareExchange(ref _loopPassPending, 1, 0) != 0)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _loopPassPending, 0);
            if (!_cycling || !_loopMode || _engine?.IsLoopMode != true)
                return;
            AdvanceCycle();
            _engine?.ResetLoopPosition();
            StatusText.Text = DescribeCycleStatus();
        });
    }

    private void CycleTimer_Tick(object? sender, EventArgs e)
    {
        if (!_cycling || _items.Count == 0)
        {
            StopCycling();
            UpdateTransportUi();
            return;
        }

        // Timer is only for live (non-loop) cycling.
        if (_loopMode && _engine?.IsLoopMode == true)
        {
            _cycleTimer.Stop();
            return;
        }

        AdvanceCycle();
    }

    private void AdvanceCycle()
    {
        if (!_cycling || _items.Count == 0)
        {
            StopCycling();
            UpdateTransportUi();
            return;
        }

        if (_engine?.IsRunning != true
            && !TryStartAudio(loop: _loopMode && _guitarSample is not null, showErrorDialog: false))
        {
            StopCycling();
            UpdateTransportUi();
            StatusText.Text = Loc.Get("CyclingStoppedNoAudio");
            return;
        }

        _cycleIndex = (_cycleIndex + 1) % _items.Count;
        SelectCycleIndex(_cycleIndex);
    }

    /// <summary>
    /// Loop audition: advance after each sample pass. Live monitoring: use the seconds slider timer.
    /// </summary>
    private void SyncCycleAdvanceMode()
    {
        if (!_cycling)
        {
            _cycleTimer.Stop();
            return;
        }

        if (_loopMode && _engine?.IsLoopMode == true)
        {
            _cycleTimer.Stop();
            _engine.ResetLoopPosition();
            return;
        }

        ApplyCycleIntervalFromSlider();
        if (!_cycleTimer.IsEnabled)
            _cycleTimer.Start();
    }

    private string DescribeCycleStatus()
    {
        if (_loopMode && _engine?.IsLoopMode == true)
        {
            var secs = _guitarSample?.DurationSeconds ?? 0;
            return Loc.Format("CycleStatusLoop", secs, _cycleIndex + 1, _items.Count);
        }

        return Loc.Format("CycleStatusTimer", CycleIntervalSlider.Value, _cycleIndex + 1, _items.Count);
    }

    private void SelectCycleIndex(int index)
    {
        if (index < 0 || index >= _items.Count)
            return;

        if (NamList.SelectedIndex == index)
        {
            _ = LoadModelAsync(_items[index].FullPath);
            NamList.ScrollIntoView(_items[index]);
            return;
        }

        NamList.SelectedIndex = index;
        NamList.ScrollIntoView(_items[index]);
    }

    private void CycleIntervalSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded)
            return;
        UpdateCycleIntervalLabel();
        if (_cycling && !(_loopMode && _engine?.IsLoopMode == true))
            ApplyCycleIntervalFromSlider();
    }

    private void UpdateCycleIntervalLabel()
    {
        if (CycleIntervalLabel is null || CycleIntervalSlider is null)
            return;
        CycleIntervalLabel.Text = $"{CycleIntervalSlider.Value:0} s";
    }

    private void ApplyCycleIntervalFromSlider()
    {
        _cycleTimer.Interval = TimeSpan.FromSeconds(CycleIntervalSlider.Value);
    }

    private void StopCycling(bool updateUi = true)
    {
        _cycleTimer.Stop();
        _cycling = false;
        if (updateUi && CycleButton is not null)
            CycleButtonLabel.Text = Loc.Get("StartCycling");
    }

    private IMonitorEngine CreateEngine(GuitarSample? loop)
        => _audioSettings.CreateMonitorEngine(loop, _processor?.Submodel.SampleRate);

    private void TeardownEngine()
    {
        if (_engine is null)
        {
            _loopMode = false;
            return;
        }
        _engine.LoopPassCompleted -= Engine_LoopPassCompleted;
        _engine.SetBackingTrack(null);
        _engine.Dispose();
        _engine = null;
        _loopMode = false;
    }

}
