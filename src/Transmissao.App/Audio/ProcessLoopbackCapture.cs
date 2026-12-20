using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using Transmissao.Core.Audio;
using Transmissao.Core.Logging;

namespace Transmissao.App.Audio;

/// <summary>
/// Captura o áudio de um processo (e seus filhos) ou de todo o sistema exceto um processo,
/// usando WASAPI "process loopback" (Windows 10 2004+).
/// Entrega float estéreo 48 kHz intercalado.
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    private const string VirtualDeviceProcessLoopback = "VAD\\Process_Loopback";
    private static readonly Guid AudioClientIid = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    private readonly uint _pid;
    private readonly bool _include;
    private readonly Action<ReadOnlySpan<float>> _onSamples;
    private Thread? _thread;
    private volatile bool _stop;

    public string Label { get; }

    /// <param name="include">true: só o processo e filhos; false: tudo menos o processo e filhos.</param>
    public ProcessLoopbackCapture(uint pid, bool include, string label, Action<ReadOnlySpan<float>> onSamples)
    {
        _pid = pid;
        _include = include;
        _onSamples = onSamples;
        Label = label;
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = $"Áudio {Label}", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            var client = new AudioClient(Activate(_pid, _include));
            var format = WaveFormat.CreateIeeeFloatWaveFormat(AudioMixer.SampleRate, AudioMixer.Channels);
            const AudioClientStreamFlags flags = AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback
                | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
            client.Initialize(AudioClientShareMode.Shared, flags, 200_000 /* 20 ms */, 0, format, Guid.Empty);
            using var evt = new AutoResetEvent(false);
            client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle());
            var capture = client.AudioCaptureClient;
            client.Start();
            var buffer = new float[AudioMixer.FrameLength * 4];
            try
            {
                while (!_stop)
                {
                    evt.WaitOne(100);
                    int packet = capture.GetNextPacketSize();
                    while (packet > 0 && !_stop)
                    {
                        var data = capture.GetBuffer(out int frames, out var bufferFlags);
                        int count = frames * AudioMixer.Channels;
                        if (buffer.Length < count) buffer = new float[count];
                        if ((bufferFlags & AudioClientBufferFlags.Silent) != 0)
                            Array.Clear(buffer, 0, count);
                        else
                            Marshal.Copy(data, buffer, 0, count);
                        capture.ReleaseBuffer(frames);
                        _onSamples(buffer.AsSpan(0, count));
                        packet = capture.GetNextPacketSize();
                    }
                }
            }
            finally
            {
                client.Stop();
                client.Dispose();
            }
        }
        catch (Exception e)
        {
            Log.Error($"Captura de áudio de {Label} falhou.", e);
        }
    }

    private static IAudioClient Activate(uint pid, bool include)
    {
        // PROPVARIANT (VT_BLOB) apontando para AUDIOCLIENT_ACTIVATION_PARAMS.
        var paramsPtr = Marshal.AllocHGlobal(12);
        var variantPtr = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.WriteInt32(paramsPtr, 0, 1);                       // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            Marshal.WriteInt32(paramsPtr, 4, unchecked((int)pid));     // TargetProcessId
            Marshal.WriteInt32(paramsPtr, 8, include ? 0 : 1);         // INCLUDE / EXCLUDE_TARGET_PROCESS_TREE
            for (int i = 0; i < 24; i += 8) Marshal.WriteInt64(variantPtr, i, 0);
            Marshal.WriteInt16(variantPtr, 0, 65);                     // VT_BLOB
            Marshal.WriteInt32(variantPtr, 8, 12);                     // blob.cbSize
            Marshal.WriteIntPtr(variantPtr, 16, paramsPtr);            // blob.pBlobData

            var handler = new CompletionHandler();
            var iid = AudioClientIid;
            ActivateAudioInterfaceAsync(VirtualDeviceProcessLoopback, ref iid, variantPtr, handler, out _);
            if (!handler.Done.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("A ativação do áudio do processo não respondeu.");
            return handler.Result ?? throw new InvalidOperationException("A ativação do áudio do processo falhou.", handler.Error);
        }
        finally
        {
            Marshal.FreeHGlobal(variantPtr);
            Marshal.FreeHGlobal(paramsPtr);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(1000);
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [In] ref Guid riid,
        [In] IntPtr activationParams,
        [In] IActivateCompletionHandler completionHandler,
        out IActivateAsyncOperation operation);

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAsyncOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateCompletionHandler
    {
        void ActivateCompleted(IActivateAsyncOperation operation);
    }

    /// <summary>Marcador exigido pelo Windows: o handler pode ser chamado de qualquer thread.</summary>
    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject;

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class CompletionHandler : IActivateCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);
        public IAudioClient? Result;
        public Exception? Error;

        public void ActivateCompleted(IActivateAsyncOperation operation)
        {
            try
            {
                operation.GetActivateResult(out int hr, out var obj);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                Result = (IAudioClient)obj;
            }
            catch (Exception e)
            {
                Error = e;
            }
            finally
            {
                Done.Set();
            }
        }
    }
}
