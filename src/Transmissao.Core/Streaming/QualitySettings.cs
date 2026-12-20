namespace Transmissao.Core.Streaming;

public enum QualityPreset { P480, P720, P1080, P1440, Source }

public enum AudioMode { Off, AllSystem, SelectedApps }

/// <summary>Configurações de qualidade da transmissão, como na tela de "Iniciar ao vivo".</summary>
public sealed record QualitySettings
{
    public static readonly int[] FpsOptions = [15, 30, 60];
    public static readonly int[] AudioBitrateOptions = [64, 96, 128, 160, 192, 256];
    public const int MinVideoBitrate = 500;
    public const int MaxVideoBitrate = 50_000;
    public const int BitrateStep = 500;
    public const int MaxViewerLimit = 50;

    public QualityPreset Preset { get; init; } = QualityPreset.P720;
    /// <summary>Altura de saída; null = resolução da fonte.</summary>
    public int? Height { get; init; } = 720;
    public int Fps { get; init; } = 30;
    public int VideoBitrateKbps { get; init; } = 3000;
    public int AudioBitrateKbps { get; init; } = 128;
    /// <summary>0 = sem limite.</summary>
    public int ViewerLimit { get; init; }

    public static QualitySettings FromPreset(QualityPreset preset) => preset switch
    {
        QualityPreset.P480 => new() { Preset = preset, Height = 480, Fps = 30, VideoBitrateKbps = 1500 },
        QualityPreset.P720 => new() { Preset = preset, Height = 720, Fps = 30, VideoBitrateKbps = 3000 },
        QualityPreset.P1080 => new() { Preset = preset, Height = 1080, Fps = 60, VideoBitrateKbps = 8000 },
        QualityPreset.P1440 => new() { Preset = preset, Height = 1440, Fps = 60, VideoBitrateKbps = 14000 },
        QualityPreset.Source => new() { Preset = preset, Height = null, Fps = 60, VideoBitrateKbps = 12000 },
        _ => throw new ArgumentOutOfRangeException(nameof(preset)),
    };

    /// <summary>Corrige valores fora da faixa (ex.: arquivo de configuração editado à mão).</summary>
    public QualitySettings Normalize() => this with
    {
        Height = Height is null ? null : Math.Clamp(Height.Value, 144, 2160),
        Fps = FpsOptions.Contains(Fps) ? Fps : 30,
        VideoBitrateKbps = Math.Clamp(VideoBitrateKbps, MinVideoBitrate, MaxVideoBitrate),
        AudioBitrateKbps = AudioBitrateOptions.Contains(AudioBitrateKbps) ? AudioBitrateKbps : 128,
        ViewerLimit = Math.Clamp(ViewerLimit, 0, MaxViewerLimit),
    };

    /// <summary>
    /// Tamanho de saída mantendo a proporção da fonte, sem ampliar, com dimensões pares
    /// (exigência do H.264 4:2:0) e limitado a 4096 px de largura.
    /// </summary>
    public static (int width, int height) OutputSize(int sourceWidth, int sourceHeight, int? targetHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) throw new ArgumentOutOfRangeException(nameof(sourceWidth));
        double scale = targetHeight is { } h && h < sourceHeight ? (double)h / sourceHeight : 1.0;
        if (sourceWidth * scale > 4096) scale = 4096.0 / sourceWidth;
        int w = Even((int)Math.Round(sourceWidth * scale));
        int ht = Even((int)Math.Round(sourceHeight * scale));
        return (Math.Max(w, 16), Math.Max(ht, 16));
    }

    private static int Even(int v) => v & ~1;
}
