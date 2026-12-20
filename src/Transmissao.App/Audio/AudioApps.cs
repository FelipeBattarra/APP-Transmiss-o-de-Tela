using System.Diagnostics;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using Transmissao.App.Capture;
using Transmissao.App.Interop;
using Transmissao.Core.Logging;

namespace Transmissao.App.Audio;

/// <summary>Um app que está (ou esteve) tocando áudio, agrupado pelo nome do processo.</summary>
public sealed record AudioApp(string ProcessName, string DisplayName, IReadOnlyList<uint> ProcessIds, ImageSource? Icon);

public static class AudioApps
{
    /// <summary>Lista os apps com sessão de áudio no dispositivo de saída padrão.</summary>
    public static List<AudioApp> Enumerate()
    {
        var byName = new Dictionary<string, (string display, HashSet<uint> pids)>(StringComparer.OrdinalIgnoreCase);
        uint self = (uint)Environment.ProcessId;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        using var s = sessions[i];
                        if (s.IsSystemSoundsSession) continue;
                        uint pid = s.GetProcessID;
                        if (pid == 0 || pid == self) continue;
                        Process p;
                        try { p = Process.GetProcessById((int)pid); } catch { continue; }
                        var name = p.ProcessName;
                        string display = name;
                        try
                        {
                            var desc = p.MainModule?.FileVersionInfo.FileDescription;
                            if (!string.IsNullOrWhiteSpace(desc)) display = desc!;
                        }
                        catch { /* sem permissão para ler o módulo (ex.: anti-cheat) */ }
                        if (!byName.TryGetValue(name, out var entry))
                            byName[name] = entry = (display, []);
                        entry.pids.Add(pid);
                    }
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn("Não foi possível listar os apps com áudio.", e);
        }

        return byName
            .Select(kv => new AudioApp(kv.Key, kv.Value.display, kv.Value.pids.ToList(), Thumbnails.IconForProcess(kv.Value.pids.First())))
            .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Remove pids cujo ancestral também está na lista: a captura "árvore de processos"
    /// do ancestral já inclui o áudio deles, e capturar os dois duplicaria o som.
    /// </summary>
    public static List<uint> RemoveDescendants(IEnumerable<uint> pids)
    {
        var set = pids.ToHashSet();
        var parents = Native.ProcessParents();
        return set.Where(pid =>
        {
            var current = pid;
            for (int depth = 0; depth < 32 && parents.TryGetValue(current, out var parent) && parent != 0 && parent != current; depth++)
            {
                if (set.Contains(parent)) return false;
                current = parent;
            }
            return true;
        }).ToList();
    }
}
