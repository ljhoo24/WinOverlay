using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace OverlayApp.Core.Services;

// One bounded exchange per clock tick, only when the user enabled a feature.
// No reconnect queue: never carry a timer command over to a subsequent video.
internal sealed class VideoPlayerClient
{
    private string? _token;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private sealed record Status(int V, bool Playing, string? Token, double Duration,
        double Position, double Speed, bool Repeat, double? QueueSeconds, bool Calculating, bool QueueUnknown);

    private static async Task<Status?> QueryAsync(string? token, bool pause, double fade)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var process = Process.GetCurrentProcess();
            using var timeout = new CancellationTokenSource(750);
            using var pipe = new NamedPipeClientStream(".", $"CustomMedia.VideoPlayer.v1.{process.SessionId}",
                PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(200, timeout.Token).ConfigureAwait(false);
            var query = JsonSerializer.Serialize(new { v = 1, client = "overlay", token, pause, fade });
            await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(query + "\n"), timeout.Token).ConfigureAwait(false);
            var buffer = new byte[1024];
            int size = 0;
            while (size < buffer.Length)
            {
                int n = await pipe.ReadAsync(buffer.AsMemory(size), timeout.Token).ConfigureAwait(false);
                if (n == 0) return null;
                size += n;
                if (buffer[size - 1] == '\n')
                    return JsonSerializer.Deserialize<Status>(buffer.AsSpan(0, size), Options);
            }
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException
            or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            // Player closed, busy or integration disabled. Leave the other overlay lines alone.
        }
        return null;
    }

    public void Pause()
    {
        if (_token is not null) _ = QueryAsync(_token, true, 1);
        _token = null;
    }

    private static string Time(double seconds)
    {
        int s = (int)seconds;
        return $"{s / 3600:D2}:{s / 60 % 60:D2}:{s % 60:D2}";
    }

    public async Task<string> UpdateAsync(bool show, IEnumerable<TimerRuntime> timers, bool use24Hour)
    {
        var now = DateTime.Now;
        bool watch = false;
        double factor = 1;
        foreach (var timer in timers)
        {
            if (timer.State != TimerState.Running || !timer.Spec.PausePlayer ||
                timer.TargetEnd is not { } end) continue;
            watch = true;
            if (timer.Spec.FadePlayer)
                factor = Math.Min(factor, Math.Clamp((end - now).TotalSeconds / 30, 0, 1));
        }
        if (!show && !watch && _token is null) return string.Empty;
        var s = await QueryAsync(_token, false, factor);
        _token = (show || watch) && s is { V: 1, Playing: true } && Guid.TryParse(s.Token, out _) ? s.Token : null;
        if (!show || s is not { V: 1, Duration: > 0 and < 1e9, Position: >= 0 and < 1e9, Speed: >= 0.1 and <= 100 })
            return string.Empty;
        string label = s.Playing ? "▶" : "Ⅱ";
        string line = $"{label} {Time(s.Position)} / {Time(s.Duration)} · {s.Speed:0.##}×";
        if (s.Repeat) return line + " · 반복";
        double seconds = Math.Max(0, s.Duration - s.Position) / s.Speed;
        line += $"\n{Math.Ceiling(seconds / 60)}분 남음";
        if (s.Playing)
            line += " · " + DateTime.Now.AddSeconds(seconds).ToString(use24Hour ? "HH:mm" : "h:mm tt") + " 종료";
        if (s.QueueSeconds is > 0 and < 2e9)
            line += $"\n목록 {Time(Math.Ceiling(s.QueueSeconds.Value))} 남음";
        else if (s.Calculating) line += "\n목록 시간 계산 중";
        else if (s.QueueUnknown) line += "\n목록 시간 확인 불가";
        return line;
    }
}
