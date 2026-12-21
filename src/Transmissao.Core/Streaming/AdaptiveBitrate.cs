namespace Transmissao.Core.Streaming;

/// <summary>
/// Qualidade automática. Usa duas medidas: a fila de envio (quadros esperando) e a taxa que realmente
/// chegou ao espectador mais lento. Ao congestionar, corta UMA vez para ~85% do que de fato passou e
/// lembra esse "teto"; depois volta só até perto do teto e sonda acima dele bem devagar.
/// Com pouca banda, reduz primeiro a resolução e só depois o FPS (e nunca abaixo de 30 se o alvo for maior).
/// </summary>
public sealed class AdaptiveBitrate
{
    public const int MinKbps = 500;
    public const int CongestedBacklog = 4;
    public const int CalmBacklog = 1;
    private const long CutCooldownMs = 1500;        // tempo para a fila esvaziar antes de cortar de novo
    private const long CalmBeforeIncreaseMs = 4000;
    private const long IncreaseCooldownMs = 2000;
    private const long ProbeAfterCutMs = 20000;     // só tenta passar do teto depois de 20 s estável
    private const long ForgetCeilingMs = 90000;     // a rede pode ter melhorado: esquece o teto
    private const long ScaleChangeCooldownMs = 6000;

    private long _lastCut = long.MinValue / 2, _lastIncrease = long.MinValue / 2, _lastScaleChange = long.MinValue / 2;
    private long _calmSince;

    public int TargetKbps { get; }
    public int TargetFps { get; }
    public int CurrentKbps { get; private set; }
    public int CurrentFps { get; private set; }
    /// <summary>Fator de resolução (1 = a escolhida; 0,75; 0,5).</summary>
    public double ResolutionScale { get; private set; } = 1.0;
    /// <summary>Taxa em que a rede congestionou da última vez (null = desconhecida).</summary>
    public int? CeilingKbps { get; private set; }
    public bool IsReduced => CurrentKbps < TargetKbps || ResolutionScale < 1 || CurrentFps < TargetFps;

    public AdaptiveBitrate(int targetKbps, int targetFps, long nowMs)
    {
        TargetKbps = Math.Max(targetKbps, MinKbps);
        TargetFps = targetFps;
        CurrentKbps = TargetKbps;
        CurrentFps = targetFps;
        _calmSince = nowMs;
    }

    /// <param name="backlogFrames">Maior fila de vídeo entre os espectadores.</param>
    /// <param name="deliveredKbps">Taxa realmente entregue ao espectador mais lento no último intervalo (≤0 = sem medida).</param>
    /// <returns>true se taxa, FPS ou resolução mudaram.</returns>
    public bool Update(int backlogFrames, int deliveredKbps, long nowMs)
    {
        int kbpsBefore = CurrentKbps, fpsBefore = CurrentFps;
        double scaleBefore = ResolutionScale;

        if (CeilingKbps != null && nowMs - _lastCut > ForgetCeilingMs) CeilingKbps = null;

        if (backlogFrames >= CongestedBacklog)
        {
            _calmSince = nowMs;
            if (nowMs - _lastCut >= CutCooldownMs && CurrentKbps > MinKbps)
            {
                // Corta para o que realmente passou (com folga), não às cegas.
                int byDelivery = deliveredKbps > 0 ? (int)(deliveredKbps * 0.85) : int.MaxValue;
                int byFactor = (int)(CurrentKbps * 0.8);
                CeilingKbps = CurrentKbps;
                CurrentKbps = Math.Max(MinKbps, Math.Min(byDelivery, byFactor));
                _lastCut = nowMs;
            }
        }
        else if (backlogFrames <= CalmBacklog)
        {
            bool calmEnough = nowMs - _calmSince >= CalmBeforeIncreaseMs && nowMs - _lastIncrease >= IncreaseCooldownMs;
            if (calmEnough && CurrentKbps < TargetKbps)
            {
                int safe = CeilingKbps is { } c ? (int)(c * 0.9) : TargetKbps;
                if (CurrentKbps < safe)
                    CurrentKbps = Math.Min(safe, (int)(CurrentKbps * 1.12) + 100);    // volta rápido até perto do teto
                else if (nowMs - _lastCut >= ProbeAfterCutMs)
                    CurrentKbps = Math.Min(TargetKbps, (int)(CurrentKbps * 1.05) + 50); // sonda acima devagar
                CurrentKbps = Math.Min(CurrentKbps, TargetKbps);
                _lastIncrease = nowMs;
            }
        }
        else
        {
            _calmSince = nowMs;
        }

        // Resolução primeiro (com histerese e intervalo mínimo, porque trocar recria o codificador).
        double ratio = (double)CurrentKbps / TargetKbps;
        double wantedScale = ratio < 0.2 ? 0.5 : ratio < 0.4 ? 0.75 : ResolutionScale;
        if (ResolutionScale < 1 && ratio > (ResolutionScale <= 0.5 ? 0.3 : 0.55)) wantedScale = ResolutionScale <= 0.5 ? 0.75 : 1.0;
        if (wantedScale != ResolutionScale && nowMs - _lastScaleChange >= ScaleChangeCooldownMs)
        {
            ResolutionScale = wantedScale;
            _lastScaleChange = nowMs;
        }

        // FPS por último: 60 → 30 só com banda bem baixa; abaixo de 30 só se o alvo já for menor.
        CurrentFps = TargetFps > 30 && ratio < 0.3 ? 30 : TargetFps;

        return kbpsBefore != CurrentKbps || fpsBefore != CurrentFps || scaleBefore != ResolutionScale;
    }
}
