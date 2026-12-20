namespace Transmissao.Media;

/// <summary>Utilitários para fluxos H.264 Annex-B (NALs separadas por 00 00 01 / 00 00 00 01).</summary>
public static class AnnexB
{
    public const int NalSps = 7;
    public const int NalPps = 8;

    /// <summary>Lista (início, tamanho, tipo) de cada NAL, incluindo o código de início.</summary>
    public static List<(int start, int length, int type)> SplitNals(ReadOnlySpan<byte> data)
    {
        var starts = new List<(int start, int payload)>();
        for (int i = 0; i + 3 <= data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1) { starts.Add((i, i + 3)); i += 2; }
                else if (i + 4 <= data.Length && data[i + 2] == 0 && data[i + 3] == 1) { starts.Add((i, i + 4)); i += 3; }
            }
        }
        var result = new List<(int, int, int)>(starts.Count);
        for (int n = 0; n < starts.Count; n++)
        {
            int end = n + 1 < starts.Count ? starts[n + 1].start : data.Length;
            int payload = starts[n].payload;
            int type = payload < data.Length ? data[payload] & 0x1F : 0;
            result.Add((starts[n].start, end - starts[n].start, type));
        }
        return result;
    }

    /// <summary>Extrai os NALs SPS+PPS (com códigos de início), ou null se o pacote não tem os dois.</summary>
    public static byte[]? ExtractParameterSets(ReadOnlySpan<byte> data)
    {
        var nals = SplitNals(data);
        if (!nals.Any(n => n.type == NalSps) || !nals.Any(n => n.type == NalPps)) return null;
        var output = new List<byte>();
        foreach (var (start, length, type) in nals)
            if (type is NalSps or NalPps) output.AddRange(data.Slice(start, length).ToArray());
        return output.ToArray();
    }

    public static bool HasParameterSets(ReadOnlySpan<byte> data) =>
        SplitNals(data).Any(n => n.type == NalSps);
}
