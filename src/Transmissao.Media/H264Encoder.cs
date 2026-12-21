using FFmpeg.AutoGen;
using Transmissao.Core.Logging;
using Transmissao.Core.Protocol;

namespace Transmissao.Media;

/// <summary>
/// Codificador H.264 de baixa latência. Tenta os codificadores por hardware
/// (NVIDIA, AMD, Intel, Media Foundation) e cai para o x264 por software.
/// Entrada: quadros BGRA na memória; saída: pacotes Annex-B com SPS/PPS nos quadros-chave.
/// </summary>
public sealed unsafe class H264Encoder : IDisposable
{
    public static readonly string[] DefaultOrder = ["h264_nvenc", "h264_amf", "h264_qsv", "h264_mf", "libx264"];

    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private SwsContext* _sws;
    private int _swsSrcW, _swsSrcH;
    private long _nextPts;
    private long _lastPtsUs = -1;
    private readonly Dictionary<long, long> _ptsToUs = new();
    private readonly AVPixelFormat _pixFmt;
    private byte[]? _parameterSets;

    public string CodecName { get; }
    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public bool IsHardware => CodecName != "libx264";
    public int BitrateKbps { get; private set; }

    /// <summary>Codificadores que aceitam trocar a taxa de bits sem reiniciar.</summary>
    public bool SupportsDynamicBitrate => CodecName is "libx264" or "h264_nvenc" or "h264_qsv";

    /// <summary>Troca a taxa de bits a partir do próximo quadro (só se <see cref="SupportsDynamicBitrate"/>).</summary>
    public void SetBitrate(int kbps)
    {
        ObjectDisposedException.ThrowIf(_ctx == null, this);
        BitrateKbps = kbps;
        _ctx->bit_rate = kbps * 1000L;
        _ctx->rc_max_rate = kbps * 1000L;
        _ctx->rc_buffer_size = kbps * 1000 / 2;
    }

    private H264Encoder(string codecName, int width, int height, int fps, int bitrateKbps)
    {
        CodecName = codecName;
        Width = width;
        Height = height;
        Fps = fps;
        BitrateKbps = bitrateKbps;

        var codec = ffmpeg.avcodec_find_encoder_by_name(codecName);
        if (codec == null) throw new FFmpegException($"Codificador {codecName} não disponível nesta build do FFmpeg.");

        _pixFmt = ChoosePixelFormat(codec);
        _ctx = ffmpeg.avcodec_alloc_context3(codec);
        _ctx->width = width;
        _ctx->height = height;
        _ctx->time_base = new AVRational { num = 1, den = fps };
        _ctx->framerate = new AVRational { num = fps, den = 1 };
        _ctx->pix_fmt = _pixFmt;
        _ctx->gop_size = fps * 2;
        _ctx->max_b_frames = 0;
        _ctx->bit_rate = bitrateKbps * 1000L;
        _ctx->rc_max_rate = bitrateKbps * 1000L;
        _ctx->rc_buffer_size = bitrateKbps * 1000 / 2; // ~0,5 s de buffer: menos picos de atraso
        _ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        _ctx->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        _ctx->colorspace = AVColorSpace.AVCOL_SPC_BT709;
        _ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
        _ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
        _ctx->profile = ffmpeg.AV_PROFILE_H264_HIGH;

        AVDictionary* options = null;
        foreach (var (k, v) in OptionsFor(codecName, fps))
            ffmpeg.av_dict_set(&options, k, v, 0);
        int result = ffmpeg.avcodec_open2(_ctx, codec, &options);
        ffmpeg.av_dict_free(&options);
        if (result < 0)
        {
            var ctx = _ctx;
            ffmpeg.avcodec_free_context(&ctx);
            _ctx = null;
            throw new FFmpegException($"{codecName}: {FFmpegLoader.ErrorText(result)}");
        }

        _frame = ffmpeg.av_frame_alloc();
        _frame->format = (int)_pixFmt;
        _frame->width = width;
        _frame->height = height;
        _frame->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        _frame->colorspace = AVColorSpace.AVCOL_SPC_BT709;
        FFmpegLoader.Check(ffmpeg.av_frame_get_buffer(_frame, 32), "av_frame_get_buffer");
        _packet = ffmpeg.av_packet_alloc();
    }

    /// <summary>Cria o primeiro codificador da lista que abrir com sucesso nesta máquina.</summary>
    public static H264Encoder Create(int width, int height, int fps, int bitrateKbps, IEnumerable<string>? order = null)
    {
        var errors = new List<string>();
        foreach (var name in order ?? DefaultOrder)
        {
            try
            {
                var enc = new H264Encoder(name, width, height, fps, bitrateKbps);
                Log.Info($"Codificador de vídeo: {name} ({width}x{height} {fps} fps {bitrateKbps} kbps).");
                return enc;
            }
            catch (Exception e)
            {
                errors.Add($"{name}: {e.Message}");
            }
        }
        throw new FFmpegException("Nenhum codificador H.264 funcionou: " + string.Join("; ", errors));
    }

    private static IEnumerable<(string, string)> OptionsFor(string codec, int fps) => codec switch
    {
        "h264_nvenc" => [("preset", "p2"), ("tune", "ull"), ("zerolatency", "1"), ("rc", "cbr"), ("delay", "0"), ("forced-idr", "1")],
        "h264_amf" => [("usage", "ultralowlatency"), ("quality", "speed"), ("rc", "cbr"), ("header_spacing", (fps * 2).ToString())],
        "h264_qsv" => [("preset", "veryfast"), ("look_ahead", "0"), ("async_depth", "1"), ("forced_idr", "1")],
        "h264_mf" => [("hw_encoding", "1"), ("rate_control", "cbr"), ("scenario", "display_remoting")],
        "libx264" => [("preset", "veryfast"), ("tune", "zerolatency")],
        _ => [],
    };

