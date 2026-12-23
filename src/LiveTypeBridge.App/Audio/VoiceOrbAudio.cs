using NAudio.Wave;
using System.Numerics;

namespace LiveTypeBridge.App.Audio;

/// <summary>Real microphone analyser for the Voice Orb. It owns and stops only its own capture.</summary>
public sealed class VoiceOrbAudio : IDisposable
{
    private const int FftSize = 2048;
    private const int SampleRate = 44100;
    private readonly object _gate = new();
    private readonly float[] _samples = new float[FftSize];
    private readonly double[] _noise = [-70, -70, -70, -70, -70];
    private WaveInEvent? _capture;
    private int _sampleCount;
    private bool _disposed;

    private static readonly (int Lo, int Hi)[] Bands = [(80, 300), (300, 700), (700, 1500), (1500, 3000), (3000, 7000)];
    private static readonly int[] Order = [3, 0, 1, 2, 4];

    public event Action<double[]>? LevelsChanged;
    public event Action<Exception>? CaptureFailed;

    public bool IsRunning { get; private set; }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || IsRunning) return;
            try
            {
                Array.Fill(_noise, -70);
                Array.Clear(_samples);
                _sampleCount = 0;
                _capture = new WaveInEvent
                {
                    WaveFormat = new WaveFormat(SampleRate, 16, 1),
                    BufferMilliseconds = 25,
                    NumberOfBuffers = 3,
                };
                _capture.DataAvailable += CaptureOnDataAvailable;
                _capture.RecordingStopped += CaptureOnRecordingStopped;
                _capture.StartRecording();
                IsRunning = true;
            }
            catch (Exception ex)
            {
                StopCore();
                CaptureFailed?.Invoke(ex);
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopCore();
        }
    }

    private void StopCore()
    {
        var capture = _capture;
        _capture = null;
        IsRunning = false;
        if (capture is null) return;
        capture.DataAvailable -= CaptureOnDataAvailable;
        capture.RecordingStopped -= CaptureOnRecordingStopped;
        try { capture.StopRecording(); } catch { }
        capture.Dispose();
    }

    private void CaptureOnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null) CaptureFailed?.Invoke(e.Exception);
    }

    private void CaptureOnDataAvailable(object? sender, WaveInEventArgs e)
    {
        double[]? levels = null;
        lock (_gate)
        {
            if (!IsRunning || _disposed) return;
            var samples = e.Buffer.Length / 2;
            for (var i = 0; i < samples; i++)
            {
                var value = BitConverter.ToInt16(e.Buffer, i * 2) / 32768f;
                if (_sampleCount < FftSize) _samples[_sampleCount++] = value;
                else
                {
                    Buffer.BlockCopy(_samples, sizeof(float), _samples, 0, (FftSize - 1) * sizeof(float));
                    _samples[^1] = value;
                }
            }
            if (_sampleCount == FftSize)
            {
                levels = Analyze();
                _sampleCount = FftSize / 2;
                Buffer.BlockCopy(_samples, FftSize / 2 * sizeof(float), _samples, 0, FftSize / 2 * sizeof(float));
            }
        }
        if (levels is not null) LevelsChanged?.Invoke(levels);
    }

    private double[] Analyze()
    {
        var fft = new Complex[FftSize];
        for (var i = 0; i < FftSize; i++) fft[i] = new Complex(_samples[i], 0);
        FourierTransform(fft);
        var hz = (double)SampleRate / FftSize;
        var band = new double[Bands.Length];
        const double dt = 0.025;
        for (var b = 0; b < Bands.Length; b++)
        {
            var lo = Math.Max(1, (int)Math.Round(Bands[b].Lo / hz));
            var hi = Math.Min(FftSize / 2 - 1, (int)(Bands[b].Hi / hz));
            var power = 0.0;
            var count = 0;
            for (var i = lo; i <= hi; i++)
            {
                var magnitude = fft[i].Magnitude / FftSize;
                power += magnitude * magnitude;
                count++;
            }
            var db = 10 * Math.Log10(Math.Max(1e-12, power / Math.Max(1, count)));
            _noise[b] = Math.Max(-95, Math.Min(-50, Math.Min(db, _noise[b] + 3 * dt)));
            band[b] = Math.Clamp((db - _noise[b] - 8) / 32, 0, 1);
        }
        return Order.Select(b => band[b]).ToArray();
    }

    private static void FourierTransform(Complex[] values)
    {
        var n = values.Length;
        for (var i = 1; i < n; i++)
        {
            var j = 0;
            var x = i;
            for (var bit = n >> 1; bit > 0; bit >>= 1) { j ^= x & bit; x >>= 1; }
            if (i < j) (values[i], values[j]) = (values[j], values[i]);
        }
        for (var length = 2; length <= n; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var wLen = new Complex(Math.Cos(angle), Math.Sin(angle));
            for (var i = 0; i < n; i += length)
            {
                var w = Complex.One;
                for (var j = 0; j < length / 2; j++)
                {
                    var u = values[i + j];
                    var v = values[i + j + length / 2] * w;
                    values[i + j] = u + v;
                    values[i + j + length / 2] = u - v;
                    w *= wLen;
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopCore();
        }
    }
}
