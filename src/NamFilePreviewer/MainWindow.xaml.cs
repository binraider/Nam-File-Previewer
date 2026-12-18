using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Nam;
using NAudio.Wave;
using NamFilePreviewer.Audio;
using NamFilePreviewer.Models;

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
    /// <summary>Coalesce audio-thread loop-pass events onto one UI advance.</summary>
    private int _loopPassPending;

    public MainWindow()
    {
        InitializeComponent();
        NamList.ItemsSource = _items;
        _cycleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _cycleTimer.Tick += CycleTimer_Tick;
        _recordUiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _recordUiTimer.Tick += (_, _) => UpdateRecordProgressUi();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshDevices();
        UpdateBackendEnabledState();
        UpdateCycleIntervalLabel();
        TryLoadPersistedSample();
        UpdateTransportUi();
        StatusText.Text = "Pick a folder of .nam files, choose AudioBox ASIO, then Start.";
        if (!string.IsNullOrWhiteSpace(App.StartupFolder) && Directory.Exists(App.StartupFolder))
            LoadFolder(App.StartupFolder);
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
        TeardownEngine();
    }

    private void RefreshDevices()
    {
        var asio = DeviceEnumeration.ListAsioDrivers();
        AsioDriverCombo.ItemsSource = asio;
        AsioDriverCombo.SelectedItem = DeviceEnumeration.PreferAudioBox(asio);

        var captures = DeviceEnumeration.ListWasapiEndpoints(DataFlow.Capture);
        WasapiCaptureCombo.ItemsSource = captures;
        WasapiCaptureCombo.SelectedItem = DeviceEnumeration.PreferAudioBox(captures);

        var renders = DeviceEnumeration.ListWasapiEndpoints(DataFlow.Render);
        WasapiRenderCombo.ItemsSource = renders;
        WasapiRenderCombo.SelectedItem = DeviceEnumeration.PreferAudioBox(renders);

        if (asio.Count == 0)
        {
            AsioRadio.IsEnabled = false;
            WasapiRadio.IsChecked = true;
            StatusText.Text = "No ASIO drivers found — WASAPI selected.";
        }
    }

    private void AsioDriverCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        PopulateAsioChannels();
    }

    private void PopulateAsioChannels()
    {
        InputChannelCombo.Items.Clear();
        OutputLeftCombo.Items.Clear();
        OutputRightCombo.Items.Clear();

        if (AsioDriverCombo.SelectedItem is not AsioDriverInfo info)
            return;

        try
        {
            using var device = AsioDevice.Open(info.Name);
            var caps = device.Capabilities;
            for (var i = 0; i < caps.NbInputChannels; i++)
            {
                var label = caps.InputChannelInfos is { Length: > 0 } && i < caps.InputChannelInfos.Length
                    ? $"{i}: {caps.InputChannelInfos[i].name}"
                    : i.ToString();
                InputChannelCombo.Items.Add(new ChannelChoice(i, label));
            }
            for (var i = 0; i < caps.NbOutputChannels; i++)
            {
                var label = caps.OutputChannelInfos is { Length: > 0 } && i < caps.OutputChannelInfos.Length
                    ? $"{i}: {caps.OutputChannelInfos[i].name}"
                    : i.ToString();
                var choice = new ChannelChoice(i, label);
                OutputLeftCombo.Items.Add(choice);
                OutputRightCombo.Items.Add(new ChannelChoice(i, label));
            }

            if (InputChannelCombo.Items.Count > 0)
                InputChannelCombo.SelectedIndex = 0;
            if (OutputLeftCombo.Items.Count > 0)
                OutputLeftCombo.SelectedIndex = 0;
            if (OutputRightCombo.Items.Count > 1)
                OutputRightCombo.SelectedIndex = 1;
            else if (OutputRightCombo.Items.Count > 0)
                OutputRightCombo.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not query ASIO channels: {ex.Message}";
        }
    }

    private void Backend_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;
        UpdateBackendEnabledState();
    }

    private void UpdateBackendEnabledState()
    {
        var asio = AsioRadio.IsChecked == true;
        AsioDriverCombo.IsEnabled = asio;
        InputChannelCombo.IsEnabled = asio;
        OutputLeftCombo.IsEnabled = asio;
        OutputRightCombo.IsEnabled = asio;
        WasapiCaptureCombo.IsEnabled = !asio;
        WasapiRenderCombo.IsEnabled = !asio;
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select root folder (searches subfolders for .nam)"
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
            StatusText.Text = $"Could not read folder: {ex.Message}";
            return;
        }

        StatusText.Text = _items.Count == 0
            ? "No .nam files under that folder."
            : $"{_items.Count} .nam file(s) under root (recursive). Click one to load.";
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
        ActiveModelText.Text = $"Loading {Path.GetFileName(path)}…";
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
            var rate = sub.SampleRate is int r and > 0 ? $"{r} Hz" : "unknown rate";
            var kind = sub.IsA2Full ? "A2-Full" : sub.IsA2Lite ? "A2-Lite" : sub.Architecture;
            var cycleNote = _cycling ? " · cycling" : "";
            var modeNote = _loopMode ? " · loop" : "";
            var loudNote = LoudnessMatching.Describe(model.Metadata, LoudnessMatchEnabled);
            ActiveModelText.Text = $"{Path.GetFileName(path)} · {kind} · {rate}{cycleNote}{modeNote}";
            StatusText.Text = $"Loaded {Path.GetFileName(path)} ({kind}, {sub.WeightCount} weights; {loudNote}).";
        }
        catch (Exception ex)
        {
            if (version != _loadVersion)
                return;
            ActiveModelText.Text = "Load failed";
            StatusText.Text = $"Failed to load {Path.GetFileName(path)}: {ex.Message}";
        }
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder?.IsRecording == true)
        {
            StatusText.Text = "Stop recording before live monitoring.";
            return;
        }
        TryStartAudio(loop: false, showErrorDialog: true);
    }

    private void LoopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_guitarSample is null)
        {
            StatusText.Text = "Record a guitar sample first.";
            return;
        }
        if (_recorder?.IsRecording == true)
        {
            StatusText.Text = "Stop recording before loop playback.";
            return;
        }
        TryStartAudio(loop: true, showErrorDialog: true);
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        StopCycling();
        TeardownEngine();
        UpdateTransportUi();
        StatusText.Text = "Stopped";
    }

    private bool TryStartAudio(bool loop, bool showErrorDialog)
    {
        // Restart engine when switching live ↔ loop or when stopped.
        if (_engine?.IsRunning == true && _loopMode == loop)
            return true;

        try
        {
            TeardownEngine();
            _loopMode = loop;
            _engine = CreateEngine(loop ? _guitarSample : null);
            _engine.StatusChanged += (_, _) =>
                Dispatcher.Invoke(() =>
                {
                    if (!_cycling)
                        StatusText.Text = _engine?.StatusText ?? "";
                });
            _engine.LoopPassCompleted += Engine_LoopPassCompleted;
            if (_processor is not null)
                _engine.SetProcessor(_processor);
            ApplyLoudnessGain(_loadedModel);
            _engine.Start();
            UpdateTransportUi();
            SyncCycleAdvanceMode();
            StatusText.Text = _engine.StatusText;
            return true;
        }
        catch (Exception ex)
        {
            TeardownEngine();
            _loopMode = false;
            UpdateTransportUi();
            StatusText.Text = $"Could not start audio: {ex.Message}";
            if (showErrorDialog)
                MessageBox.Show(this, ex.Message, "Audio start failed", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            StatusText.Text = "Stop monitoring/cycling before recording a sample.";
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

            if (AsioRadio.IsChecked == true)
            {
                if (AsioDriverCombo.SelectedItem is not AsioDriverInfo driver)
                    throw new InvalidOperationException("Select an ASIO driver.");
                var input = (InputChannelCombo.SelectedItem as ChannelChoice)?.Index ?? 0;
                _recorder.StartAsio(driver.Name, input, sampleRate, GuitarSample.MaxDurationSeconds);
            }
            else
            {
                if (WasapiCaptureCombo.SelectedItem is not WasapiEndpointInfo capture)
                    throw new InvalidOperationException("Select a WASAPI capture device.");
                _recorder.StartWasapi(capture.Id, sampleRate, GuitarSample.MaxDurationSeconds);
            }

            _recordUiTimer.Start();
            UpdateTransportUi();
            StatusText.Text = $"Recording guitar sample… play now. Stop record or wait for {GuitarSample.MaxDurationSeconds:0} s max.";
        }
        catch (Exception ex)
        {
            CancelRecording();
            StatusText.Text = $"Could not start recording: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Record failed", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            StatusText.Text =
                $"Hit {GuitarSample.MaxDurationSeconds:0} s max — {StatusText.Text}";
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
            StatusText.Text = "Recording too short — try again.";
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
            saveNote = $"disk save failed ({ex.Message})";
        }

        UpdateSampleStatus();
        UpdateTransportUi();
        var trimNote = trimSilence ? "quiet head/tail trimmed" : "trim off — full take kept";
        StatusText.Text =
            $"Sample ready ({sample.DurationSeconds:0.0} s, {trimNote}). Saved: {saveNote}. Use Start loop playback to audition through NAM.";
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
        SampleStatusText.Text =
            $"Recording… {_recorder.RecordedSeconds:0.0} / {GuitarSample.MaxDurationSeconds:0} s";
    }

    private void UpdateSampleStatus()
    {
        if (_guitarSample is null)
        {
            SampleStatusText.Text =
                $"No sample (max {GuitarSample.MaxDurationSeconds:0} s). Stop monitoring before recording. Saves to: {GuitarSampleStore.SamplesDirectory}";
            return;
        }

        SampleStatusText.Text =
            $"Sample {_guitarSample.DurationSeconds:0.0} s @ {_guitarSample.SampleRate} Hz (loop crossfade). File: {GuitarSampleStore.LastSamplePath}";
    }

    private void UpdateTransportUi()
    {
        var running = _engine?.IsRunning == true;
        var recording = _recorder?.IsRecording == true;
        StartButton.IsEnabled = !running && !recording;
        LoopButton.IsEnabled = !running && !recording && _guitarSample is not null;
        StopButton.IsEnabled = running;
        RecordButton.IsEnabled = !running && !recording && !_cycling;
        StopRecordButton.IsEnabled = recording;
        EditSampleButton.IsEnabled = !running && !recording && !_cycling && _guitarSample is not null;
    }

    private void EditSampleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_guitarSample is null)
        {
            StatusText.Text = "Record or load a guitar sample first.";
            return;
        }

        if (_engine?.IsRunning == true || _cycling || _recorder?.IsRecording == true)
        {
            StatusText.Text = "Stop monitoring/cycling/recording before editing the sample.";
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
            MessageBox.Show(this, ex.Message, "Playback route", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var editor = new SampleEditorWindow(_guitarSample, route) { Owner = this };
        var changed = editor.ShowDialog() == true;
        _guitarSample = editor.CurrentSample;
        UpdateSampleStatus();
        UpdateTransportUi();
        if (changed)
            StatusText.Text =
                $"Sample trimmed to {_guitarSample.DurationSeconds:0.0} s and saved to {GuitarSampleStore.LastSamplePath}.";
    }

    private ClipPlaybackRoute BuildClipPlaybackRoute()
    {
        if (AsioRadio.IsChecked == true)
        {
            if (AsioDriverCombo.SelectedItem is not AsioDriverInfo driver)
                throw new InvalidOperationException("Select an ASIO driver.");
            var outL = (OutputLeftCombo.SelectedItem as ChannelChoice)?.Index ?? 0;
            var outR = (OutputRightCombo.SelectedItem as ChannelChoice)?.Index ?? Math.Min(1, outL);
            return new ClipPlaybackRoute(
                UseAsio: true,
                AsioDriverName: driver.Name,
                AsioOutputLeft: outL,
                AsioOutputRight: outR,
                WasapiRenderId: null);
        }

        if (WasapiRenderCombo.SelectedItem is not WasapiEndpointInfo render)
            throw new InvalidOperationException("Select a WASAPI playback device.");
        return new ClipPlaybackRoute(
            UseAsio: false,
            AsioDriverName: null,
            AsioOutputLeft: 0,
            AsioOutputRight: 0,
            WasapiRenderId: render.Id);
    }

    private void CycleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cycling)
        {
            StopCycling();
            StatusText.Text = "Cycling stopped (audio left running if it was on).";
            UpdateTransportUi();
            return;
        }

        if (_items.Count == 0)
        {
            StatusText.Text = "Load a root folder of .nam files before cycling.";
            return;
        }

        if (_recorder?.IsRecording == true)
        {
            StatusText.Text = "Stop recording before cycling.";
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
        CycleButtonLabel.Text = "Stop cycling";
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
            StatusText.Text = "Cycling stopped — audio is not running.";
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
            return $"Cycling on each sample pass (~{secs:0.0} s) from {_cycleIndex + 1}/{_items.Count} (wraps).";
        }

        return $"Cycling every {CycleIntervalSlider.Value:0} s from list position {_cycleIndex + 1}/{_items.Count} (wraps to top).";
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
            CycleButtonLabel.Text = "Start cycling";
    }

    private IMonitorEngine CreateEngine(GuitarSample? loop)
    {
        if (AsioRadio.IsChecked == true)
        {
            if (AsioDriverCombo.SelectedItem is not AsioDriverInfo driver)
                throw new InvalidOperationException("Select an ASIO driver.");
            var input = (InputChannelCombo.SelectedItem as ChannelChoice)?.Index ?? 0;
            var outL = (OutputLeftCombo.SelectedItem as ChannelChoice)?.Index ?? 0;
            var outR = (OutputRightCombo.SelectedItem as ChannelChoice)?.Index ?? Math.Min(1, outL);

            int? sampleRate = loop?.SampleRate ?? 48000;
            if (loop is null && _processor?.Submodel.SampleRate is int rate and > 0)
                sampleRate = rate;

            return new AsioMonitorEngine(driver.Name, input, outL, outR, sampleRate, loopSource: loop);
        }

        if (WasapiCaptureCombo.SelectedItem is not WasapiEndpointInfo capture)
            throw new InvalidOperationException("Select a WASAPI capture device.");
        if (WasapiRenderCombo.SelectedItem is not WasapiEndpointInfo render)
            throw new InvalidOperationException("Select a WASAPI playback device.");

        var sr = loop?.SampleRate ?? 48000;
        if (loop is null && _processor?.Submodel.SampleRate is int wasapiRate and > 0)
            sr = wasapiRate;

        return new WasapiMonitorEngine(capture.Id, render.Id, sr, loop);
    }

    private void TeardownEngine()
    {
        if (_engine is null)
        {
            _loopMode = false;
            return;
        }
        _engine.LoopPassCompleted -= Engine_LoopPassCompleted;
        _engine.Dispose();
        _engine = null;
        _loopMode = false;
    }

    private sealed record ChannelChoice(int Index, string Label)
    {
        public override string ToString() => Label;
    }
}
