using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace VelvetCast;

internal enum DiscordConnection { Waiting, Connected, AppRejected, AccessDenied }

internal sealed class Discord : IDisposable
{
    private NamedPipeClientStream? pipe;
    private string? applicationId;
    private Activity? last;
    private DateTimeOffset lastSent;
    private DateTimeOffset retryAfter;
    public DiscordConnection Connection { get; private set; }

    private sealed record Activity(int Type, string Details, string State, long Start, long? End, string? Image, string Source);

    public async Task<bool> UpdateAsync(string id, NowPlaying? media, bool artwork)
    {
        if (applicationId != id)
        {
            await ClearAsync();
            Disconnect();
            retryAfter = default;
            applicationId = id;
        }
        if (!Settings.ValidId(id)) return false;
        var now = DateTimeOffset.UtcNow;
        if (pipe is not null && !PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, out _, IntPtr.Zero))
            Disconnect();
        if (pipe is null && now < retryAfter) return false;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            if (pipe is null) await ConnectAsync(id, limit.Token);
            if (media is null)
            {
                if (last is not null) await ClearAsync();
                return pipe is not null;
            }

            double duration = double.IsFinite(media.Duration) ? Math.Clamp(media.Duration, 0, 31_536_000) : 0;
            double position = Math.Clamp(double.IsFinite(media.Position) ? media.Position : 0,
                0, duration > 0 ? duration : 31_536_000);
            long start = now.AddSeconds(-position).ToUnixTimeMilliseconds();
            long? end = duration > position ? start + (long)(duration * 1000) : null;
            var image = artwork ? media.Artwork ??
                $"https://raw.githubusercontent.com/popov777stv-cpu/velvetcast/v0.1.0/assets/menu/{(media.Video ? "video" : "radio")}.png" : null;
            var activity = new Activity(media.Video ? 3 : 2, Fit(media.Title),
                Fit(string.IsNullOrWhiteSpace(media.Artist) ? media.Source : media.Artist),
                start, end, image, Fit(media.Source));
            if (last is { } old && (now - lastSent < TimeSpan.FromSeconds(4) ||
                (now - lastSent < TimeSpan.FromSeconds(30) &&
                 Math.Abs(old.Start - start) <= 3000 && CloseEnough(old.End, end) &&
                 old with { Start = start, End = end } == activity)))
                return true;

            await SetActivityAsync(new
            {
                type = activity.Type,
                status_display_type = 2,
                details = activity.Details,
                state = string.IsNullOrEmpty(activity.State) ? null : activity.State,
                timestamps = end is { } finish ? (object)new { start, end = finish } : new { start },
                assets = activity.Image is null ? null : new { large_image = activity.Image, large_text = activity.Source }
            }, limit.Token);
            last = activity;
            lastSent = DateTimeOffset.UtcNow;
            return true;
        }
        catch (Exception error) when (ProtocolError(error))
        {
            Disconnect();
            Connection = error switch
            {
                DiscordRejectedException => DiscordConnection.AppRejected,
                UnauthorizedAccessException => DiscordConnection.AccessDenied,
                _ => DiscordConnection.Waiting
            };
            retryAfter = DateTimeOffset.UtcNow.AddSeconds(3);
            return false;
        }
    }

    private async Task ConnectAsync(string id, CancellationToken token)
    {
        Exception? failure = null;
        for (int index = 0; index < 10; index++)
        {
            var candidate = new NamedPipeClientStream(".", $"discord-ipc-{index}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await candidate.ConnectAsync(100, token);
                pipe = candidate;
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
                handshake.CancelAfter(1400);
                await SendAsync(0, new { v = 1, client_id = id }, handshake.Token);
                await WaitForAsync(root => IsEvent(root, "READY"), handshake.Token, handshake: true);
                Connection = DiscordConnection.Connected;
                return;
            }
            catch (Exception error) when (ProtocolError(error))
            {
                candidate.Dispose();
                pipe = null;
                if (failure is null || error is UnauthorizedAccessException or DiscordRejectedException)
                    failure = error;
                if (token.IsCancellationRequested) break;
            }
        }
        throw failure ?? new IOException("Discord desktop IPC could not be found.");
    }

    private async Task ClearAsync()
    {
        try
        {
            if (pipe?.IsConnected == true && last is not null)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await SetActivityAsync(null, limit.Token);
                last = null;
            }
        }
        catch (Exception error) when (ProtocolError(error)) { Disconnect(); }
    }

    public async Task CloseAsync()
    {
        await ClearAsync();
        Disconnect();
    }

    private async Task SetActivityAsync(object? activity, CancellationToken token)
    {
        var nonce = Guid.NewGuid().ToString("N");
        object args = activity is null ? new { pid = Environment.ProcessId } : new { pid = Environment.ProcessId, activity };
        await SendAsync(1, new { cmd = "SET_ACTIVITY", args, nonce }, token);
        await WaitForAsync(root => root.TryGetProperty("nonce", out var value) && value.GetString() == nonce, token);
    }

    private async Task WaitForAsync(Func<JsonElement, bool> matches, CancellationToken token, bool handshake = false)
    {
        var header = new byte[8];
        while (true)
        {
            await pipe!.ReadExactlyAsync(header, token);
            int operation = BinaryPrimitives.ReadInt32LittleEndian(header);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            if (size is < 0 or > 1_048_576) throw new IOException("Invalid Discord frame size.");
            var payload = new byte[size];
            await pipe.ReadExactlyAsync(payload, token);
            if (operation == 2)
            {
                if (handshake) throw new DiscordRejectedException();
                throw new IOException("Discord closed the IPC connection.");
            }
            if (operation == 3)
            {
                await WriteAsync(4, payload, token);
                continue;
            }
            if (operation != 1) continue;
            using var message = JsonDocument.Parse(payload);
            var root = message.RootElement;
            bool matched = matches(root);
            if ((handshake || matched) && IsEvent(root, "ERROR")) throw new DiscordRejectedException();
            if (matched) return;
        }
    }

    private Task SendAsync(int opcode, object data, CancellationToken token) =>
        WriteAsync(opcode, JsonSerializer.SerializeToUtf8Bytes(data, Wire.Json), token);

    private async Task WriteAsync(int opcode, byte[] payload, CancellationToken token)
    {
        var frame = new byte[payload.Length + 8];
        BinaryPrimitives.WriteInt32LittleEndian(frame, opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame, 8);
        await pipe!.WriteAsync(frame, token);
        await pipe.FlushAsync(token);
    }

    private static string Fit(string value)
    {
        value = value.Trim();
        if (value.Length <= 128) return value.Length == 1 ? value + " " : value;
        return value[..(char.IsHighSurrogate(value[127]) ? 127 : 128)];
    }

    private static bool ProtocolError(Exception error) => error is IOException or TimeoutException
        or OperationCanceledException or JsonException or InvalidOperationException or UnauthorizedAccessException;

    private static bool IsEvent(JsonElement root, string name) =>
        root.TryGetProperty("evt", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == name;

    private static bool CloseEnough(long? first, long? second) =>
        first == second || first.HasValue && second.HasValue && Math.Abs(first.Value - second.Value) <= 3000;

    private sealed class DiscordRejectedException : IOException { }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, IntPtr buffer, int size,
        IntPtr read, out int available, IntPtr remaining);

    private void Disconnect()
    {
        pipe?.Dispose();
        pipe = null;
        last = null;
        Connection = DiscordConnection.Waiting;
    }

    public void Dispose() => Disconnect();
}
