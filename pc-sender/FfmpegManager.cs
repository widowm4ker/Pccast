using System.Diagnostics;
using System.IO.Compression;

namespace PcCast;

public static class FfmpegManager
{
    private const string DownloadUrl =
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    private static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PcCast", "ffmpeg");

    /// <summary>Ищет ffmpeg.exe: рядом с программой, в папке данных, в PATH.</summary>
    public static string? Find()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;

        var data = Path.Combine(DataDir, "ffmpeg.exe");
        if (File.Exists(data)) return data;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
            }
        }
        return null;
    }

    /// <summary>Возвращает путь к ffmpeg; при необходимости скачивает его при первом запуске.</summary>
    public static async Task<string> EnsureAsync(IProgress<string> status, CancellationToken ct = default)
    {
        var existing = Find();
        if (existing != null) return existing;

        status.Report("Скачиваю ffmpeg (один раз, около 150 МБ)…");
        var zipPath = Path.Combine(Path.GetTempPath(), "pccast-ffmpeg.zip");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) })
        using (var resp = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(zipPath);
            var buf = new byte[81920];
            long done = 0;
            var lastReport = Environment.TickCount64;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (Environment.TickCount64 - lastReport > 500)
                {
                    lastReport = Environment.TickCount64;
                    var text = total > 0 ? $"{done * 100 / total}%" : $"{done / 1048576} МБ";
                    status.Report($"Скачиваю ffmpeg… {text}");
                }
            }
        }

        status.Report("Распаковываю ffmpeg…");
        Directory.CreateDirectory(DataDir);
        var target = Path.Combine(DataDir, "ffmpeg.exe");
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var entry = zip.Entries.FirstOrDefault(e =>
                e.FullName.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("В архиве нет ffmpeg.exe");
            entry.ExtractToFile(target, true);
        }
        try { File.Delete(zipPath); } catch { }
        return target;
    }

    /// <summary>Пробует кодировщики по очереди и возвращает первый рабочий: nvenc, amf, qsv, x264.</summary>
    public static async Task<string> DetectEncoderAsync(string ffmpegPath)
    {
        foreach (var enc in new[] { "nvenc", "amf", "qsv" })
        {
            if (await TestEncoderAsync(ffmpegPath, EncoderCodec(enc))) return enc;
        }
        return "x264";
    }

    public static string EncoderCodec(string enc) => enc switch
    {
        "nvenc" => "h264_nvenc",
        "amf" => "h264_amf",
        "qsv" => "h264_qsv",
        _ => "libx264",
    };

    private static async Task<bool> TestEncoderAsync(string ffmpegPath, string codec)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in new[]
            {
                "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "nullsrc=s=1280x720:d=0.3:r=30",
                "-vf", "format=nv12", "-c:v", codec, "-f", "null", "-",
            })
                psi.ArgumentList.Add(a);

            using var p = Process.Start(psi)!;
            _ = p.StandardError.ReadToEndAsync();
            _ = p.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
