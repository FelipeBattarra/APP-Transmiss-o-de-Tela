using FFmpeg.AutoGen;

namespace Transmissao.Media;

/// <summary>Quadro decodificado em BGRA. O buffer é reutilizado: copie antes do próximo Decode.</summary>
public readonly record struct DecodedFrame(int Width, int Height, int Stride, byte[] Pixels, long PtsUs);

/// <summary>Decodificador H.264 de baixa latência (sem atraso de quadros), saída em BGRA.</summary>
public sealed unsafe class H264Decoder : IDisposable
{
    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private Scaler? _scaler;
    private byte[] _pixels = [];

    public H264Decoder()
    {
        var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
        if (codec == null) throw new FFmpegException("Decodificador H.264 não encontrado.");
        _ctx = ffmpeg.avcodec_alloc_context3(codec);
        _ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        _ctx->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;
        // Threads por fatia não adicionam atraso; threads por quadro adicionariam.
        _ctx->thread_type = ffmpeg.FF_THREAD_SLICE;
        _ctx->thread_count = Math.Min(Environment.ProcessorCount, 8);
        FFmpegLoader.Check(ffmpeg.avcodec_open2(_ctx, codec, null), "abrir decodificador");
        _frame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
    }

    /// <summary>
    /// Decodifica um pacote. Retorna false se o pacote estava corrompido
    /// (nesse caso peça um quadro-chave).
    /// </summary>
    public bool Decode(ReadOnlySpan<byte> data, long ptsUs, Action<DecodedFrame> onFrame)
    {
        ObjectDisposedException.ThrowIf(_ctx == null, this);
        // O FFmpeg exige preenchimento extra no fim do buffer de entrada.
        var padded = new byte[data.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE];
        data.CopyTo(padded);
        fixed (byte* p = padded)
        {
            _packet->data = p;
            _packet->size = data.Length;
            _packet->pts = ptsUs;
            int r = ffmpeg.avcodec_send_packet(_ctx, _packet);
            _packet->data = null;
            _packet->size = 0;
            if (r < 0 && r != ffmpeg.AVERROR(ffmpeg.EAGAIN)) return false;
        }

        while (true)
        {
            int r = ffmpeg.avcodec_receive_frame(_ctx, _frame);
            if (r == ffmpeg.AVERROR(ffmpeg.EAGAIN) || r == ffmpeg.AVERROR_EOF) return true;
            if (r < 0) return false;
            try
            {
                if ((_frame->decode_error_flags != 0) || (_frame->flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0)
                    return false;
                onFrame(Convert(_frame));
            }
            finally
            {
                ffmpeg.av_frame_unref(_frame);
            }
        }
    }

    private DecodedFrame Convert(AVFrame* frame)
    {
        int w = frame->width, h = frame->height;
        var fmt = (AVPixelFormat)frame->format;
        if (_scaler == null || w != _scaler.SrcW || h != _scaler.SrcH || fmt != _scaler.SrcFmt)
        {
            _scaler?.Dispose();
            _scaler = new Scaler(w, h, fmt, w, h, AVPixelFormat.AV_PIX_FMT_BGRA, toYuv: false, Scaler.DefaultThreads);
        }

        int stride = w * 4;
        if (_pixels.Length != stride * h) _pixels = new byte[stride * h];
        fixed (byte* dst = _pixels)
        {
            _scaler.ScaleToPacked(frame, dst, stride);
        }
        return new DecodedFrame(w, h, stride, _pixels, frame->pts);
    }

    public void Dispose()
    {
        if (_ctx == null) return;
        _scaler?.Dispose();
        _scaler = null;
        var frame = _frame;
        ffmpeg.av_frame_free(&frame);
        var packet = _packet;
        ffmpeg.av_packet_free(&packet);
        var ctx = _ctx;
        ffmpeg.avcodec_free_context(&ctx);
        _ctx = null;
    }
}
