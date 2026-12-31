using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace XivNarrator;

// Offline neural narrator: Piper with the British English "Alan" voice.
public sealed class AiVoice : IDisposable
{
    private const string PiperUrl = "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip";
    private const string ModelUrl = "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_GB/alan/medium/en_GB-alan-medium.onnx";

    [DllImport("winmm.dll")]
    private static extern bool PlaySound(IntPtr sound, IntPtr module, uint flags);
    private const uint Async = 0x1, NoDefault = 0x2, Memory = 0x4;

    private readonly string dir, exe, model;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly CancellationTokenSource life = new();
    private CancellationTokenSource current = new();
    private Task queue = Task.CompletedTask;
    private bool busy;

    public string Status { get; private set; } = "";
    public bool Ready => File.Exists(exe) && File.Exists(model) && File.Exists(model + ".json");

    public AiVoice(string dir)
    {
        this.dir = dir;
        exe = Path.Combine(dir, "piper", "piper.exe");
        model = Path.Combine(dir, "narrator.onnx");
    }

    public void Install()
    {
        if (busy) return;
        busy = true;
        Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(dir);
                var zip = Path.Combine(dir, "piper.zip");
                Status = "Downloading speech engine...";
                await Download(PiperUrl, zip);
                ZipFile.ExtractToDirectory(zip, dir, true);
                File.Delete(zip);
                Status = "Downloading voice (about 63 MB)...";
                await Download(ModelUrl, model);
                await Download(ModelUrl + ".json", model + ".json");
                Status = "Installed.";
            }
            catch (Exception e) { Status = "Download failed: " + e.Message; }
            finally { busy = false; }
        });
    }

    private async Task Download(string url, string path)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, life.Token);
        response.EnsureSuccessStatusCode();
        await using (var file = File.Create(path + ".part"))
            await response.Content.CopyToAsync(file, life.Token);
        File.Move(path + ".part", path, true);
    }

    public void Say(string text, int rate, int volume)
    {
        var token = current.Token;
        queue = queue.ContinueWith(_ => Run(text, rate, volume, token), TaskScheduler.Default).Unwrap();
    }

    public void Stop()
    {
        current.Cancel();
        current = new CancellationTokenSource();
        PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
    }

    private async Task Run(string text, int rate, int volume, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        var wav = Path.Combine(dir, $"{Guid.NewGuid():N}.wav");
        try
        {
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                StandardInputEncoding = new UTF8Encoding(false), WorkingDirectory = dir,
            };
            foreach (var a in new[] { "--model", model, "--output_file", wav, "--length_scale",
                         (1 - rate * 0.05).ToString(System.Globalization.CultureInfo.InvariantCulture) })
                info.ArgumentList.Add(a);

            using var process = Process.Start(info)!;
            try
            {
                await process.StandardInput.WriteLineAsync(text);
                process.StandardInput.Close();
                await process.WaitForExitAsync(token);
            }
            catch (OperationCanceledException) { process.Kill(); throw; }

            var data = await File.ReadAllBytesAsync(wav, token);
            for (var i = 44; i + 1 < data.Length; i += 2) // apply volume to 16-bit samples
                BitConverter.TryWriteBytes(data.AsSpan(i), (short)(BitConverter.ToInt16(data, i) * volume / 100));

            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                token.ThrowIfCancellationRequested();
                PlaySound(pin.AddrOfPinnedObject(), IntPtr.Zero, Async | Memory | NoDefault);
                var bytesPerSecond = BitConverter.ToInt32(data, 28);
                await Task.Delay(TimeSpan.FromSeconds((double)data.Length / bytesPerSecond + 0.2), token);
            }
            finally
            {
                PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
                pin.Free();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Status = "Speech failed: " + e.Message; }
        finally
        {
            try { File.Delete(wav); } catch (IOException) { }
        }
    }

    public void Dispose()
    {
        life.Cancel();
        Stop();
        http.Dispose();
    }
}
