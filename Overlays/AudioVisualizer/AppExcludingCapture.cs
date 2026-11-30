using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace AudioVisualizer;

public sealed class AppExcludingCapture : IWaveIn
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public int Type;
        public uint ProcessId;
        public int Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlobVariant
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public int Size;
        public IntPtr Data;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    private const string LoopbackPath = "VAD\\Process_Loopback";
    private const int ProcessLoopback = 1;
    private const int ExcludeProcessTree = 1;
    private const ushort VtBlob = 65;
    private const long BufferDuration = 200_000;

    // i can't explain to you what these numbers mean
    private static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    private readonly AudioClient _client;
    private readonly AutoResetEvent _ready = new(false);
    private Thread? _thread;
    private volatile bool _stopping;

    public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    private AppExcludingCapture(AudioClient client) => _client = client;

    public static AppExcludingCapture? TryCreate(int processId)
    {
        try
        {
            var task = Task.Run(() => Create(processId));
            return task.Wait(3000) ? task.Result : null;
        }
        catch
        {
            return null;
        }
    }

    // asks Windows to skip one app
    private static AppExcludingCapture Create(int processId)
    {
        IntPtr parameters = Marshal.AllocHGlobal(Marshal.SizeOf<ActivationParams>());
        IntPtr variant = Marshal.AllocHGlobal(Marshal.SizeOf<BlobVariant>());
        try
        {
            Marshal.StructureToPtr(new ActivationParams
            {
                Type = ProcessLoopback,
                ProcessId = (uint)processId,
                Mode = ExcludeProcessTree
            }, parameters, false);
            Marshal.StructureToPtr(new BlobVariant
            {
                Type = VtBlob,
                Size = Marshal.SizeOf<ActivationParams>(),
                Data = parameters
            }, variant, false);

            var completion = new Completion();
            ActivateAudioInterfaceAsync(LoopbackPath, AudioClientId, variant, completion, out var operation);
            if (!completion.Done.Wait(3000)) throw new TimeoutException();

            operation.GetActivateResult(out int result, out object audioClient);
            Marshal.ThrowExceptionForHR(result);

            // like i actually wish i could explain whats happening
            var capture = new AppExcludingCapture(new AudioClient((IAudioClient)audioClient));
            capture._client.Initialize(
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback |
                AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                BufferDuration, 0, capture.WaveFormat, Guid.Empty);
            capture._client.SetEventHandle(capture._ready.SafeWaitHandle.DangerousGetHandle());
            return capture;
        }
        finally
        {
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(parameters);
        }
    }

    public void StartRecording()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Capture" };
        _thread.Start();
    }

    public void StopRecording()
    {
        _stopping = true;
        _ready.Set();
    }

    public void Dispose()
    {
        StopRecording();
        if (_thread is null) _client.Dispose();
        else _thread.Join(1000);
    }

    // capture loop on its own thread. i think.
    private void Run()
    {
        Exception? error = null;
        try
        {
            var capture = _client.AudioCaptureClient;
            int frameBytes = WaveFormat.BlockAlign;
            byte[] buffer = new byte[_client.BufferSize * frameBytes];

            _client.Start();
            while (!_stopping)
            {
                _ready.WaitOne(100);
                while (!_stopping && capture.GetNextPacketSize() > 0)
                {
                    IntPtr data = capture.GetBuffer(out int frames, out var flags);
                    int bytes = frames * frameBytes;
                    if (bytes > buffer.Length) buffer = new byte[bytes];

                    if ((flags & AudioClientBufferFlags.Silent) != 0) Array.Clear(buffer, 0, bytes);
                    else Marshal.Copy(data, buffer, 0, bytes);

                    capture.ReleaseBuffer(frames);
                    DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, bytes));
                }
            }
            _client.Stop();
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            _client.Dispose();
        }

        RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
    }

    [ComVisible(true)]
    private sealed class Completion : IActivateAudioInterfaceCompletionHandler
    {
        public ManualResetEventSlim Done { get; } = new();

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation) => Done.Set();
    }
}
