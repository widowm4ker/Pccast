using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PcCast;

public sealed record StreamOptions(int Height, int Fps, int BitrateMbps, string Encoder, int MonitorIndex);

/// <summary>
/// Одна трансляция: управляющее соединение с ТВ (PIN, жизненный цикл) + ffmpeg,
/// который захватывает экран и шлёт MPEG-TS (H.264 + AAC) по TCP на порт, выданный ТВ.
/// Звук захватывается в C# (AudioPump) и подаётся в ffmpeg через stdin.
/// </summary>
public sealed class Streamer : IDisposable
{
    /// <summary>Вызывается один раз при остановке. Пустая строка — остановил пользователь.</summary>
    public event Action<string>? Stopped;

    private TcpClient? _control;
    private Process? _ffmpeg;
    private AudioPump? _audio;
    private readonly List<string> _log = new();
    private int _stopped;

    public async Task StartAsync(TvInfo tv, string pin, string clientId, string hostName,
        string ffmpegPath, StreamOptions opt)
    {
        // 1. Управляющее соединение: PIN или доверенный клиент.
        _control = new TcpClient { NoDelay = true };
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            try
            {
                await _control.ConnectAsync(tv.Address, tv.Port, cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new IOException($"ТВ {tv.Address} не отвечает. Откройте PC Cast на ТВ и проверьте, что ПК и ТВ в одной сети.");
            }
        }

        var stream = _control.GetStream();
        var request = JsonSerializer.Serialize(new { cmd = "start", id = clientId, name = hostName, pin });
        await stream.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"));

        string? line;
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        using (var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true))
        {
            line = await reader.ReadLineAsync(cts.Token);
        }
        if (line == null) throw new IOException("ТВ закрыл соединение.");

        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (!root.GetProperty("ok").GetBoolean())
        {
            var err = root.TryGetProperty("error", out var e) ? e.GetString() : "";
            throw new InvalidOperationException(err == "pin"
                ? "Неверный PIN-код. Он показан на экране ТВ."
                : $"ТВ отклонил подключение ({err}).");
        }
        var port = root.GetProperty("port").GetInt32();

        // 2. ffmpeg: захват экрана → кодирование → TCP на ТВ.
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in BuildArgs(tv.Address, port, opt)) psi.ArgumentList.Add(a);

        _ffmpeg = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить ffmpeg.");
        _ffmpeg.EnableRaisingEvents = true;
        _ffmpeg.ErrorDataReceived += (_, ev) =>
        {
            if (ev.Data == null) return;
            lock (_log)
            {
                _log.Add(ev.Data);
                if (_log.Count > 30) _log.RemoveAt(0);
            }
        };
        _ffmpeg.OutputDataReceived += (_, _) => { };
        _ffmpeg.BeginErrorReadLine();
        _ffmpeg.BeginOutputReadLine();
        _ffmpeg.Exited += (_, _) =>
        {
            // Небольшая пауза: если ТВ сам закрыл соединение, пусть это будет причиной остановки.
            _ = Task.Delay(400).ContinueWith(_ =>
            {
                string tail;
                lock (_log) tail = string.Join("\n", _log.TakeLast(5));
                Shutdown("Видеопоток остановился." + (tail.Length > 0 ? "\n" + tail : ""));
            });
        };

        // 3. Звук системы → stdin ffmpeg.
        try
        {
            _audio = new AudioPump(_ffmpeg.StandardInput.BaseStream);
        }
        catch (Exception ex)
        {
            lock (_log) _log.Add("Звук недоступен: " + ex.Message);
            try { _ffmpeg.StandardInput.Close(); } catch { }
        }

        // 4. Если ТВ закроет управляющее соединение — останавливаемся.
        _ = Task.Run(async () =>
        {
            try
            {
                var buf = new byte[64];
                while (await stream.ReadAsync(buf) > 0)
                {
                }
            }
            catch
            {
            }
            Shutdown("ТВ завершил трансляцию.");
        });
    }

    public void Stop() => Shutdown("");

    public void Dispose() => Shutdown("");

    private void Shutdown(string reason)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        try { _audio?.Dispose(); } catch { }
        try { _ffmpeg?.StandardInput.Close(); } catch { }
        try
        {
            if (_ffmpeg is { HasExited: false }) _ffmpeg.Kill(entireProcessTree: true);
        }
        catch
        {
        }
        try { _control?.Close(); } catch { }
        Stopped?.Invoke(reason);
    }

    private static List<string> BuildArgs(string host, int port, StreamOptions o)
    {
        var hw = o.Encoder != "x264";
        var br = o.BitrateMbps;

        // ddagrab отдаёт кадры в видеопамяти (d3d11): скачиваем, масштабируем, приводим к формату кодировщика.
        var vf = "hwdownload,format=bgra";
        if (o.Height > 0) vf += $",scale=-2:{o.Height}:flags=fast_bilinear";
        vf += hw ? ",format=nv12" : ",format=yuv420p";

        var a = new List<string>
        {
            "-hide_banner", "-loglevel", "warning", "-nostats",
            "-f", "lavfi", "-i", $"ddagrab=output_idx={o.MonitorIndex}:framerate={o.Fps}:draw_mouse=1",
            "-f", "f32le", "-ar", "48000", "-ac", "2", "-thread_queue_size", "1024", "-i", "pipe:0",
            "-map", "0:v:0", "-map", "1:a:0",
            "-vf", vf,
        };

        switch (o.Encoder)
        {
            case "nvenc":
                a.AddRange(new[]
                {
                    "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr",
                    "-b:v", $"{br}M", "-maxrate", $"{br}M", "-bufsize", $"{br * 2}M", "-bf", "0",
                });
                break;
            case "amf":
                a.AddRange(new[]
                {
                    "-c:v", "h264_amf", "-usage", "lowlatency", "-quality", "balanced",
                    "-b:v", $"{br}M", "-maxrate", $"{br}M",
                });
                break;
            case "qsv":
                a.AddRange(new[]
                {
                    "-c:v", "h264_qsv", "-preset", "veryfast",
                    "-b:v", $"{br}M", "-maxrate", $"{br}M", "-bf", "0",
                });
                break;
            default:
                a.AddRange(new[]
                {
                    "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency",
                    "-b:v", $"{br}M", "-maxrate", $"{br}M", "-bufsize", $"{br * 2}M",
                });
                break;
        }

        a.AddRange(new[]
        {
            "-profile:v", "high", "-g", (o.Fps * 2).ToString(),
            "-c:a", "aac", "-b:a", "192k",
            "-f", "mpegts", "-flush_packets", "1",
            $"tcp://{host}:{port}",
        });
        return a;
    }
}
