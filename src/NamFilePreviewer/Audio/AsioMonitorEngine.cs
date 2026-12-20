using System.Diagnostics.CodeAnalysis;
using NAudio.Nam;
using NAudio.Wave;

namespace NamFilePreviewer.Audio;

public sealed class AsioMonitorEngine : IMonitorEngine
{
    private readonly string _driverName;
    private readonly int _inputChannel;
    private readonly int _outputLeft;
    private readonly int _outputRight;
    private readonly int? _sampleRate;
    private readonly int? _bufferSize;
    private readonly GuitarSample? _loop;

    private AsioDevice? _device;
    private NamProcessor? _processor;
    private BackingTrackPlayer? _backing;
    private float _outputGain = 1f;
    private float[]? _loopScratch;
    private int _loopPosition;
    private string _status = "Stopped";

    public AsioMonitorEngine(
        string driverName,
        int inputChannel,
        int outputLeft,
        int outputRight,
        int? sampleRate = 48000,
        int? bufferSize = null,
        GuitarSample? loopSource = null)
    {
        _driverName = driverName;
        _inputChannel = inputChannel;
        _outputLeft = outputLeft;
        _outputRight = outputRight;
        _sampleRate = sampleRate;
        _bufferSize = bufferSize;
        _loop = loopSource;
    }

    public bool IsRunning => _device?.State == AsioDeviceState.Running;
    public bool IsLoopMode => _loop is not null;
    public string BackendName => _loop is null
        ? $"ASIO ({_driverName})"
        : $"ASIO loop ({_driverName})";
    public string StatusText => _status;
    public event EventHandler? StatusChanged;
    public event EventHandler? LoopPassCompleted;

    public void ResetLoopPosition() => Volatile.Write(ref _loopPosition, 0);

    public void SetProcessor(NamProcessor? processor)
    {
        Interlocked.Exchange(ref _processor, processor);
    }

    public void SetOutputGain(float linearGain)
    {
        Volatile.Write(ref _outputGain, linearGain);
    }

    public void SetBackingTrack(BackingTrackPlayer? backing)
    {
        Interlocked.Exchange(ref _backing, backing);
    }

    [MemberNotNull(nameof(_device))]
    public void Start()
    {
        Stop();
        _loopPosition = 0;

        var device = AsioDevice.Open(_driverName);
        try
        {
            var caps = device.Capabilities;
            if (_loop is null)
            {
                if (_inputChannel < 0 || _inputChannel >= caps.NbInputChannels)
                    throw new InvalidOperationException(
                        $"Input channel {_inputChannel} is out of range (0..{caps.NbInputChannels - 1}).");
            }
            if (_outputLeft < 0 || _outputLeft >= caps.NbOutputChannels)
                throw new InvalidOperationException(
                    $"Output L {_outputLeft} is out of range (0..{caps.NbOutputChannels - 1}).");
            if (_outputRight < 0 || _outputRight >= caps.NbOutputChannels)
                throw new InvalidOperationException(
                    $"Output R {_outputRight} is out of range (0..{caps.NbOutputChannels - 1}).");

            var outputs = _outputLeft == _outputRight
                ? new[] { _outputLeft }
                : new[] { _outputLeft, _outputRight };

            // Loop mode still uses duplex so we keep the same ASIO session shape;
            // live input is ignored when a loop source is set.
            device.InitDuplex(new AsioDuplexOptions
            {
                InputChannels = caps.NbInputChannels > 0 ? [_inputChannel] : null,
                OutputChannels = outputs,
                SampleRate = _sampleRate,
                BufferSize = _bufferSize,
                Processor = Process
            });

            device.Stopped += OnStopped;
            device.DriverResetRequest += OnDriverResetRequest;
            device.Start();

            _device = device;
            var mode = _loop is null ? "live" : $"loop {_loop.DurationSeconds:0.0}s";
            var rtMs = 1000.0 * (device.InputLatencySamples + device.OutputLatencySamples)
                       / Math.Max(1, device.CurrentSampleRate);
            SetStatus(
                $"Running {mode} @ {device.CurrentSampleRate} Hz, buffer {device.FramesPerBuffer}, " +
                $"~{rtMs:0.0} ms driver RTT");
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    public void Stop()
    {
        var device = _device;
        _device = null;
        if (device is null)
        {
            SetStatus("Stopped");
            return;
        }

        try
        {
            device.Stopped -= OnStopped;
            device.DriverResetRequest -= OnDriverResetRequest;
            if (device.State == AsioDeviceState.Running)
                device.Stop();
        }
        catch
        {
            // ignore stop races
        }
        finally
        {
            device.Dispose();
            SetStatus("Stopped");
        }
    }

    private void Process(in AsioProcessBuffers buffers)
    {
        var left = buffers.GetOutput(0);
        var processor = Volatile.Read(ref _processor);
        var loop = _loop;
        var sampleRate = _device?.CurrentSampleRate ?? _sampleRate ?? 48000;

        ReadOnlySpan<float> inputSpan;
        if (loop is not null)
        {
            EnsureLoopScratch(left.Length);
            var scratch = _loopScratch!;
            var wraps = loop.ReadLoop(scratch.AsSpan(0, left.Length), ref _loopPosition);
            if (wraps > 0)
                LoopPassCompleted?.Invoke(this, EventArgs.Empty);
            inputSpan = scratch.AsSpan(0, left.Length);
        }
        else if (buffers.InputChannelCount > 0)
        {
            inputSpan = buffers.GetInput(0);
        }
        else
        {
            left.Clear();
            inputSpan = default;
        }

        if (!inputSpan.IsEmpty)
        {
            if (processor is null)
            {
                inputSpan.CopyTo(left);
            }
            else
            {
                processor.Process(inputSpan, left);
                var gain = Volatile.Read(ref _outputGain);
                if (gain != 1f)
                {
                    for (var i = 0; i < left.Length; i++)
                        left[i] *= gain;
                }
            }
        }

        var backing = Volatile.Read(ref _backing);
        if (buffers.OutputChannelCount > 1)
        {
            var right = buffers.GetOutput(1);
            left.CopyTo(right);
            backing?.MixAddStereo(left, right, sampleRate);
        }
        else
        {
            backing?.MixAddMono(left, sampleRate);
        }
    }

    private void EnsureLoopScratch(int frames)
    {
        if (_loopScratch is null || _loopScratch.Length < frames)
            _loopScratch = new float[frames];
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        SetStatus(e.Exception is null
            ? "Stopped"
            : $"Stopped: {e.Exception.Message}");
    }

    private void OnDriverResetRequest(object? sender, EventArgs e)
    {
        SetStatus("ASIO driver reset requested — stop and start again after changing settings.");
    }

    private void SetStatus(string text)
    {
        _status = text;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Stop();
}
