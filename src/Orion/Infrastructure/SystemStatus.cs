using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Orion.Application;
using Orion.Worker;

namespace Orion.Infrastructure;

public sealed class SystemStatus(IHttpClientFactory clients, IHermes hermes, WorkerState worker, TimeProvider clock)
{
    public async Task<object> Read(CancellationToken ct)
    {
        var hermesTask = hermes.Probe(ct);
        var ollamaTask = Ollama(ct);
        var gpuTask = Gpu(ct);
        await Task.WhenAll(hermesTask, ollamaTask, gpuTask);
        return new
        {
            backend = true, hermes = await hermesTask, ollama = await ollamaTask, gpu = await gpuTask,
            memory = Memory(), worker = worker.Status, uptimeSeconds = (long)(clock.GetUtcNow() - worker.StartedAt).TotalSeconds
        };
    }

    private async Task<object> Ollama(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var client = clients.CreateClient("ollama");
            var loaded = await client.GetFromJsonAsync<JsonElement>("api/ps", deadline.Token);
            var version = await client.GetFromJsonAsync<JsonElement>("api/version", deadline.Token);
            var models = loaded.GetProperty("models").EnumerateArray().Select(m => new
            {
                name = m.GetProperty("name").GetString(),
                contextLength = m.TryGetProperty("context_length", out var context) ? (int?)context.GetInt32() : null,
                vramBytes = m.TryGetProperty("size_vram", out var vram) ? (long?)vram.GetInt64() : null
            }).ToArray();
            return new { connected = true, version = version.GetProperty("version").GetString(), models };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or JsonException or OperationCanceledException or KeyNotFoundException or InvalidOperationException)
        {
            return new { connected = false, models = Array.Empty<object>() };
        }
    }

    private static async Task<object?> Gpu(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var path = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe") : "nvidia-smi";
            var start = new ProcessStartInfo(path) { RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--query-gpu=name,utilization.gpu,memory.used,memory.total");
            start.ArgumentList.Add("--format=csv,noheader,nounits");
            using var process = Process.Start(start);
            if (process is null)
                return null;
            using var registration = deadline.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
            });
            var output = await process.StandardOutput.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            var parts = output.Split('\n')[0].Split(',', StringSplitOptions.TrimEntries);
            if (process.ExitCode != 0 || parts.Length != 4)
                return null;
            return new { name = parts[0], utilization = Number(parts[1]), usedMiB = Number(parts[2]), totalMiB = Number(parts[3]) };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }

        static int? Number(string text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static object? Memory()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status)
            ? new { usedBytes = status.TotalPhysical - status.AvailablePhysical, totalBytes = status.TotalPhysical, utilization = status.Load }
            : null;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
}
