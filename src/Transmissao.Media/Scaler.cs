using FFmpeg.AutoGen;

namespace Transmissao.Media;

/// <summary>
/// Conversão/redimensionamento de imagem do FFmpeg (swscale) usando várias threads.
/// Em 1440p→1080p a 60 fps a conversão em uma thread só pode passar do tempo de um quadro.
/// </summary>
internal sealed unsafe class Scaler : IDisposable
{
    private SwsContext* _ctx;

    public int SrcW { get; }
    public int SrcH { get; }
    public AVPixelFormat SrcFmt { get; }
    public int DstW { get; }
    public int DstH { get; }
    public AVPixelFormat DstFmt { get; }

    /// <param name="toYuv">true: RGB → YUV limitado (codificação). false: YUV limitado → RGB (exibição).</param>
    public Scaler(int srcW, int srcH, AVPixelFormat srcFmt, int dstW, int dstH, AVPixelFormat dstFmt, bool toYuv, int threads)
    {
        (SrcW, SrcH, SrcFmt, DstW, DstH, DstFmt) = (srcW, srcH, srcFmt, dstW, dstH, dstFmt);
        _ctx = ffmpeg.sws_alloc_context();
        if (_ctx == null) throw new FFmpegException("sws_alloc_context falhou.");
        Set("srcw", srcW);
        Set("srch", srcH);
        Set("src_format", (int)srcFmt);
        Set("dstw", dstW);
        Set("dsth", dstH);
        Set("dst_format", (int)dstFmt);
        // Sem redimensionar: ponto a ponto (mais rápido). Redimensionando: bilinear.
        Set("sws_flags", srcW == dstW && srcH == dstH ? ffmpeg.SWS_POINT : ffmpeg.SWS_BILINEAR);
        Set("threads", Math.Max(1, threads));
        FFmpegLoader.Check(ffmpeg.sws_init_context(_ctx, null, null), "sws_init_context");

        var coeffs = ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_ITU709);
        var arr = new int_array4();
        for (uint i = 0; i < 4; i++) arr[i] = coeffs[i];
        ffmpeg.sws_setColorspaceDetails(_ctx, arr, toYuv ? 1 : 0, arr, toYuv ? 0 : 1, 0, 1 << 16, 1 << 16);
    }

    private void Set(string name, long value) =>
        FFmpegLoader.Check(ffmpeg.av_opt_set_int(_ctx, name, value, 0), $"sws opção {name}");

    public static int DefaultThreads => Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    /// <summary>Converte uma imagem empacotada (ex.: BGRA) para o quadro de destino já alocado.</summary>
    public void ScalePacked(IntPtr data, int stride, AVFrame* dst)
    {
        var src = new byte*[] { (byte*)data, null, null, null };
        var srcStride = new[] { stride, 0, 0, 0 };
        ffmpeg.sws_scale(_ctx, src, srcStride, 0, SrcH, dst->data, dst->linesize);
    }

    /// <summary>Converte um quadro (ex.: YUV decodificado) para um buffer empacotado (ex.: BGRA).</summary>
    public void ScaleToPacked(AVFrame* src, byte* dst, int dstStride)
    {
        var dstData = new byte*[] { dst, null, null, null };
        var dstLines = new[] { dstStride, 0, 0, 0 };
        ffmpeg.sws_scale(_ctx, src->data, src->linesize, 0, SrcH, dstData, dstLines);
    }

    public void Dispose()
    {
        if (_ctx == null) return;
        ffmpeg.sws_freeContext(_ctx);
        _ctx = null;
    }
}
