namespace Transmissao.Core.Streaming;

/// <summary>
/// Ajusta a taxa de bits (e, se preciso, o FPS) conforme a fila de envio para os espectadores.
/// Fila crescendo = a rede não dá conta: baixa rápido. Fila vazia por um tempo: sobe devagar até o alvo.
/// É o mesmo princípio de "qualidade automática" de serviços de streaming, simplificado.
/// </summary>
public sealed class AdaptiveBitrate
{
    public const int MinKbps = 500;
    public const int CongestedBacklog = 4;   // quadros na fila
    public const int CalmBacklog = 1;
    private const long DecreaseCooldownMs = 1000;
    private const long CalmBeforeIncreaseMs = 5000;
    private const long IncreaseCooldownMs = 3000;

    private long _lastDecrease = long.MinValue / 2, _lastIncrease = long.MinValue / 2, _calmSince;

    public int TargetKbps { get; }
    public int TargetFps { get; }
    public int CurrentKbps { get; private set; }
    public int CurrentFps { get; private set; }
    public bool IsReduced => CurrentKbps < TargetKbps;

    public AdaptiveBitrate(int targetKbps, int targetFps, long nowMs)
    {
        TargetKbps = Math.Max(targetKbps, MinKbps);
        TargetFps = targetFps;
        CurrentKbps = TargetKbps;
        CurrentFps = targetFps;
        _calmSince = nowMs;
    }

    /// <summary>Chame periodicamente (ex.: a cada 500 ms). Retorna true se a taxa ou o FPS mudou.</summary>
    public bool Update(int backlogFrames, long nowMs)
    {
        int before = CurrentKbps;
        if (backlogFrames >= CongestedBacklog)
        {
            _calmSince = nowMs;
            if (nowMs - _lastDecrease >= DecreaseCooldownMs && CurrentKbps > MinKbps)
            {
                CurrentKbps = Math.Max(MinKbps, (int)(CurrentKbps * 0.65));
                _lastDecrease = nowMs;
            }
        }
        else if (backlogFrames <= CalmBacklog)
        {
            if (CurrentKbps < TargetKbps && nowMs - _calmSince >= CalmBeforeIncreaseMs && nowMs - _lastIncrease >= IncreaseCooldownMs)
            {
                CurrentKbps = Math.Min(TargetKbps, (int)(CurrentKbps * 1.15) + 100);
                _lastIncrease = nowMs;
            }
        }
        else
        {
            _calmSince = nowMs; // fila pequena mas não vazia: segura onde está
        }

        int fpsBefore = CurrentFps;
        double ratio = (double)CurrentKbps / TargetKbps;
        // Com pouca banda, menos quadros por segundo e cada quadro com mais qualidade.
        CurrentFps = ratio < 0.25 ? Math.Min(TargetFps, 15) : ratio < 0.5 ? Math.Min(TargetFps, 30) : TargetFps;
        return before != CurrentKbps || fpsBefore != CurrentFps;
    }
}
