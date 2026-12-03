using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Dsp;
using NAudio.Wave;

namespace AudioVisualizer;

public sealed class VisualizerOverlay : OverlayWindow
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(
        IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private const uint TimerHighResolution = 0x00000002;
    private const uint TimerAllAccess      = 0x001F0003;
    private const uint WaitInfinite        = 0xFFFFFFFF;

    private const int   FftSize       = 4096;
    private const float MinHz         = 20f;
    private const float MirroredMinHz = 40f;

    private readonly float[]   _fftBuffer  = new float[FftSize];
    private readonly Complex[] _fftComplex = new Complex[FftSize];
    private readonly float[]   _magnitudes = new float[FftSize / 2];
    private          int       _fftWritePos;
    private          long      _lastAudioTick;

    private static readonly float[] HannWindow = BuildHannWindow();

    // softens the edges so the fft doesn't freak out
    private static float[] BuildHannWindow()
    {
        var w = new float[FftSize];
        for (int i = 0; i < FftSize; i++)
            w[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1))));
        return w;
    }

    private float[] _smoothedLevels = [];
    private float[] _peakLevels     = [];
    private float[] _rawTargets     = [];

    private const float FakedKnee  = 0.45f;
    private const float FakedMinHz = 30f;
    private const float FakedMaxHz = 7000f;
    private const float FakedTilt      = 0.75f;
    private const float FakedTiltRefHz = 1000f;
    private const float FakedSpread    = 1.5f;
    private const float FakedSpreadBars = 128f;

    private float _dynamicCeiling = 0.01f;
    private float _levelDb        = AutoLevelTargetDb;

    private const float AutoLevelTargetDb   = -36f;
    private const float AutoLevelMaxShiftDb = 30f;
    private const float SilentDb            = -110f;

    private const float Fps     = 64f;
    private const float MaxFrameStep = 6f;

    private float _frameStep = 1f;
    private long  _lastFrameTime;

    private VisualizerSettings _settings;
    private Brush              _barBrush = new SolidBrush(Color.Empty);

    private IWaveIn?                     _capture;
    private int?                         _ignoredProcess;
    private readonly MMDeviceEnumerator  _deviceEnumerator = new();
    private readonly DefaultDeviceWatcher _deviceWatcher;

    private readonly System.Windows.Forms.Timer _ignoredAppTimer = new() { Interval = 3000 };

    private readonly TrackInfo _trackInfo;
    private long               _frameInterval;
    private int                _framePending;
    private bool               _isDisposed;

    // gets the audio going and starts drawing
    public VisualizerOverlay(AppSettings settings)
    {
        _settings  = settings.Visualizer;
        _trackInfo = new TrackInfo(_settings, Redraw);
        ApplySettings(settings);

        _deviceWatcher = new DefaultDeviceWatcher(() =>
        {
            if (!_isDisposed && IsHandleCreated) BeginInvoke(new Action(RestartAudio));
        });
        _deviceEnumerator.RegisterEndpointNotificationCallback(_deviceWatcher);

        SetupAudio();
        new Thread(RenderLoop) { IsBackground = true, Name = "Render" }.Start();

        _ignoredAppTimer.Tick += (_, _) =>
        {
            if (FindIgnoredApp() != _ignoredProcess) RestartAudio();
        };
        _ignoredAppTimer.Start();
    }

    public override void ApplySettings(AppSettings settings)
    {
        var n = settings.Visualizer;
        if (n.Mirrored != _settings.Mirrored)
        {
            Array.Clear(_smoothedLevels);
            Array.Clear(_peakLevels);
        }
        _settings = n;

        _barBrush.Dispose();
        _barBrush = CreateBarBrush(settings.Color, n.Fade, n.Height);

        Array.Resize(ref _smoothedLevels, n.BarCount);
        Array.Resize(ref _peakLevels,     n.BarCount);
        Array.Resize(ref _rawTargets,     n.BarCount);

        _dynamicCeiling = 0.01f;
        _trackInfo.ApplySettings(n);

        Place(n.Position, n.Width, n.Height, n.Monitor);
        SetupRenderTimer();
        Redraw();
    }

    // gradient when fade is on
    private static Brush CreateBarBrush(Color color, int fade, int height)
    {
        if (fade == 0) return new SolidBrush(color);

        var top = Color.FromArgb(color.A * (100 - fade) / 100, color);
        return new LinearGradientBrush(new Rectangle(0, -1, 1, height + 2), top, color, LinearGradientMode.Vertical);
    }

    // bars first, song stuff on top
    protected override void Draw(Graphics g)
    {
        if (_capture is null) return;

        g.SmoothingMode   = SmoothingMode.HighSpeed;
        g.PixelOffsetMode = PixelOffsetMode.HighSpeed;

        var settings = _settings;

        int   barCount     = Math.Max(1, settings.BarCount);
        float totalSpacing = Math.Max(0, (barCount - 1) * settings.Barspacing);
        float barWidth     = Math.Max(1f, (Width - totalSpacing) / barCount);
        float stride       = barWidth + settings.Barspacing;

        for (int i = 0; i < barCount; i++)
        {
            int   band      = settings.Mirrored ? Math.Abs(2 * i - (barCount - 1)) / 2 : i;
            int   x         = (int)(i * stride);
            int   w         = Math.Max(1, (int)((i + 1) * stride - settings.Barspacing) - x);
            float barHeight = Math.Min(_smoothedLevels[band], 1f) * Height;
            float y         = Height - barHeight;

            g.FillRectangle(_barBrush, x, y, w, barHeight);

            if (settings.Showpeakbars)
            {
                float peakY = Math.Max(0, Height - _peakLevels[band] - 2);
                g.FillRectangle(Brushes.White, x, peakY, w, 2);
            }
        }

        _trackInfo.Draw(g, Width, Height);
    }

    // pitch scale like human hearing
    private static float HzToMel(float hz) => 2595f * MathF.Log10(1f + hz / 700f);
    private static float MelToHz(float mel) => 700f * (MathF.Pow(10f, mel / 2595f) - 1f);

    // turns sound into bar heights
    private void ProcessSpectrum(VisualizerSettings settings)
    {
        RunFFT();

        int   barCount   = BandCount(settings);
        float sampleRate = _capture?.WaveFormat.SampleRate ?? 44100f;
        float nyquist = sampleRate / 2f;
        bool  faked        = IsFaked(settings);
        float displayMaxHz = Math.Min(faked ? FakedMaxHz : 12500f, nyquist);
        float melMin = HzToMel(faked ? FakedMinHz : settings.Mirrored ? MirroredMinHz : MinHz);
        float melMax = HzToMel(displayMaxHz);
        float tDivisor   = Math.Max(1, barCount - 1);
        float levelShift = settings.AutoLevel ? Math.Clamp(AutoLevelTargetDb - _levelDb, -AutoLevelMaxShiftDb, AutoLevelMaxShiftDb) : 0f;
        float frameMaxDb = -120f;

        for (int i = 0; i < barCount; i++)
        {
            float melLow   = melMin + (melMax - melMin) * i       / barCount;
            float melHigh  = melMin + (melMax - melMin) * (i + 1) / barCount;
            float freqLow  = MelToHz(melLow);
            float freqHigh = MelToHz(melHigh);

            int binLow  = Math.Clamp((int)(freqLow  / nyquist * (FftSize / 2)), 0, FftSize / 2 - 1);
            int binHigh = Math.Clamp((int)(freqHigh / nyquist * (FftSize / 2)), binLow + 1, FftSize / 2);

            float energy = 0f;
            for (int b = binLow; b < binHigh; b++)
                energy = Math.Max(energy, _magnitudes[b]);

            if (faked) energy *= MathF.Pow(Math.Max(1f, MathF.Sqrt(freqLow * freqHigh) / FakedTiltRefHz), FakedTilt);

            float db         = energy > 0f ? 20f * MathF.Log10(energy) : -120f;
            frameMaxDb       = Math.Max(frameMaxDb, db);
            float normalized = Math.Clamp((db + levelShift + 65f) / 65f, 0f, 1f);
            float final      = MathF.Pow(normalized, 0.6f);

            float t         = (float)i / tDivisor;
            float lowBoost  = 1.15f;
            float midShape  = 0.95f + 0.15f * MathF.Sin(t * MathF.PI);
            float highBoost = 1.0f + t * 1.4f;

            float gain = lowBoost * midShape * highBoost;

            if (!faked) final *= gain;
            final *= 0.97f + 0.03f * MathF.Sin(i * 0.2f);

            _rawTargets[i] = final;
        }

        if (frameMaxDb > SilentDb)
            _levelDb = Lerp(_levelDb, frameMaxDb, PerFrame(frameMaxDb > _levelDb ? 0.3f : 0.01f));

        ApplyGaussianSmooth(_rawTargets.AsSpan(0, barCount), radius: 1, sigma: 0.8f);
        ApplyDynamicScale(settings, barCount);
    }

    private static bool IsFaked(VisualizerSettings settings) => settings.Faked;

    // half the bars when mirrored
    private static int BandCount(VisualizerSettings settings)
    {
        int barCount = Math.Max(1, settings.BarCount);
        return settings.Mirrored ? (barCount + 1) / 2 : barCount;
    }

    // last 4096 samples to frequencies
    private void RunFFT()
    {
        int start = _fftWritePos;
        for (int i = 0; i < FftSize; i++)
        {
            _fftComplex[i].X = _fftBuffer[(start + i) % FftSize] * HannWindow[i];
            _fftComplex[i].Y = 0f;
        }

        FastFourierTransform.FFT(true, (int)Math.Log2(FftSize), _fftComplex);

        for (int i = 0; i < FftSize / 2; i++)
        {
            float re = _fftComplex[i].X, im = _fftComplex[i].Y;
            _magnitudes[i] = MathF.Sqrt(re * re + im * im);
        }
    }

    // cava's monstercat filter 
    // https://github.com/karlstav/cava/blob/master/cava.c
    private static void SpreadPeaks(Span<float> values, float falloff)
    {
        for (int i = 1; i < values.Length; i++)
            values[i] = Math.Max(values[i], values[i - 1] / falloff);
        for (int i = values.Length - 2; i >= 0; i--)
            values[i] = Math.Max(values[i], values[i + 1] / falloff);
    }

    // blur values with neighbours
    private static void ApplyGaussianSmooth(Span<float> values, int radius, float sigma)
    {
        int barCount = values.Length;
        Span<float> tmp = stackalloc float[barCount];

        for (int i = 0; i < barCount; i++)
        {
            float sum = 0f, weight = 0f;
            for (int j = -radius; j <= radius; j++)
            {
                int ni = i + j;
                if ((uint)ni >= (uint)barCount) continue;
                float w = MathF.Exp(-0.5f * j * j / (sigma * sigma));
                sum    += values[ni] * w;
                weight += w;
            }
            tmp[i] = sum / weight;
        }

        tmp.CopyTo(values);
    }

    // auto-gain, then rise and fall
    private void ApplyDynamicScale(VisualizerSettings settings, int barCount)
    {
        float frameMax = 0f;
        for (int i = 0; i < barCount; i++)
            frameMax = Math.Max(frameMax, _rawTargets[i]);

        _dynamicCeiling = frameMax > _dynamicCeiling
            ? Lerp(_dynamicCeiling, frameMax, PerFrame(0.18f))
            : Lerp(_dynamicCeiling, frameMax, PerFrame(0.04f));
        _dynamicCeiling = Math.Max(_dynamicCeiling, 0.01f);

        float rise      = PerFrame(0.8f);
        float fall      = PerFrame(0.06f);
        float peakDecay = MathF.Pow(0.96f, _frameStep);
        bool  faked     = IsFaked(settings);

        Span<float> targets = stackalloc float[barCount];
        for (int i = 0; i < barCount; i++)
        {
            float level = _rawTargets[i] / _dynamicCeiling;
            if (faked) level = (level - FakedKnee) / (1f - FakedKnee);
            targets[i] = Math.Clamp(level * (settings.Sensitivity / 100f), 0f, 1f);
        }

        if (faked)
        {
            SpreadPeaks(targets, MathF.Pow(FakedSpread, FakedSpreadBars / Math.Max(1, settings.BarCount)));
            ApplyGaussianSmooth(targets, radius: 3, sigma: 2.2f);
        }

        for (int i = 0; i < barCount; i++)
        {
            float target = targets[i];

            _smoothedLevels[i] = _smoothedLevels[i] < target
                ? Lerp(_smoothedLevels[i], target, rise)
                : Lerp(_smoothedLevels[i], target, fall);

            float barHeight = _smoothedLevels[i] * Height;

            if (barHeight > _peakLevels[i])
                _peakLevels[i] = barHeight;
            else
                _peakLevels[i] = Math.Max(0f, _peakLevels[i] * peakDecay);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        DisposeResources();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeResources();
        base.Dispose(disposing);
    }

    // skip ignoreapp else normal loopback
    private void SetupAudio()
    {
        IWaveIn? capture = null;
        try
        {
            _ignoredProcess = FindIgnoredApp();
            capture = (_ignoredProcess is { } ignored ? AppExcludingCapture.TryCreate(ignored) : null)
                      ?? (IWaveIn)new WasapiLoopbackCapture();
            int channels = capture.WaveFormat.Channels;
            capture.DataAvailable += (_, args) =>
            {
                var samples = MemoryMarshal.Cast<byte, float>(args.Buffer.AsSpan(0, args.BytesRecorded));
                for (int i = 0; i + channels <= samples.Length; i += channels)
                {
                    float sum = 0f;
                    for (int c = 0; c < channels; c++) sum += samples[i + c];
                    _fftBuffer[_fftWritePos] = sum / channels;
                    _fftWritePos = (_fftWritePos + 1) % FftSize;
                }
                _lastAudioTick = Environment.TickCount64;
            };
            capture.StartRecording();
            _capture = capture;
        }
        catch
        {
            capture?.Dispose();
            _capture = null;
        }
    }

    private void RestartAudio()
    {
        if (_isDisposed) return;
        _capture?.StopRecording();
        _capture?.Dispose();
        _capture = null;
        Array.Clear(_fftBuffer);
        SetupAudio();
    }

    // oldest process with that name
    private int? FindIgnoredApp()
    {
        string name = Path.GetFileNameWithoutExtension(_settings.IgnoreApp);
        if (name.Length == 0) return null;

        int?     oldest  = null;
        DateTime started = DateTime.MaxValue;
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    if (process.StartTime >= started) continue;
                    started = process.StartTime;
                    oldest  = process.Id;
                }
                catch { }
            }
        }
        return oldest;
    }

    private void SetupRenderTimer()
        => _frameInterval = Stopwatch.Frequency / _settings.Fps;

    // 0 idea whats happening here
    private void RenderLoop()
    {
        IntPtr timer = CreateWaitableTimerExW(IntPtr.Zero, null, TimerHighResolution, TimerAllAccess);
        if (timer == IntPtr.Zero)
            timer = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TimerAllAccess);

        long next = Stopwatch.GetTimestamp();
        while (!_isDisposed)
        {
            next += _frameInterval;
            long wait = next - Stopwatch.GetTimestamp();
            if (wait <= 0)
            {
                next = Stopwatch.GetTimestamp();
            }
            else
            {
                long due = -(wait * 10_000_000 / Stopwatch.Frequency);
                SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
                WaitForSingleObject(timer, WaitInfinite);
            }

            if (!IsHandleCreated || Interlocked.Exchange(ref _framePending, 1) != 0) continue;
            try { BeginInvoke(new Action(RenderFrame)); }
            catch (InvalidOperationException) { break; }
        }

        CloseHandle(timer);
    }

    // if nothing happening then do nothing!
    private void RenderFrame()
    {
        _framePending = 0;
        if (_isDisposed) return;

        bool silent = Environment.TickCount64 - _lastAudioTick > 200;
        if (silent) Array.Clear(_fftBuffer);
        if (silent && IsSettled() && !_trackInfo.NeedsFrames) return;

        long now = Stopwatch.GetTimestamp();
        _frameStep     = Math.Clamp((now - _lastFrameTime) * Fps / Stopwatch.Frequency, 0f, MaxFrameStep);
        _lastFrameTime = now;

        ProcessSpectrum(_settings);
        _trackInfo.UpdateMarquee(_frameStep);
        Redraw();
    }

    private bool IsSettled()
    {
        if (_dynamicCeiling > 0.01f) return false;
        foreach (float level in _smoothedLevels) if (level * Height >= 0.5f) return false;
        foreach (float peak  in _peakLevels)     if (peak >= 0.5f)           return false;
        return true;
    }

    private void DisposeResources()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _trackInfo.Dispose();
        _ignoredAppTimer.Stop();
        _ignoredAppTimer.Dispose();
        _deviceEnumerator.UnregisterEndpointNotificationCallback(_deviceWatcher);
        _deviceEnumerator.Dispose();
        _capture?.StopRecording();
        _capture?.Dispose();

        _barBrush.Dispose();
    }

    // i don't think i need to comment this
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private float PerFrame(float share) => 1f - MathF.Pow(1f - share, _frameStep);

    private sealed class DefaultDeviceWatcher(Action onDefaultOutputChanged) : IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia) onDefaultOutputChanged();
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
