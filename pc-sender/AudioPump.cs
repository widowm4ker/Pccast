using System.Diagnostics;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace PcCast;

/// <summary>
/// Захватывает звук, который воспроизводит ПК (WASAPI loopback), приводит его к 48 кГц float32 стерео
/// и непрерывно пишет в stdin ffmpeg. Когда ПК молчит, WASAPI не присылает данных,
/// поэтому недостающее время заполняется тишиной — иначе ffmpeg будет ждать звук и тормозить видео.
/// </summary>
public sealed class AudioPump : IDisposable
{
    private const int Rate = 48000;

    private readonly WasapiLoopbackCapture _capture;
    private readonly BufferedWaveProvider _buffer;
    private readonly ISampleProvider _source;
    private readonly Stream _output;
    private readonly Thread _thread;
    private volatile bool _run = true;

    public AudioPump(Stream output)
    {
        _output = output;
        _capture = new WasapiLoopbackCapture();
        _buffer = new BufferedWaveProvider(_capture.WaveFormat)
        {
            DiscardOnBufferOverflow = true,
            BufferDuration = TimeSpan.FromSeconds(2),
            ReadFully = false,
        };
        _capture.DataAvailable += (_, e) => _buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);

        ISampleProvider sp = _buffer.ToSampleProvider();
        if (sp.WaveFormat.Channels == 1) sp = new MonoToStereoSampleProvider(sp);
        else if (sp.WaveFormat.Channels > 2) sp = new DownmixToStereoProvider(sp);
        if (sp.WaveFormat.SampleRate != Rate) sp = new WdlResamplingSampleProvider(sp, Rate);
        _source = sp;

        _capture.StartRecording();
        _thread = new Thread(Run) { IsBackground = true, Name = "pccast-audio" };
        _thread.Start();
    }

    private void Run()
    {
        var sw = Stopwatch.StartNew();
        long written = 0;                       // записано кадров (по 2 float)
        var lastData = sw.Elapsed;
        var silent = false;
        var floats = new float[Rate / 10 * 2];  // до 100 мс за раз
        var bytes = new byte[floats.Length * sizeof(float)];

        try
        {
            while (_run)
            {
                var expected = (long)(sw.Elapsed.TotalSeconds * Rate);
                var ahead = written - expected;

                // Часы звуковой карты чуть быстрее системных — не даём накапливаться задержке.
                if (_buffer.BufferedDuration > TimeSpan.FromMilliseconds(500)) _buffer.ClearBuffer();

                var read = 0;
                if (ahead <= Rate / 20)
                    read = _source.Read(floats, 0, floats.Length) / 2 * 2;

                if (read > 0)
                {
                    Write(floats, read, bytes);
                    written += read / 2;
                    lastData = sw.Elapsed;
                    silent = false;
                }
                else
                {
                    if (!silent && sw.Elapsed - lastData > TimeSpan.FromMilliseconds(400)) silent = true;
                    if (silent)
                    {
                        var frames = (int)Math.Min(expected - Rate / 50 - written, Rate / 10);
                        if (frames > 0)
                        {
                            Array.Clear(floats, 0, frames * 2);
                            Write(floats, frames * 2, bytes);
                            written += frames;
                        }
                    }
                    Thread.Sleep(3);
                }
            }
        }
        catch (IOException)
        {
            // ffmpeg завершился — выходим
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Write(float[] floats, int count, byte[] bytes)
    {
        Buffer.BlockCopy(floats, 0, bytes, 0, count * sizeof(float));
        _output.Write(bytes, 0, count * sizeof(float));
        _output.Flush();
    }

    public void Dispose()
    {
        _run = false;
        try { _capture.StopRecording(); } catch { }
        _thread.Join(500);
        try { _capture.Dispose(); } catch { }
    }
}

/// <summary>Сведение многоканального звука (5.1 / 7.1) в стерео с учётом центрального и тыловых каналов.</summary>
internal sealed class DownmixToStereoProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private float[] _tmp = Array.Empty<float>();

    public DownmixToStereoProvider(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        var frames = count / 2;
        var need = frames * _channels;
        if (_tmp.Length < need) _tmp = new float[need];
        var got = _source.Read(_tmp, 0, need) / _channels;

        // Раскладка WASAPI: FL FR FC LFE BL BR [SL SR]
        const float k = 0.707f;
        const float norm = 1f / 2.4f;
        for (var i = 0; i < got; i++)
        {
            var f = i * _channels;
            float l = _tmp[f], r = _tmp[f + 1];
            if (_channels >= 3) { l += k * _tmp[f + 2]; r += k * _tmp[f + 2]; }
            if (_channels >= 6) { l += k * _tmp[f + 4]; r += k * _tmp[f + 5]; }
            if (_channels >= 8) { l += k * _tmp[f + 6]; r += k * _tmp[f + 7]; }
            buffer[offset + i * 2] = Math.Clamp(l * norm, -1f, 1f);
            buffer[offset + i * 2 + 1] = Math.Clamp(r * norm, -1f, 1f);
        }
        return got * 2;
    }
}
