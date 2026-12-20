using FFmpeg.AutoGen;
using Transmissao.Core.Logging;

namespace Transmissao.Media;

public static class FFmpegLoader
{
    private static readonly object Gate = new();
    private static bool _initialized;

    /// <summary>Aponta o FFmpeg.AutoGen para a pasta com as DLLs nativas. Chame uma vez na inicialização.</summary>
    public static void Initialize(string? rootPath = null)
    {
        lock (Gate)
        {
            if (_initialized) return;
            rootPath ??= FindNativeFolder();
            ffmpeg.RootPath = rootPath;
            try
            {
                Log.Info($"FFmpeg {ffmpeg.av_version_info()} carregado de {rootPath}.");
                unsafe
                {
                    ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
                }
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"Não foi possível carregar o FFmpeg de \"{rootPath}\".", e);
            }
            _initialized = true;
        }
    }

    private static string FindNativeFolder()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            baseDir,
            Path.Combine(baseDir, "runtimes", "win-x64", "native"),
            "/usr/lib/x86_64-linux-gnu",
        };
        foreach (var dir in candidates)
        {
            if (Directory.Exists(dir) &&
                (Directory.EnumerateFiles(dir, "avcodec-*.dll").Any() || Directory.EnumerateFiles(dir, "libavcodec.so.*").Any()))
                return dir;
        }
        return baseDir;
    }

    internal static unsafe string ErrorText(int error)
    {
        const int size = 1024;
        var buffer = stackalloc byte[size];
        ffmpeg.av_strerror(error, buffer, size);
        return System.Runtime.InteropServices.Marshal.PtrToStringAnsi((IntPtr)buffer) ?? $"erro {error}";
    }

    internal static int Check(int result, string what)
    {
        if (result < 0) throw new FFmpegException($"{what}: {ErrorText(result)}");
        return result;
    }
}

public sealed class FFmpegException(string message) : Exception(message);