    private static AVPixelFormat ChoosePixelFormat(AVCodec* codec)
    {
        var supported = new List<AVPixelFormat>();
#pragma warning disable CS0618 // pix_fmts ainda é o caminho suportado no FFmpeg 7.1
        var p = codec->pix_fmts;
#pragma warning restore CS0618
        if (p != null)
            for (; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++) supported.Add(*p);
        if (supported.Count == 0 || supported.Contains(AVPixelFormat.AV_PIX_FMT_NV12)) return AVPixelFormat.AV_PIX_FMT_NV12;
        if (supported.Contains(AVPixelFormat.AV_PIX_FMT_YUV420P)) return AVPixelFormat.AV_PIX_FMT_YUV420P;
        return supported[0];
    }

    /// <summary>
    /// Codifica um quadro BGRA. Os pacotes prontos (pode ser zero, um ou mais) são entregues em <paramref name="onPacket"/>.
    /// </summary>
    public void Encode(IntPtr bgra, int stride, int sourceWidth, int sourceHeight, long ptsUs, bool forceKeyframe, Action<VideoPacket> onPacket)
    {
        ObjectDisposedException.ThrowIf(_ctx == null, this);
        EnsureScaler(sourceWidth, sourceHeight);

        FFmpegLoader.Check(ffmpeg.av_frame_make_writable(_frame), "av_frame_make_writable");
        var src = new byte*[] { (byte*)bgra, null, null, null };
        var srcStride = new[] { stride, 0, 0, 0 };
        ffmpeg.sws_scale(_sws, src, srcStride, 0, sourceHeight, _frame->data, _frame->linesize);

        // pts em unidades de quadro, sempre crescente; guardamos o tempo real para o pacote.
        if (ptsUs <= _lastPtsUs) ptsUs = _lastPtsUs + 1;
        _lastPtsUs = ptsUs;
        long pts = Math.Max(_nextPts, ptsUs * Fps / 1_000_000);
        _nextPts = pts + 1;
        _frame->pts = pts;
        _ptsToUs[pts] = ptsUs;

        if (forceKeyframe)
        {
            _frame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
            _frame->flags |= ffmpeg.AV_FRAME_FLAG_KEY;
        }
        else
        {
            _frame->pict_type = AVPictureType.AV_PICTURE_TYPE_NONE;
            _frame->flags &= ~ffmpeg.AV_FRAME_FLAG_KEY;
        }

        FFmpegLoader.Check(ffmpeg.avcodec_send_frame(_ctx, _frame), "avcodec_send_frame");
        Drain(onPacket);
    }

    private void Drain(Action<VideoPacket> onPacket)
    {
        while (true)
        {
            int r = ffmpeg.avcodec_receive_packet(_ctx, _packet);
            if (r == ffmpeg.AVERROR(ffmpeg.EAGAIN) || r == ffmpeg.AVERROR_EOF) return;
            FFmpegLoader.Check(r, "avcodec_receive_packet");
            try
            {
                var data = new ReadOnlySpan<byte>(_packet->data, _packet->size).ToArray();
                bool key = (_packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
                if (key) data = EnsureParameterSets(data);
                long us = _ptsToUs.Remove(_packet->pts, out var v) ? v : _lastPtsUs;
                if (_ptsToUs.Count > 256) _ptsToUs.Clear(); // segurança contra vazamento se o codificador descartar quadros
                onPacket(new VideoPacket(us, key, data));
            }
            finally
            {
                ffmpeg.av_packet_unref(_packet);
            }
        }
    }

    /// <summary>
    /// Quem entra no meio precisa de SPS/PPS no quadro-chave. Alguns codificadores por hardware
    /// só mandam no primeiro quadro: guardamos e repetimos quando faltar.
    /// </summary>
    private byte[] EnsureParameterSets(byte[] keyframe)
    {
        var sets = AnnexB.ExtractParameterSets(keyframe);
        if (sets != null)
        {
            _parameterSets = sets;
            return keyframe;
        }
        if (_parameterSets == null) return keyframe;
        var merged = new byte[_parameterSets.Length + keyframe.Length];
        _parameterSets.CopyTo(merged, 0);
        keyframe.CopyTo(merged, _parameterSets.Length);
        return merged;
    }

    private void EnsureScaler(int srcW, int srcH)
    {
        if (_sws != null && srcW == _swsSrcW && srcH == _swsSrcH) return;
        ffmpeg.sws_freeContext(_sws);
        _sws = ffmpeg.sws_getContext(srcW, srcH, AVPixelFormat.AV_PIX_FMT_BGRA, Width, Height, _pixFmt,
            ffmpeg.SWS_BILINEAR, null, null, null);
        if (_sws == null) throw new FFmpegException("Não foi possível criar o conversor de imagem.");
        // BGRA (faixa completa) -> YUV BT.709 faixa limitada
        var coeffs = ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_ITU709);
        var arr = new int_array4();
        for (uint i = 0; i < 4; i++) arr[i] = coeffs[i];
        ffmpeg.sws_setColorspaceDetails(_sws, arr, 1, arr, 0, 0, 1 << 16, 1 << 16);
        _swsSrcW = srcW;
        _swsSrcH = srcH;
    }

    public void Dispose()
    {
        if (_ctx == null) return;
        ffmpeg.sws_freeContext(_sws);
        _sws = null;
        var frame = _frame;
        ffmpeg.av_frame_free(&frame);
        var packet = _packet;
        ffmpeg.av_packet_free(&packet);
        var ctx = _ctx;
        ffmpeg.avcodec_free_context(&ctx);
        _ctx = null;
    }
}
