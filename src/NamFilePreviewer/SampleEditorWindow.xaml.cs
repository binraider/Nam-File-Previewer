using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using NamFilePreviewer.Audio;
using NamFilePreviewer.Localization;
using NamFilePreviewer.Themes;

namespace NamFilePreviewer;

public partial class SampleEditorWindow : Window
{
    private const double MinSelectionSeconds = 0.05;

    private readonly FloatClipPlayer _player;
    private GuitarSample _sample;
    private int _startIndex;
    private int _endIndex; // exclusive
    private DragTarget _drag = DragTarget.None;
    private bool _changed;

    private enum DragTarget { None, Start, End }

    public GuitarSample CurrentSample => _sample;
    public bool SampleChanged => _changed;

    public SampleEditorWindow(GuitarSample sample, ClipPlaybackRoute playbackRoute)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(playbackRoute);
        _sample = sample;
        _player = new FloatClipPlayer(playbackRoute);
        _startIndex = 0;
        _endIndex = sample.Length;
        InitializeComponent();
        Theme.ThemeChanged += OnThemeChanged;
        Loaded += (_, _) =>
        {
            UpdateInfo();
            UpdateMarkerLabel();
            RedrawWaveform();
        };
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded)
            return;
        Dispatcher.BeginInvoke(RedrawWaveform);
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        Theme.ThemeChanged -= OnThemeChanged;
        _player.Dispose();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _player.Stop();
        DialogResult = _changed;
    }

    private void StopPlay_Click(object sender, RoutedEventArgs e) => _player.Stop();

    private void PlayAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _player.Play(_sample.Samples, _sample.SampleRate, 0, _sample.Length);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Loc.Get("PlaybackFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void PlaySelection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _player.Play(_sample.Samples, _sample.SampleRate, _startIndex, _endIndex);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Loc.Get("PlaybackFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LoopSelection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _player.Play(_sample.Samples, _sample.SampleRate, _startIndex, _endIndex, loop: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Loc.Get("PlaybackFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Trim_Click(object sender, RoutedEventArgs e)
    {
        var minSamples = Math.Max(1, (int)(_sample.SampleRate * MinSelectionSeconds));
        if (_endIndex - _startIndex < minSamples)
        {
            MessageBox.Show(this, Loc.Get("SelectionTooShort"), Loc.Get("TrimTitle"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _player.Stop();
        var slice = new float[_endIndex - _startIndex];
        Array.Copy(_sample.Samples, _startIndex, slice, 0, slice.Length);

        try
        {
            var trimmed = new GuitarSample(slice, _sample.SampleRate, trimSilence: false);
            GuitarSampleStore.Save(trimmed);
            _sample = trimmed;
            _startIndex = 0;
            _endIndex = _sample.Length;
            _changed = true;
            UpdateInfo();
            UpdateMarkerLabel();
            RedrawWaveform();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Loc.Get("TrimFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void WaveHost_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawWaveform();

    private void WaveHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var x = e.GetPosition(WaveHost).X;
        var startX = IndexToX(_startIndex);
        var endX = IndexToX(_endIndex);
        _drag = Math.Abs(x - startX) <= Math.Abs(x - endX) ? DragTarget.Start : DragTarget.End;
        WaveHost.CaptureMouse();
        ApplyDrag(x);
    }

    private void WaveHost_MouseMove(object sender, MouseEventArgs e)
    {
        if (_drag == DragTarget.None || e.LeftButton != MouseButtonState.Pressed)
            return;
        ApplyDrag(e.GetPosition(WaveHost).X);
    }

    private void WaveHost_MouseLeftButtonUp(object sender, MouseEventArgs e)
    {
        if (_drag == DragTarget.None)
            return;
        _drag = DragTarget.None;
        if (WaveHost.IsMouseCaptured)
            WaveHost.ReleaseMouseCapture();
    }

    private void ApplyDrag(double x)
    {
        var idx = XToIndex(x);
        var minSamples = Math.Max(1, (int)(_sample.SampleRate * MinSelectionSeconds));

        if (_drag == DragTarget.Start)
            _startIndex = Math.Clamp(idx, 0, Math.Max(0, _endIndex - minSamples));
        else if (_drag == DragTarget.End)
            _endIndex = Math.Clamp(idx, Math.Min(_sample.Length, _startIndex + minSamples), _sample.Length);

        if (_player.IsLooping)
            _player.UpdateLoopRange(_startIndex, _endIndex);

        UpdateMarkerLabel();
        RedrawWaveform();
    }

    private double IndexToX(int index)
    {
        var w = Math.Max(1.0, WaveHost.ActualWidth);
        if (_sample.Length <= 1)
            return 0;
        return index / (double)(_sample.Length - 1) * w;
    }

    private int XToIndex(double x)
    {
        var w = Math.Max(1.0, WaveHost.ActualWidth);
        var t = Math.Clamp(x / w, 0, 1);
        return (int)Math.Round(t * Math.Max(0, _sample.Length - 1));
    }

    private void UpdateInfo()
    {
        InfoText.Text = Loc.Format(
            "EditorInfo", _sample.DurationSeconds, _sample.SampleRate, _sample.Length);
    }

    private void UpdateMarkerLabel()
    {
        var startSec = _startIndex / (double)_sample.SampleRate;
        var endSec = _endIndex / (double)_sample.SampleRate;
        MarkerText.Text = Loc.Format("EditorMarkers", startSec, endSec, endSec - startSec);
    }

    private void RedrawWaveform()
    {
        WaveCanvas.Children.Clear();
        var width = WaveHost.ActualWidth;
        var height = WaveHost.ActualHeight;
        if (width < 2 || height < 2 || _sample.Length == 0)
            return;

        WaveCanvas.Width = width;
        WaveCanvas.Height = height;

        var mid = height * 0.5;
        var samples = _sample.Samples;
        var columns = Math.Max(1, (int)width);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (var col = 0; col < columns; col++)
            {
                var i0 = (int)(col / (double)columns * samples.Length);
                var i1 = (int)((col + 1) / (double)columns * samples.Length);
                if (i1 <= i0)
                    i1 = Math.Min(samples.Length, i0 + 1);

                float min = 0, max = 0;
                for (var i = i0; i < i1; i++)
                {
                    var v = samples[i];
                    if (v < min) min = v;
                    if (v > max) max = v;
                }

                var x = col + 0.5;
                ctx.BeginFigure(new Point(x, mid - max * mid * 0.92), false, false);
                ctx.LineTo(new Point(x, mid - min * mid * 0.92), true, false);
            }
        }
        geometry.Freeze();

        WaveCanvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = geometry,
            Stroke = (Brush)FindResource("MutedBrush"),
            StrokeThickness = 1.1,
            SnapsToDevicePixels = true
        });

        var x0 = IndexToX(_startIndex);
        var x1 = IndexToX(_endIndex);
        var shade = new Rectangle
        {
            Width = Math.Max(1, x1 - x0),
            Height = height,
            Fill = (Brush)FindResource("WaveSelectionBrush"),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(shade, x0);
        WaveCanvas.Children.Add(shade);

        AddMarker(x0, height, (Brush)FindResource("AccentBrush"));
        AddMarker(x1, height, (Brush)FindResource("RigBrush"));

        WaveCanvas.Children.Add(new Line
        {
            X1 = 0,
            X2 = width,
            Y1 = mid,
            Y2 = mid,
            Stroke = (Brush)FindResource("WaveCenterLineBrush"),
            StrokeThickness = 1
        });
    }

    private void AddMarker(double x, double height, Brush brush)
    {
        WaveCanvas.Children.Add(new Line
        {
            X1 = x,
            X2 = x,
            Y1 = 0,
            Y2 = height,
            Stroke = brush,
            StrokeThickness = 2,
            SnapsToDevicePixels = true
        });

        var cap = new Rectangle { Width = 8, Height = 12, Fill = brush };
        Canvas.SetLeft(cap, x - 4);
        Canvas.SetTop(cap, 0);
        WaveCanvas.Children.Add(cap);
    }
}
