using Transmissao.Core.Logging;

namespace Transmissao.App.Services;

public static class NetworkInfo
{
    /// <summary>
    /// Nomes das redes conectadas marcadas como "Pública" no Windows. Nelas o firewall costuma
    /// bloquear o app, e não é recomendado transmitir.
    /// </summary>
    public static List<string> PublicNetworks()
    {
        var result = new List<string>();
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
            if (type == null) return result;
            dynamic manager = Activator.CreateInstance(type)!;
            foreach (dynamic network in manager.GetNetworks(1 /* NLM_ENUM_NETWORK_CONNECTED */))
            {
                if ((int)network.GetCategory() == 0 /* NLM_NETWORK_CATEGORY_PUBLIC */)
                    result.Add((string)network.GetName());
            }
        }
        catch (Exception e)
        {
            Log.Warn("Não foi possível verificar o tipo de rede.", e);
        }
        return result;
    }
}
