using Transmissao.App.Interop;
using Transmissao.Core.Logging;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace Transmissao.App.Capture;

/// <summary>
/// Captura de janela/tela via Windows.Graphics.Capture. Cada quadro é copiado para uma textura
/// "staging", mapeado na CPU e entregue como BGRA ao <see cref="FrameHandler"/>.
/// </summary>
public sealed class WgcCapture : IDisposable
{
    public delegate void FrameHandler(IntPtr bgra, int stride, int width, int height);

    private readonly object _gate = new();
    private readonly GraphicsCaptureItem _item;
    private readonly FrameHandler _handler;
    private readonly ID3D11Device _device;
    private readonly IDirect3DDevice _winrtDevice;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private ID3D11Texture2D? _staging;
    private SizeInt32 _poolSize;
    private bool _disposed;

    public event Action? Closed;
    public SizeInt32 Size => _item.Size;

    public WgcCapture(CaptureTarget target, FrameHandler handler)
    {
        _handler = handler;
        _item = target.Kind == CaptureKind.Window
            ? WinRtInterop.CreateItemForWindow(target.Handle)
            : WinRtInterop.CreateItemForMonitor(target.Handle);
        (_device, _winrtDevice) = WinRtInterop.CreateDevice();
        _item.Closed += (_, _) => Closed?.Invoke();
    }

    public static bool IsSupported => GraphicsCaptureSession.IsSupported();

    public void Start()
    {
        _poolSize = _item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        _pool.FrameArrived += OnFrameArrived;
        _session = _pool.CreateCaptureSession(_item);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            TrySet(() => _session.IsBorderRequired = false);  // Windows 11: sem a borda amarela
        TrySet(() => _session.IsCursorCaptureEnabled = true);
        _session.StartCapture();
    }

    private static void TrySet(Action set)
    {
        try { set(); } catch { /* recurso indisponível nesta versão do Windows */ }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_gate)
        {
            if (_disposed) return;
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;

            var size = frame.ContentSize;
            try
            {
                if (size.Width > 0 && size.Height > 0)
                {
                    using var texture = WinRtInterop.GetTexture(frame.Surface);
                    var desc = texture.Description;
                    int w = (int)Math.Min((uint)size.Width, (uint)desc.Width);
                    int h = (int)Math.Min((uint)size.Height, (uint)desc.Height);
                    EnsureStaging(w, h);
                    var ctx = _device.ImmediateContext;
                    ctx.CopySubresourceRegion(_staging!, 0, 0, 0, 0, texture, 0, new Vortice.Mathematics.Box(0, 0, 0, w, h, 1));
                    var mapped = ctx.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        _handler(mapped.DataPointer, (int)mapped.RowPitch, w, h);
                    }
                    finally
                    {
                        ctx.Unmap(_staging!, 0);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn("Falha ao processar quadro capturado.", e);
            }

            // A janela mudou de tamanho: recria o pool com o novo tamanho.
            if (size.Width > 0 && size.Height > 0 && (size.Width != _poolSize.Width || size.Height != _poolSize.Height))
            {
                _poolSize = size;
                sender.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            }
        }
    }

    private void EnsureStaging(int w, int h)
    {
        if (_staging != null)
        {
            var d = _staging.Description;
            if (d.Width == w && d.Height == h) return;
            _staging.Dispose();
        }
        _staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_pool != null) _pool.FrameArrived -= OnFrameArrived;
            _session?.Dispose();
            _pool?.Dispose();
            _staging?.Dispose();
            _winrtDevice.Dispose();
            _device.Dispose();
        }
    }
}
