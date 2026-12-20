using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NamFilePreviewer.Audio;
using NamFilePreviewer.Localization;

namespace NamFilePreviewer;

public partial class AudioSettingsWindow : Window
{
    private bool _allowClose;

    public AudioSettingsWindow()
    {
        InitializeComponent();
    }

    /// <summary>Raised when a device query should update the main status line.</summary>
    public event EventHandler<string>? StatusReported;

    public bool UseAsio => AsioRadio.IsChecked == true;

    public void AllowClose() => _allowClose = true;

    public void ShowOwned(Window owner)
    {
        Owner = owner;
        if (!IsVisible)
            ShowDialog();
        else
            Activate();
    }

    /// <summary>Populate ASIO/WASAPI lists. Returns an optional status hint for the main window.</summary>
    public string? RefreshDevices()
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

        string? hint = null;
        if (asio.Count == 0)
        {
            AsioRadio.IsEnabled = false;
            WasapiRadio.IsChecked = true;
            hint = Loc.Get("NoAsioDrivers");
        }

        UpdateBackendEnabledState();
        return hint;
    }

    public ClipPlaybackRoute BuildClipPlaybackRoute()
    {
        if (UseAsio)
        {
            if (AsioDriverCombo.SelectedItem is not AsioDriverInfo driver)
                throw new InvalidOperationException(Loc.Get("SelectAsioDriver"));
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
            throw new InvalidOperationException(Loc.Get("SelectWasapiPlayback"));
        return new ClipPlaybackRoute(
            UseAsio: false,
            AsioDriverName: null,
            AsioOutputLeft: 0,
            AsioOutputRight: 0,
            WasapiRenderId: render.Id);
    }

    public IMonitorEngine CreateMonitorEngine(GuitarSample? loop, int? namSampleRate)
    {
        if (UseAsio)
        {
            if (AsioDriverCombo.SelectedItem is not AsioDriverInfo driver)
                throw new InvalidOperationException(Loc.Get("SelectAsioDriver"));
            var input = (InputChannelCombo.SelectedItem as ChannelChoice)?.Index ?? 0;
            var outL = (OutputLeftCombo.SelectedItem as ChannelChoice)?.Index ?? 0;
            var outR = (OutputRightCombo.SelectedItem as ChannelChoice)?.Index ?? Math.Min(1, outL);

            int? sampleRate = loop?.SampleRate ?? 48000;
            if (loop is null && namSampleRate is int rate and > 0)
                sampleRate = rate;

            return new AsioMonitorEngine(driver.Name, input, outL, outR, sampleRate, loopSource: loop);
        }

        if (WasapiCaptureCombo.SelectedItem is not WasapiEndpointInfo capture)
            throw new InvalidOperationException(Loc.Get("SelectWasapiCapture"));
        if (WasapiRenderCombo.SelectedItem is not WasapiEndpointInfo render)
            throw new InvalidOperationException(Loc.Get("SelectWasapiPlayback"));

        var sr = loop?.SampleRate ?? 48000;
        if (loop is null && namSampleRate is int wasapiRate and > 0)
            sr = wasapiRate;

        return new WasapiMonitorEngine(capture.Id, render.Id, sr, loop);
    }

    public void StartRecorder(SampleRecorder recorder, int sampleRate, double maxDurationSeconds)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        if (UseAsio)
        {
            if (AsioDriverCombo.SelectedItem is not AsioDriverInfo driver)
                throw new InvalidOperationException(Loc.Get("SelectAsioDriver"));
            var input = (InputChannelCombo.SelectedItem as ChannelChoice)?.Index ?? 0;
            recorder.StartAsio(driver.Name, input, sampleRate, maxDurationSeconds);
            return;
        }

        if (WasapiCaptureCombo.SelectedItem is not WasapiEndpointInfo capture)
            throw new InvalidOperationException(Loc.Get("SelectWasapiCapture"));
        recorder.StartWasapi(capture.Id, sampleRate, maxDurationSeconds);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
            return;
        e.Cancel = true;
        Hide();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Hide();

    private void AsioDriverCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => PopulateAsioChannels();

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
                OutputLeftCombo.Items.Add(new ChannelChoice(i, label));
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
            StatusReported?.Invoke(this, Loc.Format("CouldNotQueryAsio", ex.Message));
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
        var asio = UseAsio;
        AsioDriverCombo.IsEnabled = asio;
        InputChannelCombo.IsEnabled = asio;
        OutputLeftCombo.IsEnabled = asio;
        OutputRightCombo.IsEnabled = asio;
        WasapiCaptureCombo.IsEnabled = !asio;
        WasapiRenderCombo.IsEnabled = !asio;
    }

    private sealed record ChannelChoice(int Index, string Label)
    {
        public override string ToString() => Label;
    }
}
